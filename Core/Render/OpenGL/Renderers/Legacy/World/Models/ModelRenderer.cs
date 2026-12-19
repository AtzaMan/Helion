using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GlmSharp;
using Helion.Geometry.Vectors;
using Helion.Render.Common.Shared;
using Helion.Render.OpenGL.Renderers.Legacy.World.Data;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Render.OpenGL.Renderers.Legacy.World.Geometry.Static;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;
using Helion.Render.OpenGL.Shared;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.Models;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Container;
using Helion.Util.Profiling.Timers;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Geometry.Sectors;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Models;

/// <summary>
/// Instanced OpenGL renderer for GZDoom MODELDEF MD3/MD2 3D models (blood pools, tracers, decorations, vehicles).
/// Shares Helion's <see cref="VoxelProgram"/> shaders so 3D models integrate identically with Doom lighting,
/// fog, spotlights, OIT transparency, additive/subtract blending, and Spectre fuzz refraction.
/// </summary>
public sealed class ModelRenderer : StyleRendererBase, IDisposable
{
    private const int StyleCount = 6; // Normal, Translucent, Add, ColorAdd, Fuzzy, Subtract
    private const double DegToRad = Math.PI / 180.0;
    private const int MaxStackedStaticFlatModelsPerBucket = 3;

    private readonly record struct MeshCacheKey(int PartId, int ColorMapIndex, ModelSkinShadeMode ShadeMode, uint ShadeColor);

    private readonly struct VisibleModelEntity
    {
        public readonly Entity Entity;
        public readonly ResolvedModelFrame Frame;
        public readonly RenderDataStyle Style;
        public readonly int ColorMapIndex;
        public readonly float SurfaceOptions;
        public readonly float RenderOptions;
        public readonly float BoundCenterZ;
        public readonly float BoundRadius;
        public readonly bool HasTranslationTable;
        public readonly bool IsDynamicOrientation;
        public readonly ModelSkinShadeMode ShadeMode;
        public readonly uint ShadeColor;
        public readonly Vec3F CachedRow0;
        public readonly Vec3F CachedRow1;
        public readonly Vec3F CachedRow2;
        public readonly Vec3F CachedOffset;

        public VisibleModelEntity(
            Entity entity,
            ResolvedModelFrame frame,
            RenderDataStyle style,
            int colorMapIndex,
            float surfaceOptions,
            float renderOptions,
            float boundCenterZ,
            float boundRadius,
            bool hasTranslationTable,
            bool isDynamicOrientation,
            ModelSkinShadeMode shadeMode,
            uint shadeColor,
            Vec3F cachedRow0,
            Vec3F cachedRow1,
            Vec3F cachedRow2,
            Vec3F cachedOffset)
        {
            Entity = entity;
            Frame = frame;
            Style = style;
            ColorMapIndex = colorMapIndex;
            SurfaceOptions = surfaceOptions;
            RenderOptions = renderOptions;
            BoundCenterZ = boundCenterZ;
            BoundRadius = boundRadius;
            HasTranslationTable = hasTranslationTable;
            IsDynamicOrientation = isDynamicOrientation;
            ShadeMode = shadeMode;
            ShadeColor = shadeColor;
            CachedRow0 = cachedRow0;
            CachedRow1 = cachedRow1;
            CachedRow2 = cachedRow2;
            CachedOffset = cachedOffset;
        }
    }

    private sealed class ModelBatch
    {
        public readonly GLModelMesh Mesh;
        public readonly DynamicArray<VoxelInstanceVertex> Instances = new(16);

        public ModelBatch(GLModelMesh mesh) => Mesh = mesh;
        public void Clear() => Instances.Clear();
    }

    private readonly IConfig m_config;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly RenderProfiler m_renderProfiler;
    private readonly WorldRenderPrograms m_programs;

    private readonly Dictionary<MeshCacheKey, GLModelMesh> m_meshCache = [];
    private readonly Dictionary<MeshCacheKey, ModelBatch>[] m_batchesByStyle = new Dictionary<MeshCacheKey, ModelBatch>[StyleCount];
    private readonly List<ModelBatch>[] m_activeBatchesByStyle = new List<ModelBatch>[StyleCount];
    private readonly bool[] m_hasStyle = new bool[StyleCount];
    private readonly List<VisibleModelEntity> m_visibleEntities = new(256);
    private readonly Dictionary<long, int> m_staticFloorPileCounts = new(256);
    private GLModelMesh?[] m_defaultMeshByPartId = [];
    private readonly ModelBatch?[][] m_defaultBatchesByStyle = new ModelBatch?[StyleCount][];

    private FrustumPlanes m_frameFrustum;
    private mat4 m_lastMvp;
    private bool m_spriteAlpha;
    private bool m_anyDynamicModel;
    private bool m_batchesBuiltForCurrentTick;
    private bool m_hasOpaque;
    private bool m_hasFuzz;
    private bool m_hasOitAlpha;
    private bool m_hasDirectBlend;
    private int m_batchGeneration;
    private bool m_disposed;

