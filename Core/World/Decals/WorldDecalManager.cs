using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Resources;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util.Container;
using Helion.World.Blockmap;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Walls;
using Helion.World.Physics.Blockmap;

namespace Helion.World.Decals;

public sealed class WorldDecal
{
    public Line Line;
    public bool FrontSide;
    public WallLocation WallLocation;
    public double LineU;
    public double AnchorRelativeZ;
    public double BaseZ;
    public double BaseWidth;
    public double BaseHeight;
    public int TexWidth;
    public int TexHeight;
    public double LeftOffset;
    public double TopOffset;
    public float BaseXScale;
    public float BaseYScale;
    public string PicName;
    public bool IsShaded;
    public Color ShadeColor;
    public float BaseAlpha;
    public bool IsAdditive;
    public bool Fullbright;
    public bool FlipX;
    public bool FlipY;
    public DecalAnimatorDef? Animator;
    public int SpawnTick;
    public int SequenceOrder;

    public WorldDecal(
        Line line,
        bool frontSide,
        WallLocation wallLocation,
        double lineU,
        double anchorRelativeZ,
        double baseZ,
        double baseWidth,
        double baseHeight,
        int texWidth,
        int texHeight,
        double leftOffset,
        double topOffset,
        float baseXScale,
        float baseYScale,
        string picName,
        bool isShaded,
        Color shadeColor,
        float baseAlpha,
        bool isAdditive,
        bool fullbright,
        bool flipX,
        bool flipY,
        DecalAnimatorDef? animator,
        int spawnTick,
        int sequenceOrder)
    {
        Line = line;
        FrontSide = frontSide;
        WallLocation = wallLocation;
        LineU = lineU;
        AnchorRelativeZ = anchorRelativeZ;
        BaseZ = baseZ;
        BaseWidth = baseWidth;
        BaseHeight = baseHeight;
        TexWidth = texWidth;
        TexHeight = texHeight;
        LeftOffset = leftOffset;
        TopOffset = topOffset;
        BaseXScale = baseXScale;
        BaseYScale = baseYScale;
        PicName = picName;
        IsShaded = isShaded;
        ShadeColor = shadeColor;
        BaseAlpha = baseAlpha;
        IsAdditive = isAdditive;
        Fullbright = fullbright;
        FlipX = flipX;
        FlipY = flipY;
        Animator = animator;
        SpawnTick = spawnTick;
        SequenceOrder = sequenceOrder;
    }
}

/// <summary>
/// Manages active wall decals in a world with bounded FIFO eviction and zero per-tic overhead.
/// </summary>
public sealed class WorldDecalManager
{
    public const int MaxDecals = 512;

    private readonly List<WorldDecal> m_decals = new(256);
    private readonly Dictionary<string, (int Width, int Height, double LeftOffset, double TopOffset)> m_picMetricsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DynamicArray<BlockmapIntersect> m_sprayIntersections = new(32);
    private readonly Helion.Util.RandomGenerators.DoomRandom m_visualRandom = new(0x5DEC41);
    private int m_nextSequence;

    public IReadOnlyList<WorldDecal> Decals => m_decals;
    public int Count => m_decals.Count;
    public int NextVisualDiff() => m_visualRandom.NextDiff();
    public int NextVisualByte() => m_visualRandom.NextByte();

    public void Clear()
    {
        m_decals.Clear();
        m_nextSequence = 0;
    }

