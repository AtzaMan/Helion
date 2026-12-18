using System;
using System.Collections.Generic;
using Helion.Geometry.Vectors;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.ZDoom;
using Helion.World.Entities.Definition;
using NLog;

namespace Helion.Resources.Models;

/// <summary>
/// A single resolved sub-model + surface + skin ready to be bound to a GPU mesh in <see cref="ModelManager"/>.
/// </summary>
public sealed class ResolvedModelPart
{
    public int PartId { get; }
    public MeshModelData Model { get; }
    public int SurfaceIndex { get; }
    public int ModelFrameIndex { get; }
    public string SkinPath { get; }

    public ResolvedModelPart(int partId, MeshModelData model, int surfaceIndex, int modelFrameIndex, string skinPath)
    {
        PartId = partId;
        Model = model;
        SurfaceIndex = surfaceIndex;
        ModelFrameIndex = modelFrameIndex;
        SkinPath = skinPath;
    }
}

/// <summary>
/// Resolved 3D model binding for a specific (Actor, Sprite, Frame) tuple.
/// </summary>
public sealed class ResolvedModelFrame
{
    public ResolvedModelPart[] Parts { get; }
    public Vec3D Scale { get; }
    public Vec3D Offset { get; }
    public double AngleOffsetDegrees { get; }
    public double PitchOffsetDegrees { get; }
    public double RollOffsetDegrees { get; }
    public double RotationSpeed { get; }
    public Vec3D RotationVector { get; }
    public ModelDefFlags Flags { get; }
    public Vec3F BoundsMin { get; }
    public Vec3F BoundsMax { get; }

    public ResolvedModelFrame(
        ResolvedModelPart[] parts,
        Vec3D scale,
        Vec3D offset,
        double angleOffsetDegrees,
        double pitchOffsetDegrees,
        double rollOffsetDegrees,
        double rotationSpeed,
        Vec3D rotationVector,
        ModelDefFlags flags,
        Vec3F boundsMin,
        Vec3F boundsMax)
    {
        Parts = parts;
        Scale = scale;
        Offset = offset;
        AngleOffsetDegrees = angleOffsetDegrees;
        PitchOffsetDegrees = pitchOffsetDegrees;
        RollOffsetDegrees = rollOffsetDegrees;
        RotationSpeed = rotationSpeed;
        RotationVector = rotationVector;
        Flags = flags;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
    }
}