    public ModelRenderer(IConfig config, ArchiveCollection archiveCollection, RenderProfiler renderProfiler, WorldRenderPrograms programs)
    {
        m_config = config;
        m_archiveCollection = archiveCollection;
        m_renderProfiler = renderProfiler;
        m_programs = programs;

        for (int i = 0; i < StyleCount; i++)
        {
            m_batchesByStyle[i] = [];
            m_activeBatchesByStyle[i] = [];
            m_defaultBatchesByStyle[i] = [];
        }
    }

    public bool HasOpaqueToRender() => m_hasOpaque;
    public bool HasOitAlphaToRender() => m_hasOitAlpha;
    public bool HasDirectBlendToRender() => m_hasDirectBlend;
    public new bool HasAlphaToRender() => m_hasOitAlpha || m_hasDirectBlend;
    public override bool HasStyleToRender(RenderDataStyle style) => HasDataToRenderByStyle(style);
    public bool HasDataToRenderByStyle(RenderDataStyle style)
    {
        int slot = StyleToSlot(style);
        return (uint)slot < StyleCount && m_hasStyle[slot];
    }

    public void Clear()
    {
        m_visibleEntities.Clear();
        m_staticFloorPileCounts.Clear();
        m_spriteAlpha = m_config.Render.SpriteTransparency;
        m_anyDynamicModel = false;
        m_batchesBuiltForCurrentTick = false;
    }

    public void ResetInterpolation()
    {
        ClearBatches();
        m_batchesBuiltForCurrentTick = false;
    }