    public static int GetMaxDecals(IWorld world)
    {
        if (world.ZScriptRuntime != null &&
            world.ZScriptRuntime.TryGetCVar("cl_maxdecals", out var cv))
        {
            return Math.Max(0, cv.IntValue);
        }

        if (world.Config.TryGetSavedCVarValue("cl_maxdecals", out string savedVal) &&
            int.TryParse(savedVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return Math.Max(0, parsed);
        }

        return MaxDecals;
    }

    public void TrimDecals(IWorld world)
    {
        int maxDecals = GetMaxDecals(world);
        if (maxDecals <= 0)
        {
            m_decals.Clear();
            return;
        }

        int excess = m_decals.Count - maxDecals;
        if (excess > 0)
            m_decals.RemoveRange(0, excess);
    }

    public bool TrySpawnOnLine(
        WorldBase world,
        Line line,
        bool frontSide,
        Vec3D impactPos,
        string decalName,
        Color? bloodShadeOverride = null,
        int depth = 0)
    {
        if (depth > 2 || string.IsNullOrWhiteSpace(decalName))
            return false;

        var decalDefs = world.ArchiveCollection.Definitions.DecalDef;
        if (!decalDefs.HasAnyDecals)
            return false;

        int maxDecals = GetMaxDecals(world);
        if (maxDecals <= 0)
            return false;

        var resolved = decalDefs.Resolve(decalName, m_visualRandom);
        if (resolved == null)
            return false;

        // Spawn lowerdecal underneath first so primary decal draws cleanly over it
        if (!string.IsNullOrEmpty(resolved.LowerDecal))
            TrySpawnOnLine(world, line, frontSide, impactPos, resolved.LowerDecal, bloodShadeOverride, depth + 1);

        var side = frontSide ? line.Front : line.Back;
        if (side == null)
            return false;

        // Project impact onto line segment [0, lineLen]
        Vec2D start = line.Segment.Start;
        Vec2D delta = line.Segment.Delta;
        double lineLenSq = delta.X * delta.X + delta.Y * delta.Y;
        if (lineLenSq < 1e-4)
            return false;

        double lineLen = Math.Sqrt(lineLenSq);
        double t = ((impactPos.X - start.X) * delta.X + (impactPos.Y - start.Y) * delta.Y) / lineLenSq;
        t = Math.Clamp(t, 0.0, 1.0);
        double lineU = t * lineLen;

        // Determine which wall tier (Middle / Upper / Lower) was hit and verify it has a valid texture
        WallLocation loc = WallLocation.Middle;
        double anchorZ = side.Sector.Floor.Z;
        if (line.Back != null)
        {
            var otherSide = frontSide ? line.Back : line.Front;
            double myFloor = side.Sector.Floor.Z;
            double myCeil = side.Sector.Ceiling.Z;
            double otherFloor = otherSide.Sector.Floor.Z;
            double otherCeil = otherSide.Sector.Ceiling.Z;

            if (impactPos.Z <= otherFloor && otherFloor > myFloor)
            {
                loc = WallLocation.Lower;
                anchorZ = otherFloor;
            }
            else if (impactPos.Z >= otherCeil && otherCeil < myCeil)
            {
                loc = WallLocation.Upper;
                anchorZ = otherCeil;
            }
            else
            {
                // Two-sided opening without a solid wall unless middle texture exists
                if (side.Middle.TextureHandle == 0)
                    return false;
                loc = WallLocation.Middle;
                anchorZ = Math.Max(myFloor, otherFloor);
            }
        }

        // Skip sky walls
        var hitWall = loc switch
        {
            WallLocation.Upper => side.Upper,
            WallLocation.Lower => side.Lower,
            _ => side.Middle,
        };
        if (hitWall.TextureHandle == 0)
            return false;

        var (imgW, imgH, leftOffset, topOffset) = GetPicMetrics(world, resolved.Pic);
        if (imgW <= 0 || imgH <= 0)
            return false;

        float baseXScale = Math.Max(0.05f, resolved.XScale);
        float baseYScale = Math.Max(0.05f, resolved.YScale);
        double width = imgW * baseXScale;
        double height = imgH * baseYScale;
        bool flipX = resolved.FlipX ^ (resolved.RandomFlipX && (m_visualRandom.NextByte() & 1) != 0);
        bool flipY = resolved.FlipY ^ (resolved.RandomFlipY && (m_visualRandom.NextByte() & 1) != 0);

        Color shade = resolved.ShadeColor;
        if (resolved.UseBloodColor)
            shade = bloodShadeOverride ?? Color.FromInts(255, 110, 0, 0);

        var animator = decalDefs.ResolveAnimator(resolved.AnimatorName);

        // Evict oldest decal (or any fully-faded decal) if at capacity
        while (m_decals.Count >= maxDecals)
        {
            int removeIdx = 0;
            double nowSec = world.Gametick / 35.0;
            for (int i = 0; i < m_decals.Count; i++)
            {
                var d = m_decals[i];
                if (d.Animator != null && d.Animator.HasFader &&
                    (nowSec - d.SpawnTick / 35.0) >= d.Animator.DecayStart + d.Animator.DecayTime)
                {
                    removeIdx = i;
                    break;
                }
            }
            m_decals.RemoveAt(removeIdx);
        }

        m_decals.Add(new WorldDecal(
            line,
            frontSide,
            loc,
            lineU,
            impactPos.Z - anchorZ,
            impactPos.Z,
            width,
            height,
            imgW,
            imgH,
            leftOffset,
            topOffset,
            baseXScale,
            baseYScale,
            resolved.Pic,
            resolved.IsShaded,
            shade,
            resolved.Alpha,
            resolved.IsAdditive,
            resolved.Fullbright,
            flipX,
            flipY,
            animator,
            world.Gametick,
            ++m_nextSequence));

        return true;
    }

    public void SpawnFromHitscanWall(WorldBase world, Line line, Vec3D start, Vec3D impact, Entity shooter, EntityDefinition? puffDef)
    {
        if (puffDef != null && puffDef.Properties.NoDecal)
            return;

        string? decalName = puffDef?.Properties.Decal;
        if (string.IsNullOrEmpty(decalName) && puffDef != null)
            world.ArchiveCollection.Definitions.DecalDef.Generators.TryGetValue(puffDef.Name, out decalName);
        if (string.IsNullOrEmpty(decalName) && shooter.PlayerObj?.Weapon != null)
        {
            var wDef = shooter.PlayerObj.Weapon.Definition;
            if (!wDef.Properties.NoDecal)
            {
                decalName = wDef.Properties.Decal;
                if (string.IsNullOrEmpty(decalName))
                    world.ArchiveCollection.Definitions.DecalDef.Generators.TryGetValue(wDef.Name, out decalName);
            }
        }
        if (string.IsNullOrEmpty(decalName) || decalName.Equals("none", StringComparison.OrdinalIgnoreCase))
            return;

        bool frontSide = line.Segment.OnRight(start.XY);
        TrySpawnOnLine(world, line, frontSide, impact, decalName);
    }

    public void SpawnFromProjectileWallHit(WorldBase world, Entity projectile, Line line)
    {
        if (projectile.Properties.NoDecal)
            return;

        string? decalName = projectile.Definition.Properties.Decal;
        if (string.IsNullOrEmpty(decalName))
            world.ArchiveCollection.Definitions.DecalDef.Generators.TryGetValue(projectile.Definition.Name, out decalName);
        if (string.IsNullOrEmpty(decalName) || decalName.Equals("none", StringComparison.OrdinalIgnoreCase))
            return;

        bool frontSide = line.Segment.OnRight(projectile.PrevPosition.XY);
        Vec3D impact = new(projectile.Position.X, projectile.Position.Y, projectile.Position.Z + projectile.Height * 0.5);
        Color? shadeOverride = !string.IsNullOrEmpty(projectile.Properties.BloodColor)
            ? DecalDefDefinition.ParseShadeColor(projectile.Properties.BloodColor)
            : null;
        TrySpawnOnLine(world, line, frontSide, impact, decalName, shadeOverride);
    }

    public void SprayDecal(WorldBase world, Entity source, string decalName, double maxDistance, Vec3D offset,
        double? angleRadians = null, double? pitchRadians = null)
    {
        if (string.IsNullOrWhiteSpace(decalName) || decalName.Equals("none", StringComparison.OrdinalIgnoreCase))
            return;

        double dist = maxDistance > 0 ? maxDistance : 172.0;
        double angle = angleRadians ?? source.AngleRadians;
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);
        Vec3D start = new(
            source.Position.X + offset.X * cos - offset.Y * sin,
            source.Position.Y + offset.X * sin + offset.Y * cos,
            source.Position.Z + (source.PlayerObj != null ? source.PlayerObj.ViewHeight : source.Height * 0.5) + offset.Z);
        double pitch = pitchRadians ?? (source.PlayerObj != null ? source.PlayerObj.PitchRadians : source.PitchRadians);
        double cosP = Math.Cos(pitch);
        Vec3D end = new(start.X + cos * cosP * dist, start.Y + sin * cosP * dist, start.Z + Math.Sin(pitch) * dist);

        // Blockmap line raycast for the closest solid wall hit
        Line? bestLine = null;
        double bestT = 2.0;
        var seg = new Seg2D(start.XY, end.XY);

        m_sprayIntersections.Clear();
        world.BlockmapTraverser.ShootTraverse(seg, m_sprayIntersections, includeEntities: false);
        for (int i = 0; i < m_sprayIntersections.Length; i++)
        {
            ref var bi = ref m_sprayIntersections.Data[i];
            if (bi.SegTime < 0 || bi.SegTime >= bestT)
                continue;
            if (bi.GetIndex(out int idx) != IntersectType.Line)
                continue;
            int lineId = world.Blockmap.BlockLines[idx].LineId;
            if ((uint)lineId >= (uint)world.Lines.Count)
                continue;
            var line = world.Lines[lineId];
            double hitZ = start.Z + (end.Z - start.Z) * bi.SegTime;
            bool solid = line.Back == null;
            if (!solid)
            {
                double maxFloor = Math.Max(line.Front.Sector.Floor.Z, line.Back!.Sector.Floor.Z);
                double minCeil = Math.Min(line.Front.Sector.Ceiling.Z, line.Back.Sector.Ceiling.Z);
                if (hitZ <= maxFloor || hitZ >= minCeil)
                    solid = true;
            }
            if (solid)
            {
                bestT = bi.SegTime;
                bestLine = line;
            }
        }

        if (bestLine != null)
        {
            Vec3D impact = new(
                start.X + (end.X - start.X) * bestT,
                start.Y + (end.Y - start.Y) * bestT,
                start.Z + (end.Z - start.Z) * bestT);
            bool frontSide = bestLine.Segment.OnRight(start.XY);
            Color? shadeOverride = !string.IsNullOrEmpty(source.Properties.BloodColor)
                ? DecalDefDefinition.ParseShadeColor(source.Properties.BloodColor)
                : null;
            TrySpawnOnLine(world, bestLine, frontSide, impact, decalName, shadeOverride);
        }
    }