/// <summary>
/// Manages loaded MD3/MD2 3D models and resolves MODELDEF bindings for entities in O(1) time.
/// </summary>
public sealed class ModelManager
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly Dictionary<string, MeshModelData> m_modelsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ResolvedModelPart> m_allParts = [];
    private readonly Dictionary<PartKey, ResolvedModelPart> m_partDedupe = [];
    private readonly Dictionary<int, Dictionary<long, ResolvedModelFrame>> m_actorFrameLookup = [];
    private bool[] m_hasModelForEntityDefId = [];

    private readonly record struct PartKey(MeshModelData Model, int SurfaceIndex, int FrameIndex, string SkinPath);

    public bool HasAnyModels => m_allParts.Count > 0;
    public int ModelFileCount => m_modelsByPath.Count;
    public int ResolvedPartCount => m_allParts.Count;
    public int BoundActorCount => m_actorFrameLookup.Count;
    public IReadOnlyList<ResolvedModelPart> AllParts => m_allParts;

    public void Load(ArchiveCollection archives)
    {
        m_modelsByPath.Clear();
        m_allParts.Clear();
        m_partDedupe.Clear();
        m_actorFrameLookup.Clear();
        m_hasModelForEntityDefId = [];

        var blocks = archives.Definitions.ModelDef.Blocks;
        if (blocks.Count == 0)
            return;

        var composer = archives.EntityDefinitionComposer;
        var allDefs = composer.GetEntityDefinitions();
        int maxDefId = 0;
        for (int i = 0; i < allDefs.Count; i++)
        {
            if (allDefs[i].Id > maxDefId)
                maxDefId = allDefs[i].Id;
        }
        m_hasModelForEntityDefId = new bool[maxDefId + 1];

        // Group frames per (actorDef, spriteName, spriteFrame) across blocks (later blocks override earlier same frame,
        // while multiple blocks for different sub-models or different frames accumulate cleanly).
        var pendingByActor = new Dictionary<int, Dictionary<long, ResolvedModelFrame>>();

        foreach (var block in blocks)
        {
            EntityDefinition? entityDef = composer.GetByExactName(block.ActorName) ?? composer.GetByName(block.ActorName);
            if (entityDef == null)
                continue;

            // Load referenced model files in this block
            var loadedSubModels = new Dictionary<int, MeshModelData>();
            foreach (var (modelIdx, file) in block.Models)
            {
                string fullPath = CombineModelPath(block.Path, file);
                MeshModelData? modelData = GetOrLoadModel(archives, file, fullPath);
                if (modelData != null)
                    loadedSubModels[modelIdx] = modelData;
            }

            if (loadedSubModels.Count == 0)
                continue;

            // Group block's frame mappings by (sprite, spriteFrame) so multi-submodel bindings combine cleanly
            var blockFrames = new Dictionary<(string Sprite, int Frame), List<ModelDefFrameMapping>>();
            foreach (var mapping in block.Frames)
            {
                var key = (mapping.SpriteName, mapping.SpriteFrame);
                if (!blockFrames.TryGetValue(key, out var list))
                {
                    list = [];
                    blockFrames[key] = list;
                }
                list.Add(mapping);
            }

            Vec3D effectiveOffset = new(block.Offset.X, block.Offset.Y, block.Offset.Z + block.ZOffset);

            foreach (var ((spriteName, spriteFrame), mappings) in blockFrames)
            {
                int spriteIndex = archives.EntityFrameTable.GetSpriteIndex(spriteName);
                if (spriteIndex < 0)
                    continue;

                var parts = new List<ResolvedModelPart>();
                Vec3F bMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
                Vec3F bMax = new(float.MinValue, float.MinValue, float.MinValue);

                foreach (var mapping in mappings)
                {
                    if (!loadedSubModels.TryGetValue(mapping.ModelIndex, out var modelData))
                        continue;

                    int modelFrame = mapping.ModelFrameIndex >= 0
                        ? Math.Clamp(mapping.ModelFrameIndex, 0, Math.Max(0, modelData.FrameCount - 1))
                        : modelData.FindFrameIndex(mapping.ModelFrameName);

                    for (int s = 0; s < modelData.Surfaces.Length; s++)
                    {
                        var surf = modelData.Surfaces[s];
                        string skinRel;
                        if (mapping.SurfaceSkins != null && mapping.SurfaceSkins.TryGetValue(s, out string? frameSurfSkin))
                            skinRel = frameSurfSkin;
                        else if (block.SurfaceSkins.TryGetValue((mapping.ModelIndex, s), out string? surfSkin))
                            skinRel = surfSkin;
                        else if (!string.IsNullOrEmpty(mapping.SkinPath))
                            skinRel = mapping.SkinPath;
                        else if (block.Skins.TryGetValue(mapping.ModelIndex, out string? modelSkin))
                            skinRel = modelSkin;
                        else
                            skinRel = surf.DefaultSkin;

                        string resolvedSkinPath = ResolveSkinPath(archives, block.Path, skinRel);
                        var part = GetOrCreatePart(modelData, s, modelFrame, resolvedSkinPath);
                        parts.Add(part);

                        var frameMesh = surf.GetFrame(modelFrame);
                        if (frameMesh.BoundsMin.X < bMin.X) bMin.X = frameMesh.BoundsMin.X;
                        if (frameMesh.BoundsMin.Y < bMin.Y) bMin.Y = frameMesh.BoundsMin.Y;
                        if (frameMesh.BoundsMin.Z < bMin.Z) bMin.Z = frameMesh.BoundsMin.Z;
                        if (frameMesh.BoundsMax.X > bMax.X) bMax.X = frameMesh.BoundsMax.X;
                        if (frameMesh.BoundsMax.Y > bMax.Y) bMax.Y = frameMesh.BoundsMax.Y;
                        if (frameMesh.BoundsMax.Z > bMax.Z) bMax.Z = frameMesh.BoundsMax.Z;
                    }
                }

                if (parts.Count == 0)
                    continue;

                if (bMin.X > bMax.X)
                    bMin = bMax = Vec3F.Zero;

                long frameKey = PackSpriteFrameKey(spriteIndex, spriteFrame);
                if (!pendingByActor.TryGetValue(entityDef.Id, out var actorMap))
                {
                    actorMap = [];
                    pendingByActor[entityDef.Id] = actorMap;
                }

                actorMap[frameKey] = new ResolvedModelFrame(
                    parts.ToArray(),
                    block.Scale,
                    effectiveOffset,
                    block.AngleOffset,
                    block.PitchOffset,
                    block.RollOffset,
                    block.RotationSpeed,
                    block.RotationVector,
                    block.Flags,
                    bMin,
                    bMax);

                if ((uint)entityDef.Id < (uint)m_hasModelForEntityDefId.Length)
                    m_hasModelForEntityDefId[entityDef.Id] = true;
            }
        }

        foreach (var kv in pendingByActor)
            m_actorFrameLookup[kv.Key] = kv.Value;

        if (m_allParts.Count > 0)
            Log.Info("Loaded {0} 3D model files ({1} parts) bound to {2} actor definitions.",
                m_modelsByPath.Count, m_allParts.Count, m_actorFrameLookup.Count);
    }

    public bool HasModelForEntityDef(int entityDefId) =>
        (uint)entityDefId < (uint)m_hasModelForEntityDefId.Length && m_hasModelForEntityDefId[entityDefId];

    public ResolvedModelFrame? TryGetModelFrame(int entityDefId, int spriteIndex, int frame)
    {
        if (!HasModelForEntityDef(entityDefId))
            return null;

        if (!m_actorFrameLookup.TryGetValue(entityDefId, out var map))
            return null;

        return map.TryGetValue(PackSpriteFrameKey(spriteIndex, frame), out var resolved) ? resolved : null;
    }

    private static long PackSpriteFrameKey(int spriteIndex, int frame) =>
        ((long)spriteIndex << 8) | (uint)(frame & 0xFF);

    private MeshModelData? GetOrLoadModel(ArchiveCollection archives, string fullPath, string rawFile)
    {
        if (m_modelsByPath.TryGetValue(fullPath, out var existing))
            return existing;

        Entry? entry = archives.FindEntryByPath(fullPath) ?? archives.FindEntryByPath(rawFile);
        if (entry == null)
            return null;

        MeshModelData? parsed = entry.Path.FullPath.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)
            ? ObjModelParser.Parse(entry.ReadData(), entry.Path.FullPath)
            : Md3Md2Parser.Parse(entry.ReadData(), entry.Path.FullPath);
        if (parsed != null)
            m_modelsByPath[fullPath] = parsed;

        return parsed;
    }

    private static string ResolveSkinPath(ArchiveCollection archives, string basePath, string skinRel)
    {
        if (string.IsNullOrWhiteSpace(skinRel))
            return string.Empty;

        string cleaned = skinRel.Replace('\\', '/').TrimStart('/');
        string combined = CombineModelPath(basePath, cleaned);
        if (archives.FindEntryByPath(combined) != null)
            return combined;
        if (archives.FindEntryByPath(cleaned) != null)
            return cleaned;

        // Fall back to bare filename within basePath
        int slash = cleaned.LastIndexOf('/');
        if (slash >= 0)
        {
            string fileOnly = CombineModelPath(basePath, cleaned[(slash + 1)..]);
            if (archives.FindEntryByPath(fileOnly) != null)
                return fileOnly;
        }

        return combined;
    }

    private static string CombineModelPath(string basePath, string file)
    {
        string cleanFile = file.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(basePath))
            return cleanFile;
        if (cleanFile.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase))
            return cleanFile;
        return $"{basePath}/{cleanFile}";
    }

    private ResolvedModelPart GetOrCreatePart(MeshModelData model, int surfaceIndex, int frameIndex, string skinPath)
    {
        var key = new PartKey(model, surfaceIndex, frameIndex, skinPath.ToUpperInvariant());
        if (m_partDedupe.TryGetValue(key, out var existing))
            return existing;

        var part = new ResolvedModelPart(m_allParts.Count, model, surfaceIndex, frameIndex, skinPath);
        m_allParts.Add(part);
        m_partDedupe[key] = part;
        return part;
    }
}