    /// <summary>
    /// Checks if the entity's current sprite frame maps to a MODELDEF MD3/MD2 model and queues it for 3D rendering.
    /// Returns true if handled as a 3D model (caller should skip voxel and 2D sprite rendering).
    /// </summary>
    public bool TryRenderEntity(Entity entity, TransferHeightView transferHeightView)
    {
        var models = m_archiveCollection.Models;
        if (!models.HasAnyModels || !models.HasModelForEntityDef(entity.Definition.Id))
            return false;

        var frame = entity.FrameState.Frame;
        int spriteIndex = entity.ScriptSpriteIndex >= 0 ? entity.ScriptSpriteIndex : frame.SpriteIndex;
        int frameIndex = entity.ScriptFrame >= 0 ? entity.ScriptFrame : frame.Frame;
        var resolved = models.TryGetModelFrame(entity.Definition.Id, spriteIndex, frameIndex);
        if (resolved == null)
            return false;

        if (IsFlatCeilingDecalOnSky(entity, resolved))
            return true;

        bool ignoreScale = (resolved.Flags & ModelDefFlags.IgnoreScale) != 0;
        double actorScaleX = (!ignoreScale && entity.Scale.X != 0) ? Math.Abs(entity.Scale.X) : 1.0;
        double actorScaleY = (!ignoreScale && entity.Scale.Y != 0) ? Math.Abs(entity.Scale.Y) : 1.0;
        double sx = Math.Abs(resolved.Scale.X) * actorScaleX;
        double sy = Math.Abs(resolved.Scale.Y) * actorScaleX;
        double sz = Math.Abs(resolved.Scale.Z) * actorScaleY;

        float bx = (resolved.BoundsMax.X - resolved.BoundsMin.X) * (float)sx;
        float by = (resolved.BoundsMax.Y - resolved.BoundsMin.Y) * (float)sy;
        float bz = (resolved.BoundsMax.Z - resolved.BoundsMin.Z) * (float)sz;
        float boundCenterZ = (resolved.BoundsMin.Z + resolved.BoundsMax.Z) * 0.5f * (float)sz + (float)resolved.Offset.Z;
        float boundRadius = 0.5f * MathF.Sqrt(bx * bx + by * by + bz * bz)
            + MathF.Abs((float)resolved.Offset.X) + MathF.Abs((float)resolved.Offset.Y) + MathF.Abs((float)resolved.Offset.Z) + 16.0f;

        bool isDynamicOrientation = (resolved.Flags & ModelDefFlags.Rotating) != 0 ||
            ((resolved.Flags & ModelDefFlags.PitchFromMomentum) != 0 &&
             (entity.Velocity.X != 0 || entity.Velocity.Y != 0 || entity.Velocity.Z != 0));
        bool isStationary = entity.Position == entity.PrevPosition &&
            entity.Velocity.X == 0 && entity.Velocity.Y == 0 && entity.Velocity.Z == 0;

        var shadow = entity.Flags.Shadow() || entity.RenderStyle == RenderStyle.Fuzzy;
        int colorMapIndex = entity.Properties.ColormapIndex ?? entity.GetTranslationColorMap();

        // Cap extreme overdraw from dense pileups of settled flat floor/ceiling decals (e.g. hundreds of
        // overlapping Brutal Doom blood pools on the same 12x12 floor patch) while keeping lush layering.
        if (!isDynamicOrientation &&
            isStationary &&
            bz <= 4.0f &&
            entity.FrameState.CurrentTick == -1 &&
            entity.Flags.ThruActors() &&
            !entity.Flags.Solid() &&
            !entity.Flags.Shootable() &&
            !entity.Flags.Special() &&
            !entity.Flags.CountKill() &&
            !entity.Flags.CountItem() &&
            !entity.IsPlayer)
        {
            int qx = (int)Math.Floor(entity.Position.X * (1.0 / 12.0));
            int qy = (int)Math.Floor(entity.Position.Y * (1.0 / 12.0));
            int qz = (int)Math.Floor(entity.Position.Z * (1.0 / 8.0));
            long pileKey = ((long)(qx & 0xFFFFF)) |
                           (((long)(qy & 0xFFFFF)) << 20) |
                           (((long)(qz & 0xFFFF)) << 40) |
                           (((long)(colorMapIndex & 0xFF)) << 56);
            ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(m_staticFloorPileCounts, pileKey, out _);
            if (count >= MaxStackedStaticFlatModelsPerBucket)
                return true;
            count++;
        }

        Vec3F cachedRow0 = default, cachedRow1 = default, cachedRow2 = default, cachedOffset = default;
        if (!isDynamicOrientation)
            ComputeModelMatrix(entity, resolved, 0, 1.0, paused: true, out cachedRow0, out cachedRow1, out cachedRow2, out cachedOffset);
        if (isDynamicOrientation || entity.Position != entity.PrevPosition)
            m_anyDynamicModel = true;

        bool hasTranslationTable = colorMapIndex > 0 &&
            m_archiveCollection.Definitions.DecorateTranslationTables.ContainsKey(colorMapIndex);

        var sector = entity.LightSector3D ?? entity.Sector.GetRenderSector(transferHeightView);
        bool isFullBright = entity.Flags.Bright() || frame.Properties.Bright;

        int fuzz = shadow ? 1 : 0;
        RenderStyle renderStyle;
        if (shadow)
        {
            renderStyle = RenderStyle.Fuzzy;
        }
        else if (!m_spriteAlpha)
        {
            renderStyle = entity.RenderStyle switch
            {
                RenderStyle.Stencil => RenderStyle.Stencil,
                RenderStyle.AddStencil => RenderStyle.AddStencil,
                RenderStyle.Shaded => RenderStyle.Shaded,
                RenderStyle.AddShaded => RenderStyle.AddShaded,
                _ => RenderStyle.Normal,
            };
        }
        else
        {
            renderStyle = entity.RenderStyle;
        }

        ModelSkinShadeMode shadeMode;
        uint shadeColor;
        if (renderStyle is RenderStyle.Shaded or RenderStyle.AddShaded)
        {
            shadeMode = ModelSkinShadeMode.Shaded;
            shadeColor = entity.HasStencilColor ? entity.ScriptShadeColor : 0u;
        }
        else if (renderStyle is RenderStyle.Stencil or RenderStyle.AddStencil)
        {
            shadeMode = ModelSkinShadeMode.Stencil;
            shadeColor = entity.HasStencilColor ? entity.ScriptShadeColor : 0u;
        }
        else
        {
            shadeMode = ModelSkinShadeMode.None;
            shadeColor = 0u;
        }

        float entityAlpha = entity.Alpha;
        if (m_spriteAlpha)
        {
            if (entity.RenderStyle == RenderStyle.ColorAddFullBright)
                renderStyle = isFullBright ? RenderStyle.ColorAdd : RenderStyle.Translucent;
            else if (entity.RenderStyle == RenderStyle.ColorAddExplosion)
                renderStyle = entity.Flags.Missile() ? RenderStyle.Normal : RenderStyle.ColorAdd;
        }
        if (renderStyle == RenderStyle.ColorAdd)
            entityAlpha = 1.0f;

        // If a Decorate translation table or Stencil/Shaded fill is baked into the skin texture, pass colormap index 0
        // to the shader so the shader doesn't double-translate in palette mode.
        int shaderColorMapIndex = (hasTranslationTable || shadeMode != ModelSkinShadeMode.None) ? 0 : colorMapIndex;
        float alpha = (m_spriteAlpha || shadeMode != ModelSkinShadeMode.None) ? Math.Clamp(entityAlpha, 0f, 1f) : 1.0f;
        if (renderStyle == RenderStyle.Normal && alpha < 0.995f && m_spriteAlpha)
            renderStyle = RenderStyle.Translucent;

        int lightLevel = isFullBright
            ? 255
            : (sector.TransferFloorLightSector.LightLevel + sector.TransferCeilingLightSector.LightLevel) / 2;

        float surfaceOptions = VertexOptions.EntityPackSurface(alpha, fuzz, 0, shaderColorMapIndex, lightLevel);
        int lightBufferIdx = Renderer.GetLightBufferIndex(
            sector,
            WorldStatic.Sector3D && sector.Sectors3D.Length > 0 ? LightBufferType.Wall : LightBufferType.Floor);
        float renderOptions = VertexOptions.EntityPackRender(lightBufferIdx, 0);

        RenderDataStyle dataStyle = ToRenderDataStyle(renderStyle);
        m_visibleEntities.Add(new VisibleModelEntity(
            entity, resolved, dataStyle, colorMapIndex, surfaceOptions, renderOptions,
            boundCenterZ, boundRadius, hasTranslationTable, isDynamicOrientation, shadeMode, shadeColor,
            cachedRow0, cachedRow1, cachedRow2, cachedOffset));
        return true;
    }