    private (int Width, int Height, double LeftOffset, double TopOffset) GetPicMetrics(WorldBase world, string picName)
    {
        if (m_picMetricsCache.TryGetValue(picName, out var cached))
            return cached;

        // Fast header-only path: read PNG IHDR+grAb or Doom patch dimensions without running full
        // ImageSharp/zlib pixel decompression + palette matching on the playsim thread.
        if (TryGetHeaderPicMetrics(world, picName, out var fastMetrics))
        {
            m_picMetricsCache[picName] = fastMetrics;
            return fastMetrics;
        }

        var img = world.ArchiveCollection.ImageRetriever.Get(picName, ResourceNamespace.Graphics)
            ?? world.ArchiveCollection.ImageRetriever.Get(picName, ResourceNamespace.Textures)
            ?? world.ArchiveCollection.ImageRetriever.Get(picName, ResourceNamespace.Sprites);
        if (img == null)
        {
            var fallback = (32, 32, 16.0, 16.0);
            m_picMetricsCache[picName] = fallback;
            return fallback;
        }

        // Respect explicit PNG grAb / Doom patch offsets (e.g. top-anchored blood smears BSPLNEW4/5 with grAb=(16,7)
        // so vertical stretcher animators drip downward from the impact point); fall back to geometric center only
        // when the graphic carries no offset metadata.
        double leftOff = img.Offset != Vec2I.Zero ? img.Offset.X : img.Width * 0.5;
        double topOff = img.Offset != Vec2I.Zero ? img.Offset.Y : img.Height * 0.5;
        var metrics = (img.Width, img.Height, leftOff, topOff);
        m_picMetricsCache[picName] = metrics;
        return metrics;
    }

