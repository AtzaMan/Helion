using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.ZDoom;
using Helion.World.Entities.Definition;
using NLog;

namespace Helion.Resources.Voxels;

/// <summary>
/// Discovers implicit voxel entries (voxels/ in PK3, VX_START..VX_END in WAD), applies explicit VOXELDEF rules,
/// and builds an O(1) lookup table from (SpriteIndex, Frame) -> VoxelDefinition.
/// </summary>
public sealed class VoxelManager
{
    public const int MaxSpriteFrames = 29; // 'A'..'Z', '[', '\', ']'

    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly List<VoxelDefinition> m_voxels = [];
    private readonly Dictionary<string, VoxelDefinition?[]> m_bySpriteName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<VoxelDefinition> m_activeVoxels = new(ReferenceEqualityComparer.Instance);
    private VoxelDefinition?[]?[] m_bySpriteIndex = [];

    public IReadOnlyList<VoxelDefinition> Voxels => m_voxels;
    public bool HasAnyVoxels { get; private set; }
    public bool HasPrebuiltMeshes { get; private set; }

    public bool IsActiveVoxel(VoxelDefinition def) => m_activeVoxels.Contains(def);

    /// <summary>
    /// O(1) zero-allocation hot-path lookup used by the world renderer.
    /// </summary>
    public VoxelDefinition? GetVoxel(int spriteIndex, int frame)
    {
        if (!HasAnyVoxels || (uint)spriteIndex >= (uint)m_bySpriteIndex.Length || (uint)frame >= MaxSpriteFrames)
            return null;

        var frames = m_bySpriteIndex[spriteIndex];
        return frames != null ? frames[frame] : null;
    }

    /// <summary>
    /// Sprite-name lookup (e.g., for HUD weapon frames or tests).
    /// </summary>
    public VoxelDefinition? GetVoxel(string spriteName, int frame)
    {
        if (!HasAnyVoxels || (uint)frame >= MaxSpriteFrames || string.IsNullOrEmpty(spriteName))
            return null;

        return m_bySpriteName.TryGetValue(spriteName, out var frames) ? frames[frame] : null;
    }