    public void PrepareFrame(IWorld world, RenderInfo renderInfo, bool renderTickChange = true)
    {
        if (m_visibleEntities.Count == 0)
        {
            if (m_hasOpaque || HasAlphaToRender() || m_hasFuzz)
                ClearBatches();
            m_batchesBuiltForCurrentTick = false;
            return;
        }

        if (!renderTickChange && !m_anyDynamicModel && m_batchesBuiltForCurrentTick && m_lastMvp == renderInfo.Uniforms.Mvp)
            return;

        ClearBatches();
        m_batchGeneration++;
        m_lastMvp = renderInfo.Uniforms.Mvp;
        m_batchesBuiltForCurrentTick = true;
        Frustum.SetFrustumPlanes(ref renderInfo.Uniforms.Mvp, ref m_frameFrustum);

        int gametick = world.Gametick;
        double tickFrac = renderInfo.TickFraction;
        bool paused = world.DrawPause;

        for (int i = 0; i < m_visibleEntities.Count; i++)
        {
            var item = m_visibleEntities[i];
            var entity = item.Entity;
            if (entity.IsDisposed || IsFlatCeilingDecalOnSky(entity, item.Frame))
                continue;

            double cx = entity.PrevPosition.X + (entity.Position.X - entity.PrevPosition.X) * tickFrac + entity.WorldOffset.X;
            double cy = entity.PrevPosition.Y + (entity.Position.Y - entity.PrevPosition.Y) * tickFrac + entity.WorldOffset.Y;
            double cz = entity.PrevPosition.Z + (entity.Position.Z - entity.PrevPosition.Z) * tickFrac + entity.WorldOffset.Z + item.BoundCenterZ;
            if (!m_frameFrustum.SphereInFrustum(new Vec3D(cx, cy, cz), item.BoundRadius))
                continue;

            Vec3F row0, row1, row2, offset;
            if (item.IsDynamicOrientation)
            {
                ComputeModelMatrix(entity, item.Frame, gametick, tickFrac, paused,
                    out row0, out row1, out row2, out offset);
            }
            else
            {
                row0 = item.CachedRow0;
                row1 = item.CachedRow1;
                row2 = item.CachedRow2;
                offset = item.CachedOffset;
            }

            float ox = offset.X + (float)entity.WorldOffset.X;
            float oy = offset.Y + (float)entity.WorldOffset.Y;
            float oz = offset.Z + (float)entity.WorldOffset.Z;

            // Keep flat ceiling decals (e.g. PB_BloodSpotCeiling whose post-spawn bOnCeiling leaves a positive
            // Z offset plus BloodSpot.obj's +0.1 Z) cleanly below the ceiling plane so they aren't occluded.
            float ceilShift = ComputeCeilingDecalZShift(entity, item.Frame, row2, oz);
            float posZ = (float)entity.Position.Z + oz + ceilShift;
            Vec3F pos = new((float)entity.Position.X + ox, (float)entity.Position.Y + oy, posZ);
            Vec3F prevPos = (item.Frame.Flags & ModelDefFlags.NoInterpolation) != 0
                ? pos
                : new((float)entity.PrevPosition.X + ox, (float)entity.PrevPosition.Y + oy, (float)entity.PrevPosition.Z + oz + ceilShift);

            var inst = new VoxelInstanceVertex
            {
                Pos = pos,
                PrevPos = prevPos,
                Row0 = row0,
                Row1 = row1,
                Row2 = row2,
                SurfaceOptions = item.SurfaceOptions,
                RenderOptions = item.RenderOptions,
            };

            int cacheColorMap = (item.HasTranslationTable && item.ShadeMode == ModelSkinShadeMode.None) ? item.ColorMapIndex : 0;
            bool isDefaultMaterial = cacheColorMap == 0 && item.ShadeMode == ModelSkinShadeMode.None;
            var parts = item.Frame.Parts;
            for (int p = 0; p < parts.Length; p++)
            {
                var part = parts[p];
                if (isDefaultMaterial)
                {
                    var glMesh = GetOrCreateDefaultMesh(part);
                    RenderDataStyle style = item.Style;
                    if (style == RenderDataStyle.Normal && glMesh.HasSemiTransparency && m_spriteAlpha)
                        style = RenderDataStyle.Translucent;
                    AddDefaultInstance(part.PartId, glMesh, style, inst);
                }
                else
                {
                    var meshKey = new MeshCacheKey(part.PartId, cacheColorMap, item.ShadeMode, item.ShadeColor);
                    var glMesh = GetOrCreateMesh(part, meshKey);

                    RenderDataStyle style = item.Style;
                    // Route soft-edged PNG skins (like floor blood pools) through OIT translucent so feathered edges look crisp
                    if (style == RenderDataStyle.Normal && glMesh.HasSemiTransparency && m_spriteAlpha)
                        style = RenderDataStyle.Translucent;

                    AddInstance(meshKey, glMesh, style, inst);
                }
            }
        }
    }