    private static bool TryGetHeaderPicMetrics(
        WorldBase world,
        string picName,
        out (int Width, int Height, double LeftOffset, double TopOffset) metrics)
    {
        metrics = default;
        var archives = world.ArchiveCollection;
        if (archives.Definitions.TexturesDef.Remaps.Count > 0 &&
            archives.Definitions.TexturesDef.Remaps.ContainsKey(picName))
            return false;

        // Check explicit composite TextureDefinition first (matches ArchiveImageRetriever precedence).
        var explicitDef = archives.Definitions.Textures.GetOnly(picName, ResourceNamespace.Graphics);
        if (explicitDef != null && !explicitDef.IsAutoImageTexture)
        {
            (int dw, int dh) = explicitDef.Dimension;
            if (dw <= 0 || dh <= 0)
                return false;
            int ox = (int)Math.Round(explicitDef.Options.Offset.X);
            int oy = (int)Math.Round(explicitDef.Options.Offset.Y);
            metrics = (dw, dh, ox != 0 || oy != 0 ? ox : dw * 0.5, ox != 0 || oy != 0 ? oy : dh * 0.5);
            return true;
        }

        Entry? entry = archives.Entries.FindByNamespace(picName, ResourceNamespace.Graphics)
            ?? archives.Entries.FindByNamespace(picName, ResourceNamespace.Textures);
        if (entry == null || entry.Namespace == ResourceNamespace.Sprites)
            return false;

        string fullPath = entry.Path.FullPath;
        if (fullPath.StartsWith("hires/", StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith("hires\\", StringComparison.OrdinalIgnoreCase))
            return false;

        byte[] data = entry.ReadData();
        if (TryReadPngHeaderMetrics(data, out int w, out int h, out Vec2I offset) ||
            TryReadDoomPatchHeaderMetrics(data, out w, out h, out offset))
        {
            double leftOff = offset != Vec2I.Zero ? offset.X : w * 0.5;
            double topOff = offset != Vec2I.Zero ? offset.Y : h * 0.5;
            metrics = (w, h, leftOff, topOff);
            return true;
        }

        return false;
    }

    public static bool TryReadPngHeaderMetrics(ReadOnlySpan<byte> data, out int width, out int height, out Vec2I offset)
    {
        width = 0;
        height = 0;
        offset = Vec2I.Zero;
        if (data.Length < 33 || data[0] != 137 || data[1] != (byte)'P' || data[2] != (byte)'N' || data[3] != (byte)'G')
            return false;
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return false;

        width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        if (width <= 0 || height <= 0)
            return false;

        int pos = 8;
        while (pos + 12 <= data.Length)
        {
            int chunkLen = BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos, 4));
            if (chunkLen < 0 || pos + 12L + chunkLen > data.Length)
                break;

            byte c0 = data[pos + 4], c1 = data[pos + 5], c2 = data[pos + 6], c3 = data[pos + 7];
            if (c0 == (byte)'g' && c1 == (byte)'r' && c2 == (byte)'A' && c3 == (byte)'b' && chunkLen >= 8)
            {
                int x = BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos + 8, 4));
                int y = BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos + 12, 4));
                offset = new Vec2I(x, y);
                break;
            }
            if (c0 == (byte)'I' && c1 == (byte)'E' && c2 == (byte)'N' && c3 == (byte)'D')
                break;

            pos += 12 + chunkLen;
        }
        return true;
    }

    public static bool TryReadDoomPatchHeaderMetrics(ReadOnlySpan<byte> data, out int width, out int height, out Vec2I offset)
    {
        width = 0;
        height = 0;
        offset = Vec2I.Zero;
        if (data.Length < 12)
            return false;
        // Reject PNG, JPG, BMP
        if ((data[0] == 137 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G') ||
            (data[0] == 0xFF && data[1] == 0xD8) ||
            (data[0] == (byte)'B' && data[1] == (byte)'M'))
            return false;

        short w = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(0, 2));
        short h = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(2, 2));
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096)
            return false;

        int tableEnd = 8 + w * 4;
        if (data.Length < tableEnd)
            return false;

        int col0 = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));
        if (col0 < tableEnd || col0 >= data.Length)
            return false;

        short left = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(4, 2));
        short top = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(6, 2));
        width = w;
        height = h;
        offset = new Vec2I(left, top);
        return true;
    }
}
