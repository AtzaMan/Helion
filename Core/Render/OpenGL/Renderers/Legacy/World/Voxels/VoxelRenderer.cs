using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GlmSharp;
using Helion.Geometry.Vectors;
using Helion.Render.Common.Shared;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Data;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Render.OpenGL.Renderers.Legacy.World.Geometry.Static;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Util;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Voxels;
using Helion.Util.Configs;
using Helion.Util.Container;
using Helion.Util.Profiling.Timers;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Geometry.Sectors;
using Helion.ZScript.Runtime;
using NLog;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;

/// <summary>
/// Instanced OpenGL renderer for KVX 3D voxel models in world space.
/// Integrates seamlessly with Helion's OIT transparent/fuzz passes, palette/truecolor modes,
/// sector lighting/colormaps/fog, and smooth high-refresh-rate spin & angle interpolation.
/// </summary>
public sealed class VoxelRenderer : StyleRendererBase, IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private const int StyleCount = 6; // Normal, Translucent, Add, ColorAdd, Fuzzy, Subtract

    private const double MinLod1Distance = 1400.0;
    private const double MaxLod1Distance = 2800.0;
    private const double MinFarSpriteFallbackDistance = 3600.0;
    private const double FarSpriteFallbackMaxExtent = 128.0;
    private const int MaxWorldPreloadMeshes = 800;
    private const int MaxStatePreloadWalkFrames = 8;
    private static readonly int InstanceVertexStride = Marshal.SizeOf<VoxelInstanceVertex>();

    private int m_viewportWidth = 1920;
    private double m_zoomFactor = 1.0;
    private double m_baseLod1Distance = 1728.0;
    private double m_baseFarSpriteFallbackDistance = 3802.0;
    private double m_crowdLodScale = 1.0;
    private double m_smoothRotationDistanceSquared = double.PositiveInfinity;
    private int m_currentGametick;
    private int m_prevVisibleVoxelCount;

    /// <summary>
    /// Computes base resolution-aware LOD1 and far 2D sprite fallback distances so 2x2x2 LOD1 voxels stay
    /// ~1 screen pixel before switching and far sprite fallback only activates once actors are tiny silhouettes.
    /// </summary>
    public static void ComputeLodDistances(int viewportWidth, out double lod1Distance, out double farSpriteFallbackDistance)
    {
        int width = viewportWidth > 0 ? viewportWidth : 1920;
        lod1Distance = Math.Clamp(width * 0.9, MinLod1Distance, MaxLod1Distance);
        farSpriteFallbackDistance = Math.Max(MinFarSpriteFallbackDistance, lod1Distance * 2.2);
    }

    /// <summary>
    /// Computes per-entity screen-space LOD1, LOD2 (4x4x4), and far 2D sprite fallback distances accounting for
    /// camera zoom/scope FOV, voxel scale / world bounding extent, model triangle density, and slaughter-map crowd pressure.
    /// </summary>
    public static void ComputeEffectiveLodDistances(
        int viewportWidth,
        double zoomFactor,
        double voxelWorldSize,
        int lod0Triangles,
        int visibleVoxelCount,
        out double lod1Distance,
        out double lod2Distance,
        out double farSpriteFallbackDistance,
        double maxWorldExtent = -1.0)
    {
        ComputeLodDistances(viewportWidth, out double baseLod1, out double baseFar);
        double zoom = Math.Clamp(zoomFactor, 1.0, 6.0);
        double crowdScale = (zoom > 1.25 || visibleVoxelCount <= 200)
            ? 1.0
            : Math.Clamp(1.0 - (visibleVoxelCount - 200) / 1800.0 * 0.62, 0.38, 1.0);
        ComputeEffectiveLodDistancesFromBase(
            baseLod1, baseFar, zoom, crowdScale, voxelWorldSize, lod0Triangles, maxWorldExtent,
            out lod1Distance, out lod2Distance, out _, out farSpriteFallbackDistance);
    }

    internal static void ComputeEffectiveLodDistancesFromBase(
        double baseLod1,
        double baseFar,
        double zoom,
        double crowdScale,
        double voxelWorldSize,
        int lod0Triangles,
        double maxWorldExtent,
        out double lod1Distance,
        out double lod2Distance,
        out double lod3Distance,
        out double farSpriteFallbackDistance)
    {
        double polyScale = lod0Triangles > 3000
            ? Math.Clamp(Math.Sqrt(3000.0 / lod0Triangles), 0.35, 1.0)
            : 1.0;
        double voxelSizeFactor = Math.Clamp(voxelWorldSize, 0.25, 1.50);
        double scaleFactor = maxWorldExtent > 0.0
            ? Math.Min(voxelSizeFactor, Math.Clamp(maxWorldExtent / 48.0, 0.22, 1.50))
            : Math.Clamp(voxelWorldSize, 0.35, 1.50);
        double modelFactor = Math.Clamp(polyScale * scaleFactor, 0.20, 1.25);

        lod1Distance = baseLod1 * zoom * crowdScale * modelFactor;
        lod2Distance = lod1Distance * 1.65;
        lod3Distance = lod2Distance * 1.55;
        double farExtentScale = maxWorldExtent > 0.0
            ? Math.Clamp(maxWorldExtent / 48.0, 0.28, 1.25)
            : 1.0;
        farSpriteFallbackDistance = baseFar * zoom * (0.60 + 0.40 * crowdScale) * farExtentScale;
    }

    public static bool CanUseFarSpriteFallback(
        double renderDistanceSquared,
        double farFallbackDistance,
        double maxExtent,
        int spin,
        bool useActorPitch,
        double pitchRadians,
        bool useActorRoll,
        double rollRadians,
        bool pitchFromMomentum)
    {
        return renderDistanceSquared > farFallbackDistance * farFallbackDistance &&
            maxExtent <= FarSpriteFallbackMaxExtent &&
            spin == 0 &&
            (!useActorPitch || Math.Abs(pitchRadians) < 0.15) &&
            (!useActorRoll || Math.Abs(rollRadians) < 0.05) &&
            !pitchFromMomentum;
    }

    private readonly struct VisibleVoxelEntity
    {
        public readonly Entity Entity;
        public readonly VoxelDefinition Def;
        public readonly RenderDataStyle Style;
        public readonly float SurfaceOptions;
        public readonly float RenderOptions;
        public readonly float BoundCenterZ;
        public readonly float BoundRadius;
        public readonly byte LodLevel;
        public readonly bool IsDynamicOrientation;
        public readonly bool AllowAngleInterpolation;
        public readonly VoxelTransformResult CachedTransform;

        public VisibleVoxelEntity(
            Entity entity,
            VoxelDefinition def,
            RenderDataStyle style,
            float surfaceOptions,
            float renderOptions,
            float boundCenterZ,
            float boundRadius,
            byte lodLevel,
            bool isDynamicOrientation,
            bool allowAngleInterpolation,
            in VoxelTransformResult cachedTransform)
        {
            Entity = entity;
            Def = def;
            Style = style;
            SurfaceOptions = surfaceOptions;
            RenderOptions = renderOptions;
            BoundCenterZ = boundCenterZ;
            BoundRadius = boundRadius;
            LodLevel = lodLevel;
            IsDynamicOrientation = isDynamicOrientation;
            AllowAngleInterpolation = allowAngleInterpolation;
            CachedTransform = cachedTransform;
        }
    }

    private sealed class MeshStyleBatch
    {
        public readonly DynamicArray<VoxelInstanceVertex> NormalWinding = new(32);
        public readonly DynamicArray<VoxelInstanceVertex> FlippedWinding = new(8);
        public int UploadGeneration;
        public int SharedNormalBaseInstance;
        public int SharedFlippedBaseInstance;
        public ulong StaticSignature;
        public ulong PrevStaticSignature;
        public int PrevNormalCount;
        public int PrevFlippedCount;
        public bool HasDynamic;
        public bool PrevHasDynamic;

        public bool HasAny => NormalWinding.Length > 0 || FlippedWinding.Length > 0;

        public void BeginRebuild(bool resetStaticCache)
        {
            if (resetStaticCache)
            {
                PrevNormalCount = -1;
                PrevFlippedCount = -1;
                PrevStaticSignature = 0;
                PrevHasDynamic = true;
            }
            else
            {
                PrevNormalCount = NormalWinding.Length;
                PrevFlippedCount = FlippedWinding.Length;
                PrevStaticSignature = StaticSignature;
                PrevHasDynamic = HasDynamic;
            }
            NormalWinding.Clear();
            FlippedWinding.Clear();
            StaticSignature = 14695981039346656037UL;
            HasDynamic = false;
        }

        public bool FinalizeUploadGeneration(bool forceBump, ref int nextGeneration)
        {
            if (forceBump ||
                HasDynamic ||
                PrevHasDynamic ||
                NormalWinding.Length != PrevNormalCount ||
                FlippedWinding.Length != PrevFlippedCount ||
                StaticSignature != PrevStaticSignature)
            {
                UploadGeneration = ++nextGeneration;
                return true;
            }
            return false;
        }
    }

    private readonly IConfig m_config;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly RenderProfiler m_renderProfiler;
    private readonly WorldRenderPrograms m_programs;

    private GLVoxelMesh?[] m_meshes = [];
    private GLVoxelMesh?[] m_lodMeshes = [];
    private GLVoxelMesh?[] m_lod2Meshes = [];
    private GLVoxelMesh?[] m_lod3Meshes = [];
    private readonly Dictionary<KvxVoxelData, GLVoxelMesh> m_meshesByData = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<KvxVoxelData, GLVoxelMesh> m_lodMeshesByData = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<KvxVoxelData, GLVoxelMesh> m_lod2MeshesByData = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<KvxVoxelData, GLVoxelMesh> m_lod3MeshesByData = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<KvxVoxelData, GLVoxelPaletteTexture> m_paletteTexturesByData = new(ReferenceEqualityComparer.Instance);
    private GLVoxelPaletteTexture? m_sharedPlaypalTexture;
    private MeshStyleBatch?[,] m_batches = new MeshStyleBatch?[0, StyleCount];
    private MeshStyleBatch?[,] m_lodBatches = new MeshStyleBatch?[0, StyleCount];
    private MeshStyleBatch?[,] m_lod2Batches = new MeshStyleBatch?[0, StyleCount];
    private MeshStyleBatch?[,] m_lod3Batches = new MeshStyleBatch?[0, StyleCount];
    private readonly List<int>[] m_activeMeshesByStyle = new List<int>[StyleCount];
    private readonly List<int>[] m_activeLodMeshesByStyle = new List<int>[StyleCount];
    private readonly List<int>[] m_activeLod2MeshesByStyle = new List<int>[StyleCount];
    private readonly List<int>[] m_activeLod3MeshesByStyle = new List<int>[StyleCount];
    private readonly List<VisibleVoxelEntity> m_visibleEntities = new(128);
    private readonly DynamicArray<VoxelInstanceVertex> m_sharedInstances = new(512);
    private int m_sharedInstanceVboId;
    private bool m_sharedInstanceBufferChecked;
    private bool m_useSharedInstanceBuffer;
    private bool m_sharedInstanceDirty = true;

    private FrustumPlanes m_frameFrustum;
    private mat4 m_lastMvp;
    private bool m_anyDynamicVoxel;
    private bool m_batchesBuiltForCurrentTick;
    private int m_batchGeneration;

    private bool m_renderVoxels;
    private bool m_spriteAlpha;
    private bool m_hasOpaque;
    private bool m_hasFuzz;
    private bool m_hasOitAlpha;
    private bool m_hasDirectBlend;
    private bool m_voxelsPreloaded;
    private readonly bool[] m_hasStyle = new bool[StyleCount];
    private bool m_loggedFirstDraw;
    private bool m_disposed;

    public bool IsEnabled => m_config.Render.Voxels && m_archiveCollection.Voxels.HasAnyVoxels;
    public bool HasOpaque => m_hasOpaque;
    public bool HasAnyVisible => m_visibleEntities.Count > 0;

    internal VoxelRenderer(IConfig config, ArchiveCollection archiveCollection, RenderProfiler renderProfiler, WorldRenderPrograms programs)
    {
        m_config = config;
        m_archiveCollection = archiveCollection;
        m_renderProfiler = renderProfiler;
        m_programs = programs;

        for (int i = 0; i < StyleCount; i++)
        {
            m_activeMeshesByStyle[i] = new List<int>(32);
            m_activeLodMeshesByStyle[i] = new List<int>(32);
            m_activeLod2MeshesByStyle[i] = new List<int>(32);
            m_activeLod3MeshesByStyle[i] = new List<int>(16);
        }

        m_renderVoxels = config.Render.Voxels;
        m_spriteAlpha = config.Render.SpriteTransparency;
    }

    public void Clear(
        int viewportWidth = 1920,
        double zoomFactor = 1.0,
        double smoothRotationDistanceSquared = double.PositiveInfinity,
        int gametick = 0)
    {
        m_prevVisibleVoxelCount = m_visibleEntities.Count;
        m_visibleEntities.Clear();
        ClearBatches(resetStaticCache: true);
        m_anyDynamicVoxel = false;
        m_batchesBuiltForCurrentTick = false;
        m_renderVoxels = m_config.Render.Voxels;
        if (m_renderVoxels && m_archiveCollection.Voxels.HasAnyVoxels && !m_archiveCollection.Voxels.HasPrebuiltMeshes)
            m_archiveCollection.Voxels.EnsureMeshesPrebuilt();
        m_spriteAlpha = m_config.Render.SpriteTransparency;
        m_viewportWidth = viewportWidth > 0 ? viewportWidth : 1920;
        m_zoomFactor = Math.Clamp(zoomFactor, 1.0, 6.0);
        m_smoothRotationDistanceSquared = smoothRotationDistanceSquared;
        m_currentGametick = gametick;
        ComputeLodDistances(m_viewportWidth, out m_baseLod1Distance, out m_baseFarSpriteFallbackDistance);
        m_crowdLodScale = (m_zoomFactor > 1.25 || m_prevVisibleVoxelCount <= 200)
            ? 1.0
            : Math.Clamp(1.0 - (m_prevVisibleVoxelCount - 200) / 1800.0 * 0.62, 0.38, 1.0);
    }

    public void ResetInterpolation() => Clear();

    public bool HasDataToRenderByStyle(RenderDataStyle style) =>
        (uint)StyleToSlot(style) < StyleCount && m_hasStyle[StyleToSlot(style)];

    public override bool HasStyleToRender(RenderDataStyle style) => HasDataToRenderByStyle(style);

    public new bool HasAlphaToRender() => m_hasOitAlpha || m_hasDirectBlend;
    public bool HasOitAlphaToRender() => m_hasOitAlpha;
    public bool HasDirectBlendToRender() => m_hasDirectBlend;

    private bool HasValidFallbackSprite(int spriteIndex, int frameIndex)
    {
        if ((uint)frameIndex >= Helion.Resources.SpriteDefinition.MaxFrames)
            return false;

        var spriteDef = m_archiveCollection.TextureManager.GetSpriteDefinition(spriteIndex);
        return spriteDef != null && spriteDef.Rotations[frameIndex, 0] != null;
    }

    private GLVoxelPaletteTexture GetOrCreatePaletteTexture(VoxelDefinition def)
    {
        if (!def.Data.HasCustomPalette)
        {
            if (m_sharedPlaypalTexture == null)
            {
                var palImg = VoxelMeshBuilder.BuildPaletteImage(def.Data, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup);
                m_sharedPlaypalTexture = new GLVoxelPaletteTexture("Shared PLAYPAL", palImg);
            }
            return m_sharedPlaypalTexture;
        }

        if (!m_paletteTexturesByData.TryGetValue(def.Data, out var palTex))
        {
            var palImg = VoxelMeshBuilder.BuildPaletteImage(def.Data, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup);
            palTex = new GLVoxelPaletteTexture(def.Data.Name, palImg);
            m_paletteTexturesByData[def.Data] = palTex;
        }
        return palTex;
    }

    private int GetSharedInstanceBufferId()
    {
        if (!m_sharedInstanceBufferChecked)
        {
            m_sharedInstanceBufferChecked = true;
            m_useSharedInstanceBuffer = GlVersion.IsVersionSupported(4, 2);
            if (m_useSharedInstanceBuffer)
            {
                m_sharedInstanceVboId = GL.GenBuffer();
                if (GLInfo.DebugLabel)
                {
                    GL.BindBuffer(BufferTarget.ArrayBuffer, m_sharedInstanceVboId);
                    GLHelper.ObjectLabel(ObjectLabelIdentifier.Buffer, m_sharedInstanceVboId, "Voxel Shared InstVBO");
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                }
            }
        }
        return m_sharedInstanceVboId;
    }

    private void PreloadVoxelDefinitionMeshes(VoxelDefinition def)
    {
        GetOrCreateMesh(def);
        if (def.Data.CachedLodMesh != null)
            GetOrCreateLodMesh(def);
        if (def.Data.CachedLod2Mesh != null)
            GetOrCreateLod2Mesh(def);
        if (def.Data.CachedLod3Mesh != null)
            GetOrCreateLod3Mesh(def);
    }

    public void PreloadWorldMeshes(IWorld world)
    {
        if (!m_config.Render.Voxels || !m_archiveCollection.Voxels.HasAnyVoxels)
            return;

        m_archiveCollection.Voxels.EnsureMeshesPrebuilt();
        var voxels = m_archiveCollection.Voxels.Voxels;
        EnsureCapacity(voxels.Count);

        // Small/medium voxel packs (<= 512 definitions): preload all active meshes once up front.
        // Massive packs (e.g. 1,900+ KVX files): preload meshes referenced by entities currently in the world
        // plus their primary animation states (capped at MaxWorldPreloadMeshes unique KVX models) to eliminate
        // mid-battle GL mesh creation stalls while keeping VRAM bounded.
        if (voxels.Count <= 512)
        {
            PreloadAllMeshes();
            return;
        }

        var preloadedSprites = new HashSet<int>();
        var preloadedDefs = new HashSet<int>();
        var frames = m_archiveCollection.EntityFrameTable.Frames;

        void TryPreloadSpriteFrame(int spriteIndex, int frameIndex)
        {
            if (m_meshesByData.Count >= MaxWorldPreloadMeshes)
                return;
            int key = (spriteIndex << 5) | (frameIndex & 31);
            if (!preloadedSprites.Add(key))
                return;
            var def = m_archiveCollection.Voxels.GetVoxel(spriteIndex, frameIndex);
            if (def != null)
                PreloadVoxelDefinitionMeshes(def);
        }

        void TryPreloadStateChain(int? startState)
        {
            if (!startState.HasValue || m_meshesByData.Count >= MaxWorldPreloadMeshes)
                return;
            int idx = startState.Value;
            for (int step = 0; step < MaxStatePreloadWalkFrames && (uint)idx < (uint)frames.Count; step++)
            {
                var f = frames[idx];
                TryPreloadSpriteFrame(f.SpriteIndex, f.Frame);
                if (m_meshesByData.Count >= MaxWorldPreloadMeshes)
                    return;
                int next = f.NextFrameIndex;
                if (next < 0 || next == idx)
                    break;
                idx = next;
            }
        }

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed)
                continue;
            int spriteIndex = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : e.FrameState.Frame.SpriteIndex;
            int frameIndex = e.ScriptFrame >= 0 ? e.ScriptFrame : e.FrameState.Frame.Frame;
            TryPreloadSpriteFrame(spriteIndex, frameIndex);

            if (m_meshesByData.Count >= MaxWorldPreloadMeshes)
                break;

            var entityDef = e.Definition;
            if (preloadedDefs.Add(entityDef.Id))
            {
                TryPreloadStateChain(entityDef.SpawnState);
                TryPreloadStateChain(entityDef.SeeState);
                TryPreloadStateChain(entityDef.MeleeState);
                TryPreloadStateChain(entityDef.MissileState);
                TryPreloadStateChain(entityDef.PainState);
                TryPreloadStateChain(entityDef.DeathState);
                TryPreloadStateChain(entityDef.XDeathState);
            }
        }
    }

    public void PreloadAllMeshes()
    {
        if (m_voxelsPreloaded || !m_config.Render.Voxels || !m_archiveCollection.Voxels.HasAnyVoxels)
            return;

        m_voxelsPreloaded = true;
        m_archiveCollection.Voxels.EnsureMeshesPrebuilt();
        var voxels = m_archiveCollection.Voxels.Voxels;
        EnsureCapacity(voxels.Count);
        for (int i = 0; i < voxels.Count; i++)
        {
            var def = voxels[i];
            if (m_archiveCollection.Voxels.IsActiveVoxel(def))
                PreloadVoxelDefinitionMeshes(def);
        }
    }

    public GLVoxelMesh? GetOrCreateMesh(VoxelDefinition def)
    {
        EnsureCapacity(m_archiveCollection.Voxels.Voxels.Count);
        int id = def.VoxelId;
        if ((uint)id >= (uint)m_meshes.Length)
            EnsureCapacity(id + 1);

        var mesh = m_meshes[id];
        if (mesh != null)
            return mesh;

        if (!m_meshesByData.TryGetValue(def.Data, out mesh))
        {
            var palTex = GetOrCreatePaletteTexture(def);
            mesh = GLVoxelMesh.Create(def, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup, palTex, GetSharedInstanceBufferId());
            m_meshesByData[def.Data] = mesh;
        }

        m_meshes[id] = mesh;
        return mesh;
    }

    private GLVoxelMesh? GetOrCreateLodMesh(VoxelDefinition def)
    {
        var lodData = def.Data.CachedLodMesh;
        if (lodData == null)
            return null;

        EnsureCapacity(m_archiveCollection.Voxels.Voxels.Count);
        int id = def.VoxelId;
        if ((uint)id >= (uint)m_lodMeshes.Length)
            EnsureCapacity(id + 1);

        var mesh = m_lodMeshes[id];
        if (mesh != null)
            return mesh;

        if (!m_lodMeshesByData.TryGetValue(def.Data, out mesh))
        {
            var palTex = GetOrCreatePaletteTexture(def);
            mesh = GLVoxelMesh.Create(def, lodData, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup, palTex, GetSharedInstanceBufferId());
            m_lodMeshesByData[def.Data] = mesh;
        }

        m_lodMeshes[id] = mesh;
        return mesh;
    }

    private GLVoxelMesh? GetOrCreateLod2Mesh(VoxelDefinition def)
    {
        var lod2Data = def.Data.CachedLod2Mesh;
        if (lod2Data == null)
            return null;

        EnsureCapacity(m_archiveCollection.Voxels.Voxels.Count);
        int id = def.VoxelId;
        if ((uint)id >= (uint)m_lod2Meshes.Length)
            EnsureCapacity(id + 1);

        var mesh = m_lod2Meshes[id];
        if (mesh != null)
            return mesh;

        if (!m_lod2MeshesByData.TryGetValue(def.Data, out mesh))
        {
            var palTex = GetOrCreatePaletteTexture(def);
            mesh = GLVoxelMesh.Create(def, lod2Data, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup, palTex, GetSharedInstanceBufferId());
            m_lod2MeshesByData[def.Data] = mesh;
        }

        m_lod2Meshes[id] = mesh;
        return mesh;
    }

    private GLVoxelMesh? GetOrCreateLod3Mesh(VoxelDefinition def)
    {
        var lod3Data = def.Data.CachedLod3Mesh;
        if (lod3Data == null)
            return null;

        EnsureCapacity(m_archiveCollection.Voxels.Voxels.Count);
        int id = def.VoxelId;
        if ((uint)id >= (uint)m_lod3Meshes.Length)
            EnsureCapacity(id + 1);

        var mesh = m_lod3Meshes[id];
        if (mesh != null)
            return mesh;

        if (!m_lod3MeshesByData.TryGetValue(def.Data, out mesh))
        {
            var palTex = GetOrCreatePaletteTexture(def);
            mesh = GLVoxelMesh.Create(def, lod3Data, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup, palTex, GetSharedInstanceBufferId());
            m_lod3MeshesByData[def.Data] = mesh;
        }

        m_lod3Meshes[id] = mesh;
        return mesh;
    }

    /// <summary>
    /// Checks if the entity's current sprite frame maps to a KVX voxel model and queues it for 3D rendering.
    /// Returns true if handled as a voxel (caller should skip 2D sprite rendering).
    /// </summary>
    public bool TryRenderEntity(Entity entity, TransferHeightView transferHeightView)
    {
        if (!m_renderVoxels || !m_archiveCollection.Voxels.HasAnyVoxels)
            return false;

        var frame = entity.FrameState.Frame;
        int spriteIndex = entity.ScriptSpriteIndex >= 0 ? entity.ScriptSpriteIndex : frame.SpriteIndex;
        int frameIndex = entity.ScriptFrame >= 0 ? entity.ScriptFrame : frame.Frame;
        var voxelDef = m_archiveCollection.Voxels.GetVoxel(spriteIndex, frameIndex);
        if (voxelDef == null)
            return false;

        double actorScaleX = entity.Scale.X > 0 ? entity.Scale.X : 1.0;
        double actorScaleY = entity.Scale.Y > 0 ? entity.Scale.Y : 1.0;
        double maxScale = Math.Max(actorScaleX, actorScaleY) * voxelDef.Scale;

        float bx, by, bz, boundCenterZ;
        var cachedMesh = voxelDef.Data.CachedMesh;
        if (cachedMesh != null && cachedMesh.Indices.Length > 0)
        {
            bx = cachedMesh.BoundsMax.X - cachedMesh.BoundsMin.X;
            by = cachedMesh.BoundsMax.Y - cachedMesh.BoundsMin.Y;
            bz = cachedMesh.BoundsMax.Z - cachedMesh.BoundsMin.Z;
            boundCenterZ = (cachedMesh.BoundsMin.Z + cachedMesh.BoundsMax.Z) * 0.5f * (float)(actorScaleY * voxelDef.Scale) + (float)voxelDef.ZOffset;
        }
        else
        {
            var mip = voxelDef.Data.PrimaryMip;
            bx = mip.SizeX;
            by = mip.SizeY;
            bz = mip.SizeZ;
            boundCenterZ = (float)(mip.SizeZ * 0.5 * actorScaleY * voxelDef.Scale + voxelDef.ZOffset);
        }

        int spin = entity.Flags.Dropped() ? voxelDef.DroppedSpin : voxelDef.PlacedSpin;
        double maxExtent = Math.Max(bx, Math.Max(by, bz)) * maxScale;
        int lod0Tris = cachedMesh != null ? cachedMesh.Indices.Length / 3 : 0;
        ComputeEffectiveLodDistancesFromBase(
            m_baseLod1Distance, m_baseFarSpriteFallbackDistance, m_zoomFactor, m_crowdLodScale,
            maxScale, lod0Tris, maxExtent,
            out double lod1Dist, out double lod2Dist, out double lod3Dist, out double farFallbackDist);

        if (CanUseFarSpriteFallback(
                entity.RenderDistanceSquared, farFallbackDist, maxExtent, spin,
                voxelDef.UseActorPitch, entity.PitchRadians,
                voxelDef.UseActorRoll, entity.RollRadians,
                voxelDef.PitchFromMomentum) &&
            HasValidFallbackSprite(spriteIndex, frameIndex))
        {
            return false;
        }

        float boundRadius = (0.5f * MathF.Sqrt(bx * bx + by * by + bz * bz)
            + MathF.Abs((float)voxelDef.XOffset)
            + MathF.Abs((float)voxelDef.YOffset)
            + MathF.Abs((float)voxelDef.ZOffset)) * (float)maxScale + 8.0f;

        byte lodLevel = 0;
        if (entity.RenderDistanceSquared > lod3Dist * lod3Dist && voxelDef.Data.CachedLod3Mesh != null)
            lodLevel = 3;
        else if (entity.RenderDistanceSquared > lod2Dist * lod2Dist && voxelDef.Data.CachedLod2Mesh != null)
            lodLevel = 2;
        else if (entity.RenderDistanceSquared > lod1Dist * lod1Dist && voxelDef.Data.CachedLodMesh != null)
            lodLevel = 1;

        bool allowAngleInterp = (entity.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0 &&
            entity.RenderDistanceSquared <= m_smoothRotationDistanceSquared;
        bool hasAngleDelta = allowAngleInterp &&
            (entity.AngleRadians != entity.PrevAngleRadians ||
             entity.PitchRadians != entity.PrevPitchRadians ||
             entity.RollRadians != entity.PrevRollRadians);
        bool isDynamicOrientation = spin != 0 || voxelDef.PitchFromMomentum || hasAngleDelta;

        VoxelTransformResult cachedTransform = isDynamicOrientation
            ? default
            : VoxelTransform.Compute(entity, voxelDef, m_currentGametick, 1.0, worldPaused: true, allowAngleInterpolation: false);

        if (isDynamicOrientation || entity.Position != entity.PrevPosition)
            m_anyDynamicVoxel = true;

        var shadow = entity.Flags.Shadow() || entity.RenderStyle == RenderStyle.Fuzzy;
        var colorMapIndex = entity.Properties.ColormapIndex ?? entity.GetTranslationColorMap();
        if (WorldStatic.HasCustomBlood() && entity.Definition.Type == EntityType.Blood)
        {
            var owner = entity.Owner();
            if (owner != null)
            {
                if (owner.Properties.BloodPaletteColor.HasValue)
                    colorMapIndex = m_archiveCollection.Definitions.GetBloodColormap(owner.Properties.BloodPaletteColor.Value).Index;
                else if (WorldStatic.AutoColoredBlood && owner.Properties.AutoBloodPaletteColor.HasValue)
                    colorMapIndex = m_archiveCollection.Definitions.GetBloodColormap(owner.Properties.AutoBloodPaletteColor.Value).Index;
                else if (WorldStatic.FuzzBlood && owner.Flags.Shadow())
                    shadow = true;
            }
        }

        var sector = entity.LightSector3D ?? entity.Sector.GetRenderSector(transferHeightView);
        bool isFullBright = entity.Flags.Bright() || frame.Properties.Bright;

        int fuzz;
        RenderStyle renderStyle;
        if (shadow)
        {
            renderStyle = RenderStyle.Fuzzy;
            fuzz = 1;
        }
        else
        {
            renderStyle = m_spriteAlpha ? entity.RenderStyle : RenderStyle.Normal;
            fuzz = 0;
        }

        float entityAlpha = entity.Alpha;
        if (m_spriteAlpha)
        {
            if (entity.RenderStyle == RenderStyle.ColorAddFullBright)
                renderStyle = isFullBright ? RenderStyle.ColorAdd : RenderStyle.Translucent;
            else if (entity.RenderStyle == RenderStyle.ColorAddExplosion)
                renderStyle = entity.Flags.Missile() ? RenderStyle.Normal : RenderStyle.ColorAdd;

            if (renderStyle == RenderStyle.Translucent && entityAlpha >= 1f)
                renderStyle = RenderStyle.Normal;
        }

        if (renderStyle == RenderStyle.ColorAdd)
            entityAlpha = 1.0f;

        float alpha = m_spriteAlpha && renderStyle != RenderStyle.Normal ? entityAlpha : 1.0f;
        int lightLevel = isFullBright
            ? 255
            : (sector.TransferFloorLightSector.LightLevel + sector.TransferCeilingLightSector.LightLevel) / 2;

        float surfaceOptions = VertexOptions.EntityPackSurface(alpha, fuzz, 0, colorMapIndex, lightLevel);
        int lightBufferIdx = Renderer.GetLightBufferIndex(
            sector,
            WorldStatic.Sector3D && sector.Sectors3D.Length > 0 ? LightBufferType.Wall : LightBufferType.Floor);
        float renderOptions = VertexOptions.EntityPackRender(lightBufferIdx, 0);

        RenderDataStyle dataStyle = ToRenderDataStyle(renderStyle);
        m_visibleEntities.Add(new VisibleVoxelEntity(entity, voxelDef, dataStyle, surfaceOptions, renderOptions, boundCenterZ, boundRadius, lodLevel, isDynamicOrientation, allowAngleInterp, cachedTransform));
        return true;
    }

    /// <summary>
    /// Updates per-instance orientation matrices using the live frame tickFraction so spinning pickups
    /// and RF_INTERPOLATEANGLES actors render smoothly at unlimited monitor refresh rates.
    /// Applies live 3D frustum culling and caches static instance batches across non-tick frames.
    /// </summary>
    public void PrepareFrame(IWorld world, RenderInfo renderInfo, bool renderTickChange = true)
    {
        if (m_visibleEntities.Count == 0)
        {
            if (m_hasOpaque || HasAlphaToRender() || m_hasFuzz)
                ClearBatches(resetStaticCache: true);
            return;
        }

        bool mvpChanged = !m_batchesBuiltForCurrentTick || m_lastMvp != renderInfo.Uniforms.Mvp;
        if (!renderTickChange && !m_anyDynamicVoxel && !mvpChanged)
            return;

        bool forceStaticUpload = renderTickChange || !m_batchesBuiltForCurrentTick;
        ClearBatches(resetStaticCache: forceStaticUpload);
        m_lastMvp = renderInfo.Uniforms.Mvp;
        m_batchesBuiltForCurrentTick = true;

        EnsureCapacity(m_archiveCollection.Voxels.Voxels.Count);
        if (mvpChanged || renderTickChange)
            Frustum.SetFrustumPlanes(ref renderInfo.Uniforms.Mvp, ref m_frameFrustum);

        int gametick = world.Gametick;
        double tickFrac = renderInfo.TickFraction;
        bool paused = world.DrawPause;

        for (int i = 0; i < m_visibleEntities.Count; i++)
        {
            var item = m_visibleEntities[i];
            var entity = item.Entity;
            if (entity.IsDisposed)
                continue;

            bool entityDynamic = item.IsDynamicOrientation || entity.Position != entity.PrevPosition;
            double cx = entity.PrevPosition.X + (entity.Position.X - entity.PrevPosition.X) * tickFrac + entity.WorldOffset.X;
            double cy = entity.PrevPosition.Y + (entity.Position.Y - entity.PrevPosition.Y) * tickFrac + entity.WorldOffset.Y;
            double cz = entity.PrevPosition.Z + (entity.Position.Z - entity.PrevPosition.Z) * tickFrac + entity.WorldOffset.Z + item.BoundCenterZ;
            if (!m_frameFrustum.SphereInFrustum(new Vec3D(cx, cy, cz), item.BoundRadius))
                continue;

            int voxelId = item.Def.VoxelId;
            byte lodLevel = item.LodLevel;
            if (lodLevel == 3)
            {
                if ((uint)voxelId >= (uint)m_lod3Meshes.Length || m_lod3Meshes[voxelId] == null)
                {
                    if (GetOrCreateLod3Mesh(item.Def) == null)
                        lodLevel = 2;
                }
            }
            if (lodLevel == 2)
            {
                if ((uint)voxelId >= (uint)m_lod2Meshes.Length || m_lod2Meshes[voxelId] == null)
                {
                    if (GetOrCreateLod2Mesh(item.Def) == null)
                        lodLevel = 1;
                }
            }
            if (lodLevel == 1)
            {
                if ((uint)voxelId >= (uint)m_lodMeshes.Length || m_lodMeshes[voxelId] == null)
                {
                    if (GetOrCreateLodMesh(item.Def) == null)
                        lodLevel = 0;
                }
            }
            if (lodLevel == 0 && ((uint)voxelId >= (uint)m_meshes.Length || m_meshes[voxelId] == null))
                GetOrCreateMesh(item.Def);

            var xform = item.IsDynamicOrientation
                ? VoxelTransform.Compute(entity, item.Def, gametick, tickFrac, paused, item.AllowAngleInterpolation)
                : item.CachedTransform;

            float ox = xform.WorldOffset.X + (float)entity.WorldOffset.X;
            float oy = xform.WorldOffset.Y + (float)entity.WorldOffset.Y;
            float oz = xform.WorldOffset.Z + (float)entity.WorldOffset.Z;

            var inst = new VoxelInstanceVertex
            {
                Pos = new Vec3F(
                    (float)entity.Position.X + ox,
                    (float)entity.Position.Y + oy,
                    (float)entity.Position.Z + oz),
                PrevPos = new Vec3F(
                    (float)entity.PrevPosition.X + ox,
                    (float)entity.PrevPosition.Y + oy,
                    (float)entity.PrevPosition.Z + oz),
                Row0 = xform.Row0,
                Row1 = xform.Row1,
                Row2 = xform.Row2,
                SurfaceOptions = item.SurfaceOptions,
                RenderOptions = item.RenderOptions
            };

            int slot = StyleToSlot(item.Style);
            MeshStyleBatch?[,] targetBatches = lodLevel switch
            {
                3 => m_lod3Batches,
                2 => m_lod2Batches,
                1 => m_lodBatches,
                _ => m_batches
            };
            List<int> activeList = lodLevel switch
            {
                3 => m_activeLod3MeshesByStyle[slot],
                2 => m_activeLod2MeshesByStyle[slot],
                1 => m_activeLodMeshesByStyle[slot],
                _ => m_activeMeshesByStyle[slot]
            };

            var batch = targetBatches[voxelId, slot];
            if (batch == null)
            {
                batch = new MeshStyleBatch();
                batch.BeginRebuild(resetStaticCache: true);
                targetBatches[voxelId, slot] = batch;
            }

            if (!batch.HasAny)
                activeList.Add(voxelId);

            if (entityDynamic)
                batch.HasDynamic = true;
            else
                batch.StaticSignature = (batch.StaticSignature ^ (ulong)(uint)entity.Id ^ ((ulong)(uint)i << 32)) * 1099511628211UL;

            if (xform.NegativeDeterminant)
                batch.FlippedWinding.Add(inst);
            else
                batch.NormalWinding.Add(inst);

            m_hasStyle[slot] = true;
            if (item.Style == RenderDataStyle.Normal)
                m_hasOpaque = true;
            else if (item.Style == RenderDataStyle.Fuzzy)
                m_hasFuzz = true;
            else if (item.Style == RenderDataStyle.Translucent)
                m_hasOitAlpha = true;
            else
                m_hasDirectBlend = true;
        }

        // Finalize per-batch upload generations and pack all visible instances into the single shared
        // GPU instance VBO (GL 4.2+ DrawElementsInstancedBaseInstance) to eliminate per-mesh glBufferData stalls.
        bool anyBatchChanged = false;
        for (int s = 0; s < StyleCount; s++)
        {
            if (!m_hasStyle[s])
                continue;
            anyBatchChanged |= FinalizeBatchListGenerations(m_activeMeshesByStyle[s], m_batches, s, forceStaticUpload);
            anyBatchChanged |= FinalizeBatchListGenerations(m_activeLodMeshesByStyle[s], m_lodBatches, s, forceStaticUpload);
            anyBatchChanged |= FinalizeBatchListGenerations(m_activeLod2MeshesByStyle[s], m_lod2Batches, s, forceStaticUpload);
            anyBatchChanged |= FinalizeBatchListGenerations(m_activeLod3MeshesByStyle[s], m_lod3Batches, s, forceStaticUpload);
        }

        if (m_useSharedInstanceBuffer && m_sharedInstanceVboId != 0 && (anyBatchChanged || m_sharedInstanceDirty))
            UploadSharedInstanceBuffer();
    }

    private bool FinalizeBatchListGenerations(List<int> activeIds, MeshStyleBatch?[,] batches, int slot, bool forceBump)
    {
        bool changed = false;
        for (int i = 0; i < activeIds.Count; i++)
        {
            var batch = batches[activeIds[i], slot];
            if (batch != null && batch.FinalizeUploadGeneration(forceBump, ref m_batchGeneration))
                changed = true;
        }
        return changed;
    }

    private unsafe void UploadSharedInstanceBuffer()
    {
        m_sharedInstances.Clear();
        for (int s = 0; s < StyleCount; s++)
        {
            if (!m_hasStyle[s])
                continue;
            PackBatchList(m_activeMeshesByStyle[s], m_batches, s);
            PackBatchList(m_activeLodMeshesByStyle[s], m_lodBatches, s);
            PackBatchList(m_activeLod2MeshesByStyle[s], m_lod2Batches, s);
            PackBatchList(m_activeLod3MeshesByStyle[s], m_lod3Batches, s);
        }

        m_sharedInstanceDirty = false;
        if (m_sharedInstances.Length == 0)
            return;

        GL.BindBuffer(BufferTarget.ArrayBuffer, m_sharedInstanceVboId);
        fixed (VoxelInstanceVertex* ptr = m_sharedInstances.Data)
        {
            GL.BufferData(BufferTarget.ArrayBuffer, m_sharedInstances.Length * InstanceVertexStride, new IntPtr(ptr), BufferUsageHint.StreamDraw);
        }
        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
    }

    private void PackBatchList(List<int> activeIds, MeshStyleBatch?[,] batches, int slot)
    {
        for (int i = 0; i < activeIds.Count; i++)
        {
            var batch = batches[activeIds[i], slot];
            if (batch == null || !batch.HasAny)
                continue;

            int normalCount = batch.NormalWinding.Length;
            if (normalCount > 0)
            {
                batch.SharedNormalBaseInstance = m_sharedInstances.Length;
                m_sharedInstances.EnsureCapacity(m_sharedInstances.Length + normalCount);
                batch.NormalWinding.Data.AsSpan(0, normalCount).CopyTo(m_sharedInstances.Data.AsSpan(m_sharedInstances.Length, normalCount));
                m_sharedInstances.Length += normalCount;
            }

            int flippedCount = batch.FlippedWinding.Length;
            if (flippedCount > 0)
            {
                batch.SharedFlippedBaseInstance = m_sharedInstances.Length;
                m_sharedInstances.EnsureCapacity(m_sharedInstances.Length + flippedCount);
                batch.FlippedWinding.Data.AsSpan(0, flippedCount).CopyTo(m_sharedInstances.Data.AsSpan(m_sharedInstances.Length, flippedCount));
                m_sharedInstances.Length += flippedCount;
            }
        }
    }

    public void RenderOpaque(RenderInfo renderInfo)
    {
        if (!m_hasOpaque)
            return;

        m_programs.VoxelProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.VoxelProgram.Program, renderInfo);
        RenderStyleBatches(RenderDataStyle.Normal);
        m_programs.VoxelProgram.Program.Unbind();

        if (!m_loggedFirstDraw)
        {
            m_loggedFirstDraw = true;
            var err = GL.GetError();
            Log.Debug($"VoxelRenderer: rendered {m_visibleEntities.Count} visible voxel entities across {m_activeMeshesByStyle[0].Count} opaque mesh batches (GL error: {err}).");
        }
    }

    public void RenderOitTransparentPass(RenderInfo renderInfo)
    {
        if (!m_hasOitAlpha && !m_hasFuzz)
            return;

        m_programs.VoxelTransparentProgram.Program.Bind();
        m_programs.VoxelTransparentProgram.Program.RenderFuzz(false);
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.VoxelTransparentProgram.Program, renderInfo);
        RenderStyleBatches(RenderDataStyle.Translucent);
        RenderStyleBatches(RenderDataStyle.Fuzzy);
        m_programs.VoxelTransparentProgram.Program.Unbind();
    }

    public void RenderDirectBlendPass(RenderInfo renderInfo)
    {
        if (!m_hasDirectBlend)
            return;

        var program = m_programs.VoxelDirectBlendProgram.Program;
        program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(program, renderInfo);

        if (HasDataToRenderByStyle(RenderDataStyle.Add))
        {
            LegacyWorldRenderer.SetBlendEquation(RenderDataStyle.Add);
            RenderStyleBatches(RenderDataStyle.Add);
        }

        if (HasDataToRenderByStyle(RenderDataStyle.ColorAdd))
        {
            LegacyWorldRenderer.SetBlendEquation(RenderDataStyle.ColorAdd);
            program.ColorClamp(0.9f);
            RenderStyleBatches(RenderDataStyle.ColorAdd);
            program.ColorClamp(1f);
        }

        if (HasDataToRenderByStyle(RenderDataStyle.Subtract))
        {
            LegacyWorldRenderer.SetBlendEquation(RenderDataStyle.Subtract);
            RenderStyleBatches(RenderDataStyle.Subtract);
        }

        program.Unbind();
    }

    public void RenderOitTransparentFuzzPass(RenderInfo renderInfo)
    {
        if (!m_hasFuzz)
            return;

        m_programs.VoxelTransparentProgram.Program.Bind();
        m_programs.VoxelTransparentProgram.Program.RenderFuzz(true);
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.VoxelTransparentProgram.Program, renderInfo);
        RenderStyleBatches(RenderDataStyle.Fuzzy);
        m_programs.VoxelTransparentProgram.Program.Unbind();
    }

    public void StartRenderOitCompositePass(RenderInfo renderInfo)
    {
        m_programs.VoxelCompositeProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.VoxelCompositeProgram.Program, renderInfo);
    }

    public void RenderOitFuzzRefractionPass(RenderInfo renderInfo, bool renderColor)
    {
        if (!m_hasFuzz)
            return;

        m_programs.VoxelFuzzRefractionProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        m_programs.VoxelFuzzRefractionProgram.Program.RenderFuzzRefractionColor(renderColor);
        SetUniforms(m_programs.VoxelFuzzRefractionProgram.Program, renderInfo);
        RenderStyleBatches(RenderDataStyle.Fuzzy);
        m_programs.VoxelFuzzRefractionProgram.Program.Unbind();
    }

    public override void Render(RenderDataStyle style) => RenderStyleBatches(style);

    private void RenderStyleBatches(RenderDataStyle style)
    {
        int slot = StyleToSlot(style);
        if ((uint)slot >= StyleCount || !m_hasStyle[slot])
            return;

        var activeIds = m_activeMeshesByStyle[slot];
        var activeLodIds = m_activeLodMeshesByStyle[slot];
        var activeLod2Ids = m_activeLod2MeshesByStyle[slot];
        var activeLod3Ids = m_activeLod3MeshesByStyle[slot];
        if (activeIds.Count == 0 && activeLodIds.Count == 0 && activeLod2Ids.Count == 0 && activeLod3Ids.Count == 0)
            return;

        GL.Enable(EnableCap.CullFace);
        GL.CullFace(TriangleFace.Back);

        int lastBoundPaletteTex = -1;
        DrawBatchList(activeIds, m_meshes, m_batches, slot, ref lastBoundPaletteTex);
        DrawBatchList(activeLodIds, m_lodMeshes, m_lodBatches, slot, ref lastBoundPaletteTex);
        DrawBatchList(activeLod2Ids, m_lod2Meshes, m_lod2Batches, slot, ref lastBoundPaletteTex);
        DrawBatchList(activeLod3Ids, m_lod3Meshes, m_lod3Batches, slot, ref lastBoundPaletteTex);
    }

    private void DrawBatchList(List<int> activeIds, GLVoxelMesh?[] meshes, MeshStyleBatch?[,] batches, int slot, ref int lastBoundPaletteTex)
    {
        bool useShared = m_useSharedInstanceBuffer && m_sharedInstanceVboId != 0;
        for (int i = 0; i < activeIds.Count; i++)
        {
            int id = activeIds[i];
            var mesh = meshes[id];
            var batch = batches[id, slot];
            if (mesh == null || batch == null || !batch.HasAny)
                continue;

            int texId = mesh.PaletteTextureId;
            if (texId != lastBoundPaletteTex)
            {
                mesh.BindPaletteTexture();
                lastBoundPaletteTex = texId;
            }
            else
            {
                mesh.EnsurePaletteModeUpToDate();
            }

            int gen = batch.UploadGeneration;
            if (batch.NormalWinding.Length > 0)
            {
                int count = batch.NormalWinding.Length;
                if (useShared)
                    mesh.DrawBaseInstance(batch.SharedNormalBaseInstance, count);
                else
                    mesh.DrawInstances(batch.NormalWinding.Data.AsSpan(0, count), batch.NormalWinding, gen);
                m_renderProfiler.DrawCounts.Voxels++;
                m_renderProfiler.VertexCounts.Voxels += (long)mesh.IndexCount * count;
            }

            if (batch.FlippedWinding.Length > 0)
            {
                int count = batch.FlippedWinding.Length;
                GL.CullFace(TriangleFace.Front);
                if (useShared)
                    mesh.DrawBaseInstance(batch.SharedFlippedBaseInstance, count);
                else
                    mesh.DrawInstances(batch.FlippedWinding.Data.AsSpan(0, count), batch.FlippedWinding, gen);
                GL.CullFace(TriangleFace.Back);
                m_renderProfiler.DrawCounts.Voxels++;
                m_renderProfiler.VertexCounts.Voxels += (long)mesh.IndexCount * count;
            }
        }
    }

    internal void RecordHudVoxelDraw(int indexCount)
    {
        m_sharedInstanceDirty = true;
        m_renderProfiler.DrawCounts.Voxels++;
        m_renderProfiler.VertexCounts.Voxels += indexCount;
    }

    internal static void SetUniforms(VoxelProgram program, RenderInfo renderInfo)
    {
        program.BoundTexture(BindTextures.BoundTexture);
        program.BrightmapTexture(BindTextures.BrightmapTexture);
        program.ColormapTexture(BindTextures.Colormap);
        program.SectorColormapTexture(BindTextures.SectorColormap);
        program.SectorFogTexture(BindTextures.SectorFog);
        program.ExtraLight(renderInfo.Uniforms.ExtraLightOrColorMapIndex);
        program.HasInvulnerability(renderInfo.Uniforms.DrawInvulnerability);
        program.PowerupColormap(renderInfo.Uniforms.PowerupColormap);
        program.LightLevelMix(renderInfo.Uniforms.Mix);
        program.Mvp(renderInfo.Uniforms.Mvp);
        program.MvpNoPitch(renderInfo.Uniforms.MvpNoPitch);
        program.FuzzFrac(renderInfo.Uniforms.TimeFrac);
        program.TimeFrac(renderInfo.TickFraction);
        program.DistanceOffset(Renderer.GetDistanceOffset(renderInfo));
        program.ColorMix(renderInfo.Uniforms.ColorMix.Global);
        program.FuzzDiv(renderInfo.Uniforms.FuzzDiv);
        program.PaletteIndex((int)renderInfo.Uniforms.PaletteIndex);
        program.ColorMapIndex(renderInfo.Uniforms.ColorMapUniforms.GlobalIndex);
        program.LightMode(renderInfo.Uniforms.LightMode);
        program.GammaCorrection(renderInfo.Uniforms.GammaCorrection);
        program.ViewPos(renderInfo.Camera.Position);
        program.ScreenBounds((renderInfo.Viewport.Width - 1, renderInfo.Viewport.Height - 1));
        program.UseSectorFog(renderInfo.Uniforms.SectorFogIndex);
        program.ColorClamp(1f);
        program.Spotlight(renderInfo.Uniforms.Spotlight);
        program.DynamicPointLights(renderInfo.Uniforms.DynamicPointLights);

        float maxDistanceSquared = renderInfo.Uniforms.MaxDistance * renderInfo.Uniforms.MaxDistance;
        program.MaxDistanceSquared(maxDistanceSquared);
        program.FadeDistance(maxDistanceSquared / 2f);

        if (program is VoxelCompositeProgram)
        {
            program.AccumTexture(BindTextures.AccumTexture);
            program.AccumCountTexture(BindTextures.AccumCountTexture);
        }

        if (program is VoxelFuzzRefractionProgram)
        {
            program.AccumTexture(BindTextures.AccumTexture);
            program.AccumCountTexture(BindTextures.AccumCountTexture);
            program.FuzzTexture(BindTextures.FuzzTexture);
            program.OpaqueTexture(BindTextures.OpaqueTexture);
        }
    }

    private void ClearBatches(bool resetStaticCache)
    {
        m_hasOpaque = false;
        m_hasFuzz = false;
        m_hasOitAlpha = false;
        m_hasDirectBlend = false;
        for (int s = 0; s < StyleCount; s++)
        {
            m_hasStyle[s] = false;
            var active = m_activeMeshesByStyle[s];
            for (int i = 0; i < active.Count; i++)
                m_batches[active[i], s]?.BeginRebuild(resetStaticCache);
            active.Clear();

            var activeLod = m_activeLodMeshesByStyle[s];
            for (int i = 0; i < activeLod.Count; i++)
                m_lodBatches[activeLod[i], s]?.BeginRebuild(resetStaticCache);
            activeLod.Clear();

            var activeLod2 = m_activeLod2MeshesByStyle[s];
            for (int i = 0; i < activeLod2.Count; i++)
                m_lod2Batches[activeLod2[i], s]?.BeginRebuild(resetStaticCache);
            activeLod2.Clear();

            var activeLod3 = m_activeLod3MeshesByStyle[s];
            for (int i = 0; i < activeLod3.Count; i++)
                m_lod3Batches[activeLod3[i], s]?.BeginRebuild(resetStaticCache);
            activeLod3.Clear();
        }
    }

    private void EnsureCapacity(int required)
    {
        if (required <= m_meshes.Length)
            return;

        int newLen = Math.Max(required, Math.Max(16, m_meshes.Length * 2));
        Array.Resize(ref m_meshes, newLen);
        Array.Resize(ref m_lodMeshes, newLen);
        Array.Resize(ref m_lod2Meshes, newLen);
        Array.Resize(ref m_lod3Meshes, newLen);

        var newBatches = new MeshStyleBatch?[newLen, StyleCount];
        var newLodBatches = new MeshStyleBatch?[newLen, StyleCount];
        var newLod2Batches = new MeshStyleBatch?[newLen, StyleCount];
        var newLod3Batches = new MeshStyleBatch?[newLen, StyleCount];
        int oldRows = m_batches.GetLength(0);
        for (int r = 0; r < oldRows; r++)
        {
            for (int c = 0; c < StyleCount; c++)
            {
                newBatches[r, c] = m_batches[r, c];
                newLodBatches[r, c] = m_lodBatches[r, c];
                newLod2Batches[r, c] = m_lod2Batches[r, c];
                newLod3Batches[r, c] = m_lod3Batches[r, c];
            }
        }
        m_batches = newBatches;
        m_lodBatches = newLodBatches;
        m_lod2Batches = newLod2Batches;
        m_lod3Batches = newLod3Batches;
    }

    private static RenderDataStyle ToRenderDataStyle(RenderStyle style) => style switch
    {
        RenderStyle.Translucent => RenderDataStyle.Translucent,
        RenderStyle.Stencil => RenderDataStyle.Translucent,
        RenderStyle.Shaded => RenderDataStyle.Translucent,
        RenderStyle.Add => RenderDataStyle.Add,
        RenderStyle.AddStencil => RenderDataStyle.Add,
        RenderStyle.AddShaded => RenderDataStyle.Add,
        RenderStyle.ColorAdd => RenderDataStyle.ColorAdd,
        RenderStyle.ColorAddFullBright => RenderDataStyle.ColorAdd,
        RenderStyle.ColorAddExplosion => RenderDataStyle.ColorAdd,
        RenderStyle.Subtract => RenderDataStyle.Subtract,
        RenderStyle.Fuzzy => RenderDataStyle.Fuzzy,
        _ => RenderDataStyle.Normal
    };

    private static int StyleToSlot(RenderDataStyle style) => style switch
    {
        RenderDataStyle.Normal => 0,
        RenderDataStyle.Translucent => 1,
        RenderDataStyle.Add => 2,
        RenderDataStyle.ColorAdd => 3,
        RenderDataStyle.Fuzzy => 4,
        RenderDataStyle.Subtract => 5,
        _ => 0
    };

    public void Dispose()
    {
        if (m_disposed)
            return;

        foreach (var mesh in m_meshesByData.Values)
            mesh.Dispose();
        m_meshesByData.Clear();
        Array.Clear(m_meshes);

        foreach (var mesh in m_lodMeshesByData.Values)
            mesh.Dispose();
        m_lodMeshesByData.Clear();
        Array.Clear(m_lodMeshes);

        foreach (var mesh in m_lod2MeshesByData.Values)
            mesh.Dispose();
        m_lod2MeshesByData.Clear();
        Array.Clear(m_lod2Meshes);

        foreach (var mesh in m_lod3MeshesByData.Values)
            mesh.Dispose();
        m_lod3MeshesByData.Clear();
        Array.Clear(m_lod3Meshes);

        foreach (var palTex in m_paletteTexturesByData.Values)
            palTex.Dispose();
        m_paletteTexturesByData.Clear();
        m_sharedPlaypalTexture?.Dispose();
        m_sharedPlaypalTexture = null;

        if (m_sharedInstanceVboId != 0)
        {
            GL.DeleteBuffer(m_sharedInstanceVboId);
            m_sharedInstanceVboId = 0;
        }
        m_sharedInstances.Clear();

        m_visibleEntities.Clear();
        m_disposed = true;
        GC.SuppressFinalize(this);
    }
}