    private GLModelMesh GetOrCreateDefaultMesh(ResolvedModelPart part)
    {
        int partId = part.PartId;
        if ((uint)partId < (uint)m_defaultMeshByPartId.Length)
        {
            var cached = m_defaultMeshByPartId[partId];
            if (cached != null)
                return cached;
        }
        else
        {
            int newSize = Math.Max(partId + 1, m_defaultMeshByPartId.Length == 0 ? 32 : m_defaultMeshByPartId.Length * 2);
            Array.Resize(ref m_defaultMeshByPartId, newSize);
        }

        var meshKey = new MeshCacheKey(partId, 0, ModelSkinShadeMode.None, 0u);
        var mesh = GetOrCreateMesh(part, meshKey);
        m_defaultMeshByPartId[partId] = mesh;
        return mesh;
    }

    private void AddDefaultInstance(int partId, GLModelMesh mesh, RenderDataStyle style, in VoxelInstanceVertex inst)
    {
        int slot = StyleToSlot(style);
        if ((uint)slot >= StyleCount)
            return;

        var arr = m_defaultBatchesByStyle[slot];
        if ((uint)partId >= (uint)arr.Length)
        {
            int newSize = Math.Max(partId + 1, arr.Length == 0 ? 32 : arr.Length * 2);
            Array.Resize(ref arr, newSize);
            m_defaultBatchesByStyle[slot] = arr;
        }

        var batch = arr[partId];
        if (batch == null)
        {
            var meshKey = new MeshCacheKey(partId, 0, ModelSkinShadeMode.None, 0u);
            var dict = m_batchesByStyle[slot];
            if (!dict.TryGetValue(meshKey, out batch))
            {
                batch = new ModelBatch(mesh);
                dict[meshKey] = batch;
            }
            arr[partId] = batch;
        }

        if (batch.Instances.Length == 0)
            m_activeBatchesByStyle[slot].Add(batch);

        batch.Instances.Add(inst);
        m_hasStyle[slot] = true;

        switch (style)
        {
            case RenderDataStyle.Normal: m_hasOpaque = true; break;
            case RenderDataStyle.Fuzzy: m_hasFuzz = true; break;
            case RenderDataStyle.Translucent: m_hasOitAlpha = true; break;
            case RenderDataStyle.Add:
            case RenderDataStyle.ColorAdd:
            case RenderDataStyle.Subtract:
                m_hasDirectBlend = true;
                break;
        }
    }

    private GLModelMesh GetOrCreateMesh(ResolvedModelPart part, MeshCacheKey key)
    {
        if (m_meshCache.TryGetValue(key, out var mesh))
            return mesh;

        byte[]? translationTable = null;
        if (key.ColorMapIndex > 0)
            m_archiveCollection.Definitions.DecorateTranslationTables.TryGetValue(key.ColorMapIndex, out translationTable);

        mesh = GLModelMesh.Create(part, m_archiveCollection, translationTable, key.ShadeMode, key.ShadeColor);
        m_meshCache[key] = mesh;
        return mesh;
    }

    private void AddInstance(MeshCacheKey key, GLModelMesh mesh, RenderDataStyle style, in VoxelInstanceVertex inst)
    {
        int slot = StyleToSlot(style);
        if ((uint)slot >= StyleCount)
            return;

        var dict = m_batchesByStyle[slot];
        if (!dict.TryGetValue(key, out var batch))
        {
            batch = new ModelBatch(mesh);
            dict[key] = batch;
        }

        if (batch.Instances.Length == 0)
            m_activeBatchesByStyle[slot].Add(batch);

        batch.Instances.Add(inst);
        m_hasStyle[slot] = true;

        switch (style)
        {
            case RenderDataStyle.Normal: m_hasOpaque = true; break;
            case RenderDataStyle.Fuzzy: m_hasFuzz = true; break;
            case RenderDataStyle.Translucent: m_hasOitAlpha = true; break;
            case RenderDataStyle.Add:
            case RenderDataStyle.ColorAdd:
            case RenderDataStyle.Subtract:
                m_hasDirectBlend = true;
                break;
        }
    }