    public void Load(ArchiveCollection archives)
    {
        Clear();

        var entryByFullPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var entryByStem = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var implicitVoxelEntries = new List<Entry>();

        foreach (var archive in archives.AllArchives)
        {
            foreach (var entry in archive.Entries)
            {
                bool isVoxelNs = entry.Namespace == ResourceNamespace.Voxels;
                bool isKvxExt = entry.Path.Extension.Equals("kvx", StringComparison.OrdinalIgnoreCase);
                if (!isVoxelNs && !isKvxExt)
                    continue;
                if (entry.Path.FullPath.EndsWith('/') || entry.Path.FullPath.EndsWith('\\'))
                    continue;

                string normPath = NormalizePath(entry.Path.FullPath);
                entryByFullPath[normPath] = entry;

                // Also index without extension so "voxels/clipa" matches "voxels/clipa.kvx"
                string noExt = StripExtension(normPath);
                entryByFullPath[noExt] = entry;

                string stem = entry.Path.Name;
                if (!string.IsNullOrEmpty(stem))
                    entryByStem[stem] = entry;

                if (isVoxelNs)
                    implicitVoxelEntries.Add(entry);
            }
        }

        var defRules = archives.Definitions.VoxelDef.Entries;
        if (implicitVoxelEntries.Count == 0 && defRules.Count == 0)
            return;

        // Collect all unique KVX entries needed by implicit and explicit bindings, read raw bytes sequentially
        // (archive streams may not be thread-safe), then parse KVX slabs in parallel across CPU cores.
        var neededEntries = new List<Entry>();
        var neededEntrySet = new HashSet<Entry>();
        var implicitParsedSpecs = new List<(Entry Entry, string Sprite, int? Frame)>(implicitVoxelEntries.Count);
        foreach (var entry in implicitVoxelEntries)
        {
            string stem = entry.Path.Name;
            if (!TryParseImplicitSpriteSpec(stem, out string sprite, out int? frame))
                continue;
            implicitParsedSpecs.Add((entry, sprite, frame));
            if (neededEntrySet.Add(entry))
                neededEntries.Add(entry);
        }

        var resolvedRuleEntries = new Entry?[defRules.Count];
        for (int i = 0; i < defRules.Count; i++)
        {
            var rule = defRules[i];
            if (string.IsNullOrWhiteSpace(rule.VoxelName) ||
                rule.VoxelName.Equals("none", StringComparison.OrdinalIgnoreCase))
                continue;

            var entry = ResolveVoxelEntry(rule.VoxelName, entryByFullPath, entryByStem);
            resolvedRuleEntries[i] = entry;
            if (entry != null && neededEntrySet.Add(entry))
                neededEntries.Add(entry);
        }

        var rawPayloads = new byte[neededEntries.Count][];
        for (int i = 0; i < neededEntries.Count; i++)
            rawPayloads[i] = neededEntries[i].ReadData();

        var parsedResults = new KvxVoxelData?[neededEntries.Count];
        if (neededEntries.Count <= 4)
        {
            for (int i = 0; i < neededEntries.Count; i++)
            {
                var raw = rawPayloads[i];
                parsedResults[i] = raw.Length > 0 ? KvxParser.Parse(raw, neededEntries[i].Path.FullPath) : null;
            }
        }
        else
        {
            Parallel.For(
                0,
                neededEntries.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) },
                i =>
                {
                    var raw = rawPayloads[i];
                    parsedResults[i] = raw.Length > 0 ? KvxParser.Parse(raw, neededEntries[i].Path.FullPath) : null;
                });
        }

        var parsedCache = new Dictionary<Entry, KvxVoxelData?>(neededEntries.Count);
        for (int i = 0; i < neededEntries.Count; i++)
            parsedCache[neededEntries[i]] = parsedResults[i];

        KvxVoxelData? LoadKvx(Entry entry, bool overridePalette)
        {
            if (!parsedCache.TryGetValue(entry, out var baseData) || baseData == null)
                return null;
            return overridePalette && baseData.HasCustomPalette
                ? baseData.CloneWithPaletteOverride(overridePalette: true)
                : baseData;
        }

        // 1. Implicit voxel bindings from ResourceNamespace.Voxels (later archives override earlier ones)
        foreach (var (entry, sprite, frame) in implicitParsedSpecs)
        {
            var kvx = LoadKvx(entry, overridePalette: false);
            if (kvx == null)
                continue;

            var def = RegisterVoxel(new VoxelDefinition(m_voxels.Count, kvx)
            {
                Scale = 1.0,
                AngleOffsetDegrees = 90.0
            });
            BindSprite(sprite, frame, def);
        }

        // 2. Explicit VOXELDEF rules (override implicit bindings)
        for (int i = 0; i < defRules.Count; i++)
        {
            var rule = defRules[i];
            if (string.IsNullOrWhiteSpace(rule.VoxelName) ||
                rule.VoxelName.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var b in rule.Bindings)
                    BindSprite(b.Sprite, b.Frame, null);
                continue;
            }

            var entry = resolvedRuleEntries[i];
            if (entry == null)
            {
                Log.Warn($"VOXELDEF: could not find voxel resource '{rule.VoxelName}'.");
                continue;
            }

            var kvx = LoadKvx(entry, rule.OverridePalette);
            if (kvx == null)
                continue;

            var def = RegisterVoxel(new VoxelDefinition(m_voxels.Count, kvx)
            {
                Scale = rule.Scale,
                PlacedSpin = rule.PlacedSpin,
                DroppedSpin = rule.DroppedSpin,
                AngleOffsetDegrees = rule.AngleOffsetDegrees,
                XOffset = rule.XOffset,
                YOffset = rule.YOffset,
                ZOffset = rule.ZOffset,
                OverridePalette = rule.OverridePalette,
                PitchFromMomentum = rule.PitchFromMomentum,
                UseActorPitch = rule.UseActorPitch,
                UseActorRoll = rule.UseActorRoll
            });

            foreach (var b in rule.Bindings)
                BindSprite(b.Sprite, b.Frame, def);
        }

        RebuildSpriteIndexTable(archives.EntityFrameTable);
        if (HasAnyVoxels)
        {
            if (archives.Config.Render.Voxels.Value)
            {
                EnsureMeshesPrebuilt();
            }
            else
            {
                Log.Info($"Loaded {m_voxels.Count} voxel definitions across {m_bySpriteName.Count} sprites (mesh prebuild deferred while render.voxels is disabled).");
            }
        }
    }

    public int EnsureMeshesPrebuilt()
    {
        if (HasPrebuiltMeshes || !HasAnyVoxels)
            return 0;

        var sw = Stopwatch.StartNew();
        int uniqueMeshes = PrebuildMeshes();
        sw.Stop();
        HasPrebuiltMeshes = true;
        Log.Info($"Loaded {m_voxels.Count} voxel definitions ({uniqueMeshes} unique meshes prebuilt in {sw.Elapsed.TotalMilliseconds:F1} ms) across {m_bySpriteName.Count} sprites.");
        return uniqueMeshes;
    }

    /// <summary>
    /// Programmatic loader for unit tests / in-memory voxel resources without disk archives.
    /// </summary>
    public void LoadFromMemory(
        IReadOnlyDictionary<string, byte[]> rawKvxByName,
        VoxelDefDefinition? voxelDef,
        EntityFrameTable frameTable,
        bool enableImplicitMatching = true)
    {
        Clear();

        var byFullPath = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var byStem = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in rawKvxByName)
        {
            string norm = NormalizePath(kv.Key);
            byFullPath[norm] = kv.Value;
            byFullPath[StripExtension(norm)] = kv.Value;
            string stem = Path.GetFileNameWithoutExtension(norm);
            if (!string.IsNullOrEmpty(stem))
                byStem[stem] = kv.Value;
        }

        var parsedByBytes = new Dictionary<byte[], KvxVoxelData?>();

        KvxVoxelData? LoadByName(string name, bool overridePalette)
        {
            string norm = NormalizePath(name);
            string noExt = StripExtension(norm);
            string stem = Path.GetFileNameWithoutExtension(norm);

            byte[]? bytes = null;
            if (!byFullPath.TryGetValue(norm, out bytes) &&
                !byFullPath.TryGetValue(noExt, out bytes) &&
                !byFullPath.TryGetValue("voxels/" + norm, out bytes) &&
                !byFullPath.TryGetValue("voxels/" + noExt, out bytes))
            {
                byStem.TryGetValue(stem, out bytes);
            }

            if (bytes == null)
                return null;

            if (!parsedByBytes.TryGetValue(bytes, out var baseData))
            {
                baseData = KvxParser.Parse(bytes, name);
                parsedByBytes[bytes] = baseData;
            }
            if (baseData == null)
                return null;
            return overridePalette && baseData.HasCustomPalette
                ? baseData.CloneWithPaletteOverride(overridePalette: true)
                : baseData;
        }

        if (enableImplicitMatching)
        {
            foreach (var kv in rawKvxByName)
            {
                string stem = Path.GetFileNameWithoutExtension(kv.Key);
                if (!TryParseImplicitSpriteSpec(stem, out string sprite, out int? frame))
                    continue;
                var kvx = LoadByName(kv.Key, overridePalette: false);
                if (kvx == null) continue;
                var def = RegisterVoxel(new VoxelDefinition(m_voxels.Count, kvx)
                {
                    Scale = 1.0,
                    AngleOffsetDegrees = 90.0
                });
                BindSprite(sprite, frame, def);
            }
        }

        if (voxelDef != null)
        {
            foreach (var rule in voxelDef.Entries)
            {
                if (string.IsNullOrWhiteSpace(rule.VoxelName) ||
                    rule.VoxelName.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var b in rule.Bindings)
                        BindSprite(b.Sprite, b.Frame, null);
                    continue;
                }

                var kvx = LoadByName(rule.VoxelName, rule.OverridePalette);
                if (kvx == null)
                    continue;

                var def = RegisterVoxel(new VoxelDefinition(m_voxels.Count, kvx)
                {
                    Scale = rule.Scale,
                    PlacedSpin = rule.PlacedSpin,
                    DroppedSpin = rule.DroppedSpin,
                    AngleOffsetDegrees = rule.AngleOffsetDegrees,
                    XOffset = rule.XOffset,
                    YOffset = rule.YOffset,
                    ZOffset = rule.ZOffset,
                    OverridePalette = rule.OverridePalette,
                    PitchFromMomentum = rule.PitchFromMomentum,
                    UseActorPitch = rule.UseActorPitch,
                    UseActorRoll = rule.UseActorRoll
                });

                foreach (var b in rule.Bindings)
                    BindSprite(b.Sprite, b.Frame, def);
            }
        }

        RebuildSpriteIndexTable(frameTable);
        if (HasAnyVoxels)
        {
            PrebuildMeshes();
            HasPrebuiltMeshes = true;
        }
    }

    public void Clear()
    {
        m_voxels.Clear();
        m_bySpriteName.Clear();
        m_activeVoxels.Clear();
        m_bySpriteIndex = [];
        HasAnyVoxels = false;
        HasPrebuiltMeshes = false;
    }

    private int PrebuildMeshes()
    {
        if (m_voxels.Count == 0)
            return 0;

        // Group KvxVoxelData instances by their immutable PrimaryMip reference so identical geometry
        // (including palette-overridden clones or duplicate VOXELDEF/implicit definitions) is meshed once.
        var byPrimaryMip = new Dictionary<KvxMipLevel, List<KvxVoxelData>>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < m_voxels.Count; i++)
        {
            var data = m_voxels[i].Data;
            if (data.CachedMesh != null || data.Mips[0] == null)
                continue;

            var mip = data.Mips[0]!;
            if (!byPrimaryMip.TryGetValue(mip, out var list))
            {
                list = new List<KvxVoxelData>(2);
                byPrimaryMip[mip] = list;
            }
            list.Add(data);
        }

        if (byPrimaryMip.Count == 0)
            return 0;

        var groups = new List<List<KvxVoxelData>>(byPrimaryMip.Values);
        if (groups.Count == 1)
        {
            var group = groups[0];
            var mesh = VoxelMeshBuilder.BuildWithLod(group[0], out var lodMesh, out var lod2Mesh, out var lod3Mesh);
            for (int j = 0; j < group.Count; j++)
            {
                group[j].CachedMesh = mesh;
                group[j].CachedLodMesh = lodMesh;
                group[j].CachedLod2Mesh = lod2Mesh;
                group[j].CachedLod3Mesh = lod3Mesh;
            }
            return 1;
        }

        Parallel.ForEach(
            groups,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) },
            static () => new VoxelMeshBuilder.BuildScratch(),
            static (group, _, scratch) =>
            {
                var mesh = VoxelMeshBuilder.BuildWithLod(group[0], out var lodMesh, out var lod2Mesh, out var lod3Mesh, scratch);
                for (int j = 0; j < group.Count; j++)
                {
                    group[j].CachedMesh = mesh;
                    group[j].CachedLodMesh = lodMesh;
                    group[j].CachedLod2Mesh = lod2Mesh;
                    group[j].CachedLod3Mesh = lod3Mesh;
                }
                return scratch;
            },
            static _ => { });

        return groups.Count;
    }

    private VoxelDefinition RegisterVoxel(VoxelDefinition def)
    {
        m_voxels.Add(def);
        return def;
    }

    private void BindSprite(string sprite, int? frame, VoxelDefinition? def)
    {
        if (string.IsNullOrEmpty(sprite) || sprite.Length < 4)
            return;

        string key = sprite.Substring(0, 4).ToUpperInvariant();
        if (!m_bySpriteName.TryGetValue(key, out var frames))
        {
            if (def == null)
                return;
            frames = new VoxelDefinition?[MaxSpriteFrames];
            m_bySpriteName[key] = frames;
        }

        if (frame.HasValue)
        {
            if ((uint)frame.Value < MaxSpriteFrames)
                frames[frame.Value] = def;
        }
        else
        {
            for (int f = 0; f < MaxSpriteFrames; f++)
                frames[f] = def;
        }
    }

    private void RebuildSpriteIndexTable(EntityFrameTable frameTable)
    {
        m_activeVoxels.Clear();
        foreach (var frames in m_bySpriteName.Values)
        {
            for (int f = 0; f < MaxSpriteFrames; f++)
            {
                var def = frames[f];
                if (def != null)
                    m_activeVoxels.Add(def);
            }
        }

        HasAnyVoxels = m_activeVoxels.Count > 0;

        if (!HasAnyVoxels)
        {
            m_bySpriteIndex = [];
            return;
        }

        // Resolve sprite indices for every sprite bound to a voxel
        int maxIndex = frameTable.SpriteIndexCount;
        var resolved = new List<(int Index, VoxelDefinition?[] Frames)>(m_bySpriteName.Count);
        foreach (var kv in m_bySpriteName)
        {
            int idx = frameTable.GetSpriteIndex(kv.Key);
            if (idx >= maxIndex)
                maxIndex = idx + 1;
            resolved.Add((idx, kv.Value));
        }

        m_bySpriteIndex = new VoxelDefinition?[maxIndex][];
        foreach (var (idx, frames) in resolved)
            m_bySpriteIndex[idx] = frames;
    }

    private static bool TryParseImplicitSpriteSpec(string stem, out string sprite, out int? frame)
    {
        sprite = string.Empty;
        frame = null;
        if (string.IsNullOrEmpty(stem))
            return false;

        if (stem.Length == 4)
        {
            sprite = stem.ToUpperInvariant();
            return true;
        }

        if (stem.Length == 5 || (stem.Length == 6 && stem[5] == '0'))
        {
            int f = char.ToUpperInvariant(stem[4]) - 'A';
            if (f >= 0 && f < MaxSpriteFrames)
            {
                sprite = stem.Substring(0, 4).ToUpperInvariant();
                frame = f;
                return true;
            }
        }

        return false;
    }

    private static Entry? ResolveVoxelEntry(
        string name,
        Dictionary<string, Entry> byFullPath,
        Dictionary<string, Entry> byStem)
    {
        string norm = NormalizePath(name);
        if (byFullPath.TryGetValue(norm, out var e))
            return e;
        string noExt = StripExtension(norm);
        if (byFullPath.TryGetValue(noExt, out e))
            return e;
        if (!norm.StartsWith("voxels/", StringComparison.OrdinalIgnoreCase))
        {
            if (byFullPath.TryGetValue("voxels/" + norm, out e))
                return e;
            if (byFullPath.TryGetValue("voxels/" + noExt, out e))
                return e;
        }

        string stem = Path.GetFileNameWithoutExtension(norm);
        if (byStem.TryGetValue(stem, out e))
            return e;

        return null;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');

    private static string StripExtension(string path)
    {
        int dot = path.LastIndexOf('.');
        int slash = path.LastIndexOf('/');
        return dot > slash ? path.Substring(0, dot) : path;
    }
}