    public static bool IsFlatCeilingDecalOnSky(Entity entity, ResolvedModelFrame frame)
    {
        bool isCeilingAnchored = entity.Flags.SpawnCeiling() || entity.CeilingHugger ||
            (entity.Flags.NoGravity() && !entity.Flags.Solid() && !entity.Flags.Shootable() &&
             !entity.Flags.Special() && !entity.IsPlayer && entity.Position.Z > entity.Sector.Floor.Z + 8.0);
        if (!isCeilingAnchored)
            return false;

        bool ignoreScale = (frame.Flags & ModelDefFlags.IgnoreScale) != 0;
        double actorScaleY = (!ignoreScale && entity.Scale.Y != 0) ? Math.Abs(entity.Scale.Y) : 1.0;
        float bz = (frame.BoundsMax.Z - frame.BoundsMin.Z) * (float)(Math.Abs(frame.Scale.Z) * actorScaleY);
        if (bz > 4.0f)
            return false;

        double ceilZ = entity.Sector.Ceiling.Z;
        if (entity.Position.Z < ceilZ - 4.0)
            return false;

        return entity.World.ArchiveCollection.TextureManager.IsSkyTexture(entity.Sector.Ceiling.TextureHandle);
    }

    public static float ComputeCeilingDecalZShift(
        Entity entity,
        ResolvedModelFrame frame,
        in Vec3F row2,
        float oz)
    {
        if (!entity.Flags.SpawnCeiling() && !entity.CeilingHugger)
            return 0f;

        bool ignoreScale = (frame.Flags & ModelDefFlags.IgnoreScale) != 0;
        double actorScaleY = (!ignoreScale && entity.Scale.Y != 0) ? Math.Abs(entity.Scale.Y) : 1.0;
        float bz = (frame.BoundsMax.Z - frame.BoundsMin.Z) * (float)(Math.Abs(frame.Scale.Z) * actorScaleY);
        if (bz > 4.0f)
            return 0f;

        double ceilZ = entity.LowestCeilingZ;
        if (entity.Position.Z < ceilZ - 1.0 || ceilZ - entity.HighestFloorZ <= 8.0)
            return 0f;

        float cxL = 0.5f * (frame.BoundsMin.X + frame.BoundsMax.X);
        float cyL = 0.5f * (frame.BoundsMin.Y + frame.BoundsMax.Y);
        float czL = 0.5f * (frame.BoundsMin.Z + frame.BoundsMax.Z);
        float exL = 0.5f * (frame.BoundsMax.X - frame.BoundsMin.X);
        float eyL = 0.5f * (frame.BoundsMax.Y - frame.BoundsMin.Y);
        float ezL = 0.5f * (frame.BoundsMax.Z - frame.BoundsMin.Z);
        float zCenter = row2.X * cxL + row2.Y * cyL + row2.Z * czL;
        float zExtent = MathF.Abs(row2.X) * exL + MathF.Abs(row2.Y) * eyL + MathF.Abs(row2.Z) * ezL;

        float maxZ = (float)entity.Position.Z + oz + zCenter + zExtent;
        float decalBias = 0.15f + (entity.Id & 0x3F) * 0.004f;
        float limitZ = (float)ceilZ - decalBias;
        return maxZ > limitZ ? limitZ - maxZ : 0f;
    }

    private static void ComputeModelMatrix(
        Entity entity,
        ResolvedModelFrame frame,
        int gametick,
        double tickFrac,
        bool paused,
        out Vec3F row0,
        out Vec3F row1,
        out Vec3F row2,
        out Vec3F offset)
    {
        bool ignoreScale = (frame.Flags & ModelDefFlags.IgnoreScale) != 0;
        double entityScaleX = (!ignoreScale && entity.Scale.X != 0) ? entity.Scale.X : 1.0;
        double entityScaleY = (!ignoreScale && entity.Scale.Y != 0) ? entity.Scale.Y : 1.0;

        double sx = frame.Scale.X * entityScaleX;
        double sy = frame.Scale.Y * entityScaleX;
        double sz = frame.Scale.Z * entityScaleY;

        double yaw = entity.AngleRadians + frame.AngleOffsetDegrees * DegToRad;
        if ((frame.Flags & ModelDefFlags.Rotating) != 0)
        {
            double t = paused ? gametick : gametick + tickFrac;
            yaw += t * (Math.PI * 2.0 / 35.0) * 0.25 * frame.RotationSpeed;
        }

        double pitch = frame.PitchOffsetDegrees * DegToRad;
        if ((frame.Flags & ModelDefFlags.PitchFromMomentum) != 0)
        {
            double vx = entity.Velocity.X;
            double vy = entity.Velocity.Y;
            double vz = entity.Velocity.Z;
            double horiz = Math.Sqrt(vx * vx + vy * vy);
            if (horiz > 1e-4 || Math.Abs(vz) > 1e-4)
                pitch -= Math.Atan2(vz, horiz);
        }
        else if ((frame.Flags & (ModelDefFlags.UseActorPitch | ModelDefFlags.InheritActorPitch)) != 0)
        {
            pitch += entity.PitchRadians;
        }

        double roll = frame.RollOffsetDegrees * DegToRad;
        if ((frame.Flags & (ModelDefFlags.UseActorRoll | ModelDefFlags.InheritActorRoll)) != 0)
            roll += entity.RollRadians;

        (double syaw, double cy) = Math.SinCos(yaw);
        if (pitch == 0.0 && roll == 0.0)
        {
            row0 = new Vec3F((float)(cy * sx), (float)(-syaw * sy), 0f);
            row1 = new Vec3F((float)(syaw * sx), (float)(cy * sy), 0f);
            row2 = new Vec3F(0f, 0f, (float)sz);
        }
        else
        {
            (double sp, double cp) = Math.SinCos(pitch);
            (double sr, double cr) = Math.SinCos(roll);

            // R = Rz(yaw) * Ry(pitch) * Rx(roll) * Scale(sx, sy, sz)
            double r00 = cy * cp;
            double r01 = cy * sp * sr - syaw * cr;
            double r02 = cy * sp * cr + syaw * sr;

            double r10 = syaw * cp;
            double r11 = syaw * sp * sr + cy * cr;
            double r12 = syaw * sp * cr - cy * sr;

            double r20 = -sp;
            double r21 = cp * sr;
            double r22 = cp * cr;

            row0 = new Vec3F((float)(r00 * sx), (float)(r01 * sy), (float)(r02 * sz));
            row1 = new Vec3F((float)(r10 * sx), (float)(r11 * sy), (float)(r12 * sz));
            row2 = new Vec3F((float)(r20 * sx), (float)(r21 * sy), (float)(r22 * sz));
        }

        // Rotate horizontal offset by yaw, keep ZOffset vertical
        double ox = frame.Offset.X * cy - frame.Offset.Y * syaw;
        double oy = frame.Offset.X * syaw + frame.Offset.Y * cy;
        offset = new Vec3F((float)ox, (float)oy, (float)frame.Offset.Z);
    }

    public void RenderOpaquePass(RenderInfo renderInfo)
    {
        if (!m_hasOpaque)
            return;

        var program = m_programs.VoxelProgram.Program;
        program.Bind();
        VoxelRenderer.SetUniforms(program, renderInfo);
        GL.ActiveTexture(BindTextures.BoundTexture);
        RenderStyleBatches(RenderDataStyle.Normal);
        program.Unbind();
    }

    public void RenderOitTransparentPass(RenderInfo renderInfo)
    {
        if (!m_hasOitAlpha && !m_hasFuzz)
            return;

        var program = m_programs.VoxelTransparentProgram.Program;
        program.Bind();
        VoxelRenderer.SetUniforms(program, renderInfo);
        GL.ActiveTexture(BindTextures.BoundTexture);
        program.RenderFuzz(false);
        RenderStyleBatches(RenderDataStyle.Translucent);
        program.Unbind();
    }

    public void RenderOitTransparentFuzzPass(RenderInfo renderInfo)
    {
        if (!m_hasFuzz)
            return;

        var program = m_programs.VoxelTransparentProgram.Program;
        program.Bind();
        VoxelRenderer.SetUniforms(program, renderInfo);
        GL.ActiveTexture(BindTextures.BoundTexture);
        program.RenderFuzz(true);
        RenderStyleBatches(RenderDataStyle.Fuzzy);
        program.Unbind();
    }

    public void RenderOitFuzzRefractionPass(RenderInfo renderInfo, bool renderColor)
    {
        if (!m_hasFuzz)
            return;

        var program = m_programs.VoxelFuzzRefractionProgram.Program;
        program.Bind();
        VoxelRenderer.SetUniforms(program, renderInfo);
        program.RenderFuzzRefractionColor(renderColor);
        GL.ActiveTexture(BindTextures.BoundTexture);
        RenderStyleBatches(RenderDataStyle.Fuzzy);
        program.Unbind();
    }

    public void StartRenderOitCompositePass(RenderInfo renderInfo)
    {
        var program = m_programs.VoxelCompositeProgram.Program;
        program.Bind();
        VoxelRenderer.SetUniforms(program, renderInfo);
        GL.ActiveTexture(BindTextures.BoundTexture);
    }

    public void RenderDirectBlendPass(RenderInfo renderInfo)
    {
        if (!m_hasDirectBlend)
            return;

        var program = m_programs.VoxelDirectBlendProgram.Program;
        program.Bind();
        VoxelRenderer.SetUniforms(program, renderInfo);
        GL.ActiveTexture(BindTextures.BoundTexture);

        if (m_hasStyle[StyleToSlot(RenderDataStyle.Add)])
        {
            GL.BlendEquation(BlendEquationMode.FuncAdd);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
            RenderStyleBatches(RenderDataStyle.Add);
        }

        if (m_hasStyle[StyleToSlot(RenderDataStyle.ColorAdd)])
        {
            GL.BlendEquation(BlendEquationMode.FuncAdd);
            GL.BlendFunc(BlendingFactor.SrcColor, BlendingFactor.One);
            RenderStyleBatches(RenderDataStyle.ColorAdd);
        }

        if (m_hasStyle[StyleToSlot(RenderDataStyle.Subtract)])
        {
            GL.BlendEquation(BlendEquationMode.FuncReverseSubtract);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
            RenderStyleBatches(RenderDataStyle.Subtract);
            GL.BlendEquation(BlendEquationMode.FuncAdd);
        }

        program.Unbind();
    }

    /// <summary>
    /// Renders translucent and additive 3D models (e.g. floor blood pools, bullet tracers) directly while the
    /// world geometry depth buffer is intact (used in vanilla sprite-clip mode before depth clear).
    /// </summary>
    public void RenderVanillaTransparentPass(RenderInfo renderInfo)
    {
        if (!m_hasOitAlpha && !m_hasDirectBlend)
            return;

        GL.DepthMask(false);
        GL.Enable(EnableCap.Blend);

        if (m_hasOitAlpha)
        {
            var program = m_programs.VoxelDirectBlendProgram.Program;
            program.Bind();
            VoxelRenderer.SetUniforms(program, renderInfo);
            GL.ActiveTexture(BindTextures.BoundTexture);
            GL.BlendEquation(BlendEquationMode.FuncAdd);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            RenderStyleBatches(RenderDataStyle.Translucent);
            program.Unbind();
        }

        if (m_hasDirectBlend)
            RenderDirectBlendPass(renderInfo);

        GL.BlendEquation(BlendEquationMode.FuncAdd);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(true);
    }

    public override void Render(RenderDataStyle style) => RenderStyleBatches(style);

    private void RenderStyleBatches(RenderDataStyle style)
    {
        int slot = StyleToSlot(style);
        if ((uint)slot >= StyleCount || !m_hasStyle[slot])
            return;

        var active = m_activeBatchesByStyle[slot];
        if (active.Count == 0)
            return;

        // Disable backface culling for MD3/MD2 meshes so flat planes (blood pools, ceiling blood,
        // bullet tracers, glass windows) render reliably from any angle without inside-out gaps.
        GL.Disable(EnableCap.CullFace);
        int gen = m_batchGeneration;

        for (int i = 0; i < active.Count; i++)
        {
            var batch = active[i];
            int count = batch.Instances.Length;
            if (count == 0)
                continue;

            batch.Mesh.BindSkinTexture();
            batch.Mesh.DrawInstances(batch.Instances.Data.AsSpan(0, count), batch.Instances, gen);
            m_renderProfiler.DrawCounts.Voxels++;
            m_renderProfiler.VertexCounts.Voxels += (long)batch.Mesh.IndexCount * count;
        }

        GL.Enable(EnableCap.CullFace);
    }

    private void ClearBatches()
    {
        m_hasOpaque = false;
        m_hasFuzz = false;
        m_hasOitAlpha = false;
        m_hasDirectBlend = false;
        for (int s = 0; s < StyleCount; s++)
        {
            m_hasStyle[s] = false;
            var active = m_activeBatchesByStyle[s];
            for (int i = 0; i < active.Count; i++)
                active[i].Clear();
            active.Clear();
        }
    }

    private static int StyleToSlot(RenderDataStyle style) => style switch
    {
        RenderDataStyle.Normal => 0,
        RenderDataStyle.Translucent => 1,
        RenderDataStyle.Add => 2,
        RenderDataStyle.ColorAdd => 3,
        RenderDataStyle.Fuzzy => 4,
        RenderDataStyle.Subtract => 5,
        _ => -1,
    };

    private static RenderDataStyle ToRenderDataStyle(RenderStyle style) => style switch
    {
        RenderStyle.Translucent or RenderStyle.Stencil or RenderStyle.Shaded => RenderDataStyle.Translucent,
        RenderStyle.Add or RenderStyle.AddStencil or RenderStyle.AddShaded => RenderDataStyle.Add,
        RenderStyle.ColorAdd => RenderDataStyle.ColorAdd,
        RenderStyle.Fuzzy => RenderDataStyle.Fuzzy,
        RenderStyle.Subtract => RenderDataStyle.Subtract,
        _ => RenderDataStyle.Normal,
    };

    public void Dispose()
    {
        if (m_disposed)
            return;
        m_disposed = true;

        foreach (var mesh in m_meshCache.Values)
            mesh.Dispose();
        m_meshCache.Clear();
        m_defaultMeshByPartId = [];
        for (int s = 0; s < StyleCount; s++)
            m_defaultBatchesByStyle[s] = [];
        m_staticFloorPileCounts.Clear();
        ClearBatches();
    }
}
