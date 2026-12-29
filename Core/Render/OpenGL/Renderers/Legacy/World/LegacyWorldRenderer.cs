using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Framebuffer;
using Helion.Render.OpenGL.Renderers.Legacy.World.Data;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Render.OpenGL.Renderers.Legacy.World.Geometry;
using Helion.Render.OpenGL.Renderers.Legacy.World.Decals;
using Helion.Render.OpenGL.Renderers.Legacy.World.Models;
using Helion.Render.OpenGL.Renderers.Legacy.World.Primitives;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Texture.Legacy;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Loggers;
using Helion.Util.Profiling.Timers;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Geometry.Sectors;
using NLog;
using OpenTK.Graphics.OpenGL;
using System;
using System.Diagnostics;

namespace Helion.Render.OpenGL.Renderers.Legacy.World;

public partial class LegacyWorldRenderer : WorldRenderer
{
    public override TextureBuckets SpriteTextureBuckets { get; protected set; }

    const int EntityRenderIndexMax = 100;
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private readonly IConfig m_config;
    private readonly GeometryRenderer m_geometryRenderer;
    private readonly EntityRenderer m_entityRenderer;
    private readonly VoxelRenderer m_voxelRenderer;
    private readonly VoxelHudRenderer m_voxelHudRenderer;
    private readonly ModelRenderer m_modelRenderer;
    private readonly DecalRenderer m_decalRenderer;
    private readonly PrimitiveWorldRenderer m_primitiveRenderer = new();
    private readonly RenderWorldDataManager m_worldDataManager;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly LegacyGLTextureManager m_textureManager;
    private readonly Stopwatch m_stopwatch = new();
    private readonly OitFrameBuffer m_oitFrameBuffer = new();
    private readonly RenderInfo m_downSizedRenderInfo = new();
    private readonly RenderProfiler m_renderProfiler;
    private readonly bool m_vanillaRender;
    private Vec2D m_occludeViewPos;
    private bool m_occlude;
    private bool m_renderStatic;
    private bool m_lastRenderStatic;
    private bool m_pixelGapCorrection;
    private bool m_downscaleVanillaBuffer;
    private bool m_postProcessingEffects;
    private bool m_lastUseBsp;
    private bool m_spritesCached;
    private bool m_chaseCam;
    private int m_lastTicker = -1;
    private int m_invisibleSpriteIndex = -1;
    private Entity? m_viewerEntity;
    private IWorld? m_previousWorld;
    private RenderBlockMapData m_renderData;
    private TransferHeightView m_lastTransferHeightsView;
    private PlaneClipFrameBuffer? m_planeClipFrameBuffer;
    private PlaneClipFrameBuffer? m_wallClipFrameBuffer;

    private readonly WorldRenderPrograms m_programs;

    public LegacyWorldRenderer(IConfig config, ArchiveCollection archiveCollection, LegacyGLTextureManager textureManager, WorldRenderPrograms renderPrograms, RenderProfiler renderProfiler)
    {
        m_config = config;
        m_programs = renderPrograms;
        m_renderProfiler = renderProfiler;
        m_entityRenderer = new(config, textureManager, archiveCollection, renderProfiler, m_programs);
        m_voxelRenderer = new(config, archiveCollection, renderProfiler, m_programs);
        m_voxelHudRenderer = new(archiveCollection, m_programs);
        m_modelRenderer = new(config, archiveCollection, renderProfiler, m_programs);
        m_decalRenderer = new(archiveCollection);
        m_worldDataManager = new(m_programs.InterpolationProgram, OnDynamicDraw, textureManager.NullHeightmapTexture);
        m_geometryRenderer = new(config, archiveCollection, textureManager, m_programs, m_worldDataManager, m_viewClipper, m_viewClipperPrev, renderProfiler);
        m_archiveCollection = archiveCollection;
        m_textureManager = textureManager;
        m_vanillaRender = config.Render.VanillaRender;
    }

    private void OnDynamicDraw(int vertexCount)
    {
        m_renderProfiler.DrawCounts.GeometryDynamic++;
        m_renderProfiler.VertexCounts.GeometryDynamic += vertexCount;
    }

    ~LegacyWorldRenderer()
    {
        ReleaseUnmanagedResources();
    }

    public override void Dispose()
    {
        ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }

    public override void UpdateToNewWorld(IWorld world, RenderInfoOptions options)
    {
        m_stopwatch.Restart();
        TransferHeights.FlushSectorReferences();
        m_lastRenderedWorld.SetTarget(world);

        if (m_vanillaRender && m_planeClipFrameBuffer == null)
            m_planeClipFrameBuffer = new();
        else
            m_planeClipFrameBuffer?.Dispose();

        if (m_vanillaRender && m_wallClipFrameBuffer == null)
            m_wallClipFrameBuffer = new();
        else
            m_wallClipFrameBuffer?.Dispose();

        m_previousWorld?.OnResetInterpolation -= World_OnResetInterpolation;

        if (!m_spritesCached)
        {
            SpriteTextureBuckets = GLTextureArrayBuilder.BuildSprites(m_textureManager, m_archiveCollection.TextureManager.SpriteDefinitions);
            m_spritesCached = true;
        }

        m_voxelRenderer.PreloadWorldMeshes(world);

        m_geometryRenderer.UpdateTo(world);
        m_entityRenderer.UpdateTo(world);
        m_invisibleSpriteIndex = m_archiveCollection.EntityFrameTable.InvisibleSpriteIndex;
        world.OnResetInterpolation += World_OnResetInterpolation;
        m_previousWorld = world;
        m_lastTicker = -1;
        m_pixelGapCorrection = m_config.Render.PixelGapCorrection.Value;
        m_lastTransferHeightsView = TransferHeightView.Middle;
        m_bspHeuristics = world.GetBspHeuristics();
        m_smoothedBspTimeUs = -1;
        m_bspTimeWindow.Clear();
        m_aboveThresholdCount = 0;
        m_belowThresholdCount = 0;
        m_hasStaticVisibility = false;
        m_hasWideViewCone = false;
        m_staticVisCheckCount = 0;
        Array.Clear(m_visibleSubsectorCheck);
        Array.Clear(m_visibleRenderBlockCheck);

        m_stopwatch.Stop();
        Log.Info($"Completed level geometry {m_stopwatch.Elapsed}");
    }

    private void World_OnResetInterpolation(object? sender, EventArgs e)
    {
        m_lastTicker = -1;
        ResetInterpolation((IWorld)sender!);
    }

    private bool NeedsRenderTickChange(IWorld world, TransferHeightView view) => m_lastTicker != world.GameTicker || m_renderStatic != m_lastRenderStatic || m_lastTransferHeightsView != view;

    private void IterateBlockmap(IWorld world)
    {
        Box2D box = new(m_renderData.ViewPosInterpolated.X, m_renderData.ViewPosInterpolated.Y, m_renderData.MaxDistance);

        Vec2D occluder = m_renderData.OccludePos ?? Vec2D.Zero;
        bool occlude = m_renderData.OccludePos.HasValue;

        var it = world.RenderBlockmap.CreateBoxIteration(box);
        var dimension = world.RenderBlockmap.Dimension;
        var origin = world.RenderBlockmap.Origin;
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                var index = by * it.Width + bx;
                if (occlude && !BlockInView(bx, by, dimension, origin, occluder, m_renderData.ViewDirection))
                    continue;

                RenderSectors(world, index);

                if (m_renderStatic)
                    RenderSides(world, index);

                var headEntity = world.RenderBlockmap.HeadRenderEntities[index];
                if (headEntity != null && (!m_hasStaticVisibility || IsRenderBlockEntitiesVisible(index, bx, by, dimension, origin)))
                {
                    var renderIndex = 0;
                    for (var entity = headEntity; entity != null; entity = entity.RenderBlockNext)
                    {
                        renderIndex = renderIndex % EntityRenderIndexMax;
                        RenderEntity(world, entity, renderIndex++);
                    }
                }
            }
        }

        m_lastTicker = world.GameTicker;
    }

    private void SetupRenderData(IWorld world, RenderInfo renderInfo)
    {
        m_renderData.ViewerEntity = renderInfo.ViewerEntity;
        m_renderData.ViewPosInterpolated = renderInfo.Camera.PositionInterpolated.XY.Double;
        m_renderData.ViewPosInterpolated3D = renderInfo.Camera.PositionInterpolated.Double;
        m_renderData.ViewPos3D = renderInfo.Camera.Position.Double;
        m_renderData.ViewDirection = renderInfo.Camera.Direction.XY.Double;
        m_renderData.ViewIsland = world.Geometry.IslandGeometry.Islands[world.Geometry.SubsectorToIslandId[renderInfo.ViewerEntity.SubsectorId]];

        m_viewerEntity = renderInfo.ViewerEntity;
        m_renderData.CheckCount = ++WorldStatic.CheckCounter;

        m_renderData.MaxDistance = renderInfo.Uniforms.MaxDistance;

        m_renderData.MaxDistanceSquared = m_renderData.MaxDistance * m_renderData.MaxDistance;
        m_renderData.OccludePos = m_occlude ? m_occludeViewPos : null;
    }

    private static bool BlockInView(int x, int y, int dimension, in Vec2D origin, in Vec2D viewPos, in Vec2D viewDirection)
    {
        var minX = x * dimension + origin.X;
        var minY = y * dimension + origin.Y;
        var maxX = minX + dimension;
        var maxY = minY + dimension;

        var vx = viewDirection.X;
        var vy = viewDirection.Y;

        var dxMin = minX - viewPos.X;
        var dxMax = maxX - viewPos.X;
        var dyMin = minY - viewPos.Y;
        var dyMax = maxY - viewPos.Y;

        // Avoid branch misprediction by forcing computation with bitwise or
        return (dxMin * vx + dyMin * vy) >= 0 | (dxMax * vx + dyMax * vy) >= 0 | (dxMin * vx + dyMax * vy) >= 0 | (dxMax * vx + dyMin * vy) >= 0;
    }

    private void RenderSectors(IWorld world, int blockIndex)
    {
        var sectorList = world.RenderBlockmap.DynamicSectors[blockIndex];
        if (sectorList == null)
            return;

        for (var islandNode = sectorList.Head; islandNode != null; islandNode = islandNode.Next)
        {
            var sectorIsland = islandNode.Value.Island;
            var sector = islandNode.Value.Sector;
            // Multiple 3D sectors can link in the same island so this check can't short here.
            // The island node's sector is the fake 3D sector so using the CheckCount on it is valid below.
            if (sector.Sector3D == null && sector.Sectors3D.Length == 0 && sectorIsland.BlockmapCount == m_renderData.CheckCount)
                continue;

            sectorIsland.BlockmapCount = m_renderData.CheckCount;
            if (sectorIsland.ParentIsland != null && sectorIsland.ParentIsland != m_renderData.ViewIsland)
                continue;

            if (sector.CheckCount == m_renderData.CheckCount)
                continue;

            var dx1 = MathHelper.Max(sectorIsland.Box.Min.X - m_renderData.ViewPosInterpolated.X, MathHelper.Max(0, m_renderData.ViewPosInterpolated.X - sectorIsland.Box.Max.X));
            var dy1 = MathHelper.Max(sectorIsland.Box.Min.Y - m_renderData.ViewPosInterpolated.Y, MathHelper.Max(0, m_renderData.ViewPosInterpolated.Y - sectorIsland.Box.Max.Y));
            if (dx1 * dx1 + dy1 * dy1 <= m_renderData.MaxDistanceSquared)
            {
                m_geometryRenderer.RenderSector(sector, m_renderData.ViewPos3D, m_renderData.ViewPosInterpolated3D);
                sector.CheckCount = m_renderData.CheckCount;
            }
        }
    }

    private void RenderSides(IWorld world, int blockIndex)
    {
        var sides = world.RenderBlockmap.DynamicSides[blockIndex];
        if (sides == null)
            return;

        // DynamicSides are scrolling textures and should not setup cover walls.
        m_geometryRenderer.SetBufferCoverWall(false);
        for (int i = 0; i < sides.Length; i++)
        {
            var side = sides.Data[i];
            if (side.BlockmapCount == m_renderData.CheckCount)
                continue;
            if (side.Sector.IsMoving || (side.PartnerSide != null && side.PartnerSide.Sector.IsMoving))
                continue;

            side.BlockmapCount = m_renderData.CheckCount;
            m_geometryRenderer.RenderSectorWall(side.Sector, side.Line, m_renderData.ViewPos3D, m_renderData.ViewPosInterpolated3D);
        }
        m_geometryRenderer.SetBufferCoverWall(true);
    }

    public static bool IsEntitySpriteInvisible(Entity entity, int invisibleSpriteIndex) =>
        entity.ScriptSpriteIndex >= 0
            ? entity.ScriptSpriteIndex == invisibleSpriteIndex
            : entity.FrameState.Frame.IsInvisible;

    void RenderEntity(IWorld world, Entity entity, int renderIndex)
    {
        if (IsEntitySpriteInvisible(entity, m_invisibleSpriteIndex) || entity.Flags.Invisible() || entity.Flags.NoSector() || (!m_chaseCam && entity == m_viewerEntity) || entity.RenderStyle == RenderStyle.None)
            return;

        if (m_renderData.OccludePos.HasValue)
        {
            var entityDx = entity.Position.X - m_renderData.OccludePos.Value.X;
            var entityDy = entity.Position.Y - m_renderData.OccludePos.Value.Y;
            var dot = entityDx * m_renderData.ViewDirection.X + entityDy * m_renderData.ViewDirection.Y;
            if (dot < 0)
                return;
        }

        var dx = MathHelper.Max(entity.Position.X - m_renderData.ViewPosInterpolated.X, MathHelper.Max(0, m_renderData.ViewPosInterpolated.X - entity.Position.X));
        var dy = MathHelper.Max(entity.Position.Y - m_renderData.ViewPosInterpolated.Y, MathHelper.Max(0, m_renderData.ViewPosInterpolated.Y - entity.Position.Y));
        entity.RenderDistanceSquared = dx * dx + dy * dy;
        if (entity.RenderDistanceSquared > m_renderData.MaxDistanceSquared)
            return;

        if (m_hasStaticVisibility && IsEntityOccludedByStaticVisibility(entity))
            return;

        entity.LastRenderGametick = world.Gametick;
        if (entity.VisualOnlyScriptInventoryCount > 0 && !entity.IsTickActive)
            entity.WakeForTick();
        if (!m_modelRenderer.TryRenderEntity(entity, m_lastTransferHeightsView) &&
            !m_voxelRenderer.TryRenderEntity(entity, m_lastTransferHeightsView))
            m_entityRenderer.RenderEntity(entity, m_renderData.ViewPosInterpolated, renderIndex);
        else if (m_config.Render.SpriteShadows.Value != SpriteShadowMode.Off)
            m_entityRenderer.TryRenderShadowOnly(entity, m_renderData.ViewPosInterpolated);
    }

    protected override void PerformRender(IWorld world, RenderInfo renderInfo, GLFramebuffer framebuffer)
    {
        // If the transfer height view is not the middle then the cached static geometry cannot be used.
        // Render all sectors dynamically instead.
        m_lastRenderStatic = m_renderStatic;
        m_renderStatic = m_config.Render.Mode.Value != AdaptiveRenderMode.Bsp && renderInfo.TransferHeightView == TransferHeightView.Middle && !m_lastUseBsp;
        m_postProcessingEffects = m_config.Render.PostProcessingEffects;
        m_chaseCam = world.Player.IsChaseCamera();

        if (renderInfo.TransferHeightView == TransferHeightView.Middle)
        {
            m_lastUseBsp = UseBspBasedOnHeuristic(world);
            m_renderStatic = !m_lastUseBsp;
        }

        var renderTickChange = !m_config.Developer.Render.Lock.Value && NeedsRenderTickChange(world, renderInfo.TransferHeightView);
        m_lastTransferHeightsView = renderInfo.TransferHeightView;

        if (!m_config.Developer.Render.Lock.Value)
            Clear(world, renderInfo, renderTickChange);

        m_geometryRenderer.SetRenderMode(m_renderStatic ? GeometryRenderMode.Dynamic : GeometryRenderMode.All, renderInfo.TransferHeightView, renderTickChange);

        if (framebuffer.DepthTexture == null)
            throw new Exception("Framebuffer must have a depth texture.");

        var dimension = new Dimension(renderInfo.Viewport.Width, renderInfo.Viewport.Height);
        m_oitFrameBuffer.CreateOrUpdate(dimension, framebuffer.DepthTexture);
        framebuffer.Bind();

        var prevDownscale = m_downscaleVanillaBuffer;
        m_downscaleVanillaBuffer = m_config.Render.DownScaleVanillaRenderSampleBuffer.Value > 1;
        SetupClipBuffers(framebuffer, dimension, prevDownscale != m_downscaleVanillaBuffer);

        SetOccludePosition(renderInfo.Camera.PositionInterpolated.Double, renderInfo.Camera.YawRadians, renderInfo.Camera.PitchRadians,
            ref m_occlude, ref m_occludeViewPos);

        if (renderTickChange)
        {
            world.LastRenderGametick = world.Gametick;
            m_renderProfiler.WorldTraversal.Start();
            SetupRenderData(world, renderInfo);

            if (m_renderStatic)
            {
                if (m_voxelRenderer.IsEnabled || world.EntityManager.EntityCount > 512)
                    BuildStaticVisibility(world, renderInfo);
                else
                    m_hasStaticVisibility = false;

                IterateBlockmap(world);
            }
            else
            {
                m_hasStaticVisibility = false;
                TraverseBsp(world, renderInfo);
            }
            m_renderProfiler.WorldTraversal.Stop();

            if (world.Particles.HasTexturedParticles)
            {
                var texturedParticles = world.Particles.ActiveParticles;
                bool hasOcclude = m_renderData.OccludePos.HasValue;
                Vec2D occludePos = hasOcclude ? m_renderData.OccludePos!.Value : Vec2D.Zero;
                Vec2D viewDir = m_renderData.ViewDirection;
                Vec2D viewPos = m_renderData.ViewPosInterpolated;
                double maxDistSq = m_renderData.MaxDistanceSquared;
                for (int i = 0; i < texturedParticles.Length; i++)
                {
                    ref readonly var p = ref texturedParticles[i];
                    if (string.IsNullOrEmpty(p.TextureName))
                        continue;
                    if (hasOcclude && (p.Position.X - occludePos.X) * viewDir.X + (p.Position.Y - occludePos.Y) * viewDir.Y < 0.0)
                        continue;
                    double pdx = p.Position.X - viewPos.X;
                    double pdy = p.Position.Y - viewPos.Y;
                    if (pdx * pdx + pdy * pdy > maxDistSq)
                        continue;
                    m_entityRenderer.RenderTexturedParticle(in p, world, (i + 1) & 0xFFF);
                }
            }

            var visualThinkers = world.ZScriptRuntime?.VisualThinkers;
            if (visualThinkers != null && visualThinkers.Count > 0)
            {
                for (int i = 0; i < visualThinkers.Count; i++)
                {
                    var thinker = visualThinkers[i];
                    if (thinker.IsDestroyed || thinker.NativeHost is not ZScript.Runtime.ZScriptVisualThinkerHost vt)
                        continue;

                    double vdx = vt.Pos.X - m_renderData.ViewPosInterpolated.X;
                    double vdy = vt.Pos.Y - m_renderData.ViewPosInterpolated.Y;
                    if (vdx * vdx + vdy * vdy <= m_renderData.MaxDistanceSquared)
                        m_entityRenderer.RenderVisualThinker(vt, world, (i + 1) & 0xFFF);
                }
            }
        }

        m_renderProfiler.WorldGeometry.Start();
        PopulatePrimitives(world, renderInfo);
        m_voxelRenderer.PrepareFrame(world, renderInfo, renderTickChange);
        m_modelRenderer.PrepareFrame(world, renderInfo, renderTickChange);
        m_geometryRenderer.RenderSkies(renderInfo);
        RenderFloodFill(renderInfo);

        if (m_renderStatic)
            m_geometryRenderer.RenderStaticSkies(renderInfo);

        if (!m_vanillaRender)
        {
            m_programs.InterpolationProgram.Program.Bind();
            GL.ActiveTexture(BindTextures.BoundTexture);
            SetInterpolationUniforms(m_programs.InterpolationProgram.Program, renderInfo);
            m_programs.InterpolationProgram.Program.VertexGapClampUV(m_pixelGapCorrection);
            m_worldDataManager.RenderWalls();
            m_programs.InterpolationProgram.Program.VertexGapClampUV(false);
            m_worldDataManager.RenderFlats();

            if (m_renderStatic)
            {
                m_programs.StaticProgram.Program.Bind();
                GL.ActiveTexture(BindTextures.BoundTexture);
                SetStaticUniforms(m_programs.StaticProgram.Program, renderInfo);
                m_programs.StaticProgram.Program.VertexGapClampUV(m_pixelGapCorrection);
                m_geometryRenderer.RenderStaticGeometryWalls();
                m_programs.StaticProgram.Program.VertexGapClampUV(false);
                m_geometryRenderer.RenderStaticGeometryFlats();
            }

            RenderTwoSidedMiddleWalls(renderInfo);
            m_decalRenderer.Render(world, renderInfo);
            m_entityRenderer.RenderShadows(renderInfo);
            m_entityRenderer.RenderOpaque(renderInfo);
            m_voxelRenderer.RenderOpaque(renderInfo);
            m_modelRenderer.RenderOpaquePass(renderInfo);
            m_primitiveRenderer.RenderAll(renderInfo);
            RenderTransparent(renderInfo, framebuffer);
            if (m_voxelHudRenderer.HasHudVoxelWeapon(world, m_config.Render.Voxels, m_chaseCam, renderInfo.DrawAutomap))
                m_voxelHudRenderer.RenderWeapon(world, renderInfo, m_voxelRenderer);
            m_renderProfiler.WorldGeometry.Stop();
            return;
        }

        m_programs.InterpolationProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetInterpolationUniforms(m_programs.InterpolationProgram.Program, renderInfo);
        m_programs.InterpolationProgram.Program.VertexGapClampUV(m_pixelGapCorrection);
        m_worldDataManager.RenderWalls();

        if (m_downscaleVanillaBuffer)
        {
            m_programs.InterpolationProgram.Program.VertexGapClampUV(false);
            m_worldDataManager.RenderFlats();
        }

        if (m_renderStatic)
        {
            m_programs.StaticProgram.Program.Bind();
            GL.ActiveTexture(BindTextures.BoundTexture);
            SetStaticUniforms(m_programs.StaticProgram.Program, renderInfo);
            m_programs.StaticProgram.Program.VertexGapClampUV(m_pixelGapCorrection);
            m_geometryRenderer.RenderStaticGeometryWalls();

            if (m_downscaleVanillaBuffer)
            {
                m_programs.StaticProgram.Program.VertexGapClampUV(false);
                m_geometryRenderer.RenderStaticGeometryFlats();
            }
        }

        RenderTwoSidedMiddleWalls(renderInfo);

        if (m_wallClipFrameBuffer != null || m_planeClipFrameBuffer != null)
            WriteSpriteClipBuffers(renderInfo, framebuffer);

        m_entityRenderer.RenderShadows(renderInfo);
        m_voxelRenderer.RenderOpaque(renderInfo);
        m_modelRenderer.RenderOpaquePass(renderInfo);
        m_decalRenderer.Render(world, renderInfo);
        m_modelRenderer.RenderVanillaTransparentPass(renderInfo);
        m_primitiveRenderer.RenderAll(renderInfo);

        GL.Clear(ClearBufferMask.DepthBufferBit);

        bool needsDepthRestore = m_entityRenderer.HasDataToRenderByStyle(RenderDataStyle.Normal) || HasAnyTransparentToRender();
        if (needsDepthRestore && (m_primitiveRenderer.HasOpaque || m_voxelRenderer.HasOpaque || m_modelRenderer.HasOpaqueToRender()))
        {
            GL.ColorMask(false, false, false, false);
            if (m_primitiveRenderer.HasOpaque)
                m_primitiveRenderer.RenderOpaque(renderInfo);
            if (m_voxelRenderer.HasOpaque)
                m_voxelRenderer.RenderOpaque(renderInfo);
            if (m_modelRenderer.HasOpaqueToRender())
                m_modelRenderer.RenderOpaquePass(renderInfo);
            GL.ColorMask(true, true, true, true);
        }

        m_entityRenderer.RenderOpaque(renderInfo);
        RenderTransparent(renderInfo, framebuffer);
        if (m_voxelHudRenderer.HasHudVoxelWeapon(world, m_config.Render.Voxels, m_chaseCam, renderInfo.DrawAutomap))
            m_voxelHudRenderer.RenderWeapon(world, renderInfo, m_voxelRenderer);
        m_renderProfiler.WorldGeometry.Stop();
    }

    private void RecreateShaderPrograms(RenderInfoOptions options)
    {
        ShaderVars.FetchSectorColorMap = options.SectorColor;
        ShaderVars.FetchSectorFog = options.SectorFog;
        m_stopwatch.Restart();
        m_programs.Recreate();
        m_stopwatch.Stop();
        HelionLog.Debug($"Recreated shader programs: {m_stopwatch.Elapsed.TotalMilliseconds}ms");
    }

    private void RenderFloodFill(RenderInfo renderInfo)
    {
        // Doom would draw middle textures over flood fill.
        // Setting the factor using PolygonOffset will push them further away in depth so middle textures are closer and render over.
        // Very tiny for reversed z. Flood fill is pushed in world coordinates in the shader.
        m_renderProfiler.WorldFloodFill.Start();
        GL.Enable(EnableCap.PolygonOffsetFill);
        SetPolygonOffsetFloodFill();
        m_geometryRenderer.RenderPortals(renderInfo);
        GL.Disable(EnableCap.PolygonOffsetFill);
        m_renderProfiler.WorldFloodFill.Stop();
    }

    private static void SetPolygonOffsetFloodFill()
    {
        if (ShaderVars.ReversedZ)
            GL.PolygonOffset(-0.005f, -0.002f);
        else
            GL.PolygonOffset(0.05f, 1f);
    }

    private void WriteSpriteClipBuffers(RenderInfo renderInfo, GLFramebuffer framebuffer)
    {
        var useRenderInfo = renderInfo;
        if (renderInfo.Uniforms.DownScaleAmount > 1)
        {
            var downScaleAmount = renderInfo.Uniforms.DownScaleAmount;
            useRenderInfo = m_downSizedRenderInfo;
            var viewport = renderInfo.Viewport;
            viewport = new Rectangle((int)(viewport.X / downScaleAmount), (int)(viewport.Y / downScaleAmount), (int)(viewport.Width / downScaleAmount), (int)(viewport.Height / downScaleAmount));
            m_downSizedRenderInfo.Set(renderInfo.Camera, renderInfo.TickFraction, viewport, renderInfo.ViewerEntity,
                renderInfo.DrawAutomap, renderInfo.AutomapOffset, renderInfo.AutomapScale,
                renderInfo.Config, renderInfo.ViewSector, renderInfo.TransferHeightView, renderInfo.BrightMaps, renderInfo.Options.SectorColor, renderInfo.Options.SectorFog, renderInfo.Options.SectorColorFetchChange);
            m_downSizedRenderInfo.Uniforms = Renderer.GetShaderUniforms(m_config, m_downSizedRenderInfo, renderInfo.Uniforms.BlackColorMapIndex);

            GL.Viewport(viewport.X, viewport.Y, viewport.Width, viewport.Height);
        }

        if (m_planeClipFrameBuffer != null)
            WritePlaneClipData(m_planeClipFrameBuffer, useRenderInfo, framebuffer, false);

        if (m_wallClipFrameBuffer != null)
            WritePlaneClipData(m_wallClipFrameBuffer, useRenderInfo, framebuffer, true);

        if (renderInfo.Uniforms.DownScaleAmount > 1)
            GL.Viewport(renderInfo.Viewport.X, renderInfo.Viewport.Y, renderInfo.Viewport.Width, renderInfo.Viewport.Height);
    }

    private void SetupClipBuffers(GLFramebuffer framebuffer, Dimension dimension, bool downscaleChanged)
    {
        bool bind = false;
        if (m_planeClipFrameBuffer != null)
        {
            var colorBuffer = m_downscaleVanillaBuffer ? null : framebuffer;
            m_planeClipFrameBuffer.CreateOrUpdate("PlaneClip", PlaneClipType.Plane, dimension, colorBuffer, downscaleChanged);
            m_planeClipFrameBuffer.BindFrameBuffer();
            m_planeClipFrameBuffer.Clear();
            bind = true;
        }

        if (m_wallClipFrameBuffer != null)
        {
            m_wallClipFrameBuffer.CreateOrUpdate("WallClip", PlaneClipType.Wall, dimension, null, false);
            m_wallClipFrameBuffer.BindFrameBuffer();
            m_wallClipFrameBuffer.Clear();
            bind = true;
        }

        if (bind)
            framebuffer.Bind();
    }

    private void WritePlaneClipData(PlaneClipFrameBuffer planeClipFrameBuffer, RenderInfo renderInfo, GLFramebuffer framebuffer, bool walls)
    {
        planeClipFrameBuffer.BindFrameBuffer();
        PlaneClipFrameBuffer.StartRender();
        GL.Disable(EnableCap.Blend);

        if (walls)
        {
            m_programs.InterpolationWallClipShader.Program.Bind();
            GL.ActiveTexture(BindTextures.BoundTexture);
            SetInterpolationUniforms(m_programs.InterpolationWallClipShader.Program, renderInfo);
            GL.Disable(EnableCap.CullFace);
            m_worldDataManager.RenderCoverWalls();
            m_geometryRenderer.RenderWallClipPortals(renderInfo);
            GL.Enable(EnableCap.CullFace);
            m_programs.InterpolationWallClipShader.Program.Unbind();

            m_programs.InterpolationWallClipAlphaProgram.Program.Bind();
            SetInterpolationUniforms(m_programs.InterpolationWallClipAlphaProgram.Program, renderInfo);

            if (WorldStatic.Sector3D)
            {
                GL.CullFace(TriangleFace.Front);
                m_worldDataManager.RenderMiddle3D();
                GL.CullFace(TriangleFace.Back);
                m_worldDataManager.RenderMiddle3D();
            }
            
            m_worldDataManager.RenderTwoSidedMiddleWalls();
        }
        else
        {
            InterpolationShader program = m_downscaleVanillaBuffer ? 
                (WorldStatic.Sector3D ? m_programs.InterpolationPlaneClipAlphaProgram.Program : m_programs.InterpolationPlaneClipAlphaProgram.Program) : m_programs.InterpolationPlaneClipMrtProgram.Program;
            program.Bind();
            GL.ActiveTexture(BindTextures.BoundTexture);
            SetInterpolationUniforms(program, renderInfo);
            m_worldDataManager.RenderFlats();
        }

        if (m_renderStatic)
        {
            if (walls)
            {
                m_programs.StaticWallClipProgram.Program.Bind();
                GL.ActiveTexture(BindTextures.BoundTexture);
                SetStaticUniforms(m_programs.StaticWallClipProgram.Program, renderInfo);
                m_geometryRenderer.RenderStaticOneSidedCoverWalls();
                m_geometryRenderer.RenderStaticCoverWalls();
                GL.CullFace(TriangleFace.Front);
                m_geometryRenderer.RenderStaticCoverWalls();
                GL.CullFace(TriangleFace.Back);
                m_programs.StaticWallClipProgram.Program.Unbind();

                m_programs.StaticWallClipAlphaProgram.Program.Bind();
                SetStaticUniforms(m_programs.StaticWallClipAlphaProgram.Program, renderInfo);

                if (WorldStatic.Sector3D)
                {                    
                    GL.CullFace(TriangleFace.Front);
                    m_geometryRenderer.RenderStaticMiddle3D();
                    GL.CullFace(TriangleFace.Back);
                    m_geometryRenderer.RenderStaticMiddle3D();
                }
                
                m_geometryRenderer.RenderStaticTwoSidedWalls();
            }
            else
            {
                StaticShader program = m_downscaleVanillaBuffer ? 
                    (WorldStatic.Sector3D ? m_programs.StaticPlaneClipAlphaProgram.Program : m_programs.StaticPlaneClipProgram.Program) : m_programs.StaticPlaneClipMrtProgram.Program;
                program.Bind();
                GL.ActiveTexture(BindTextures.BoundTexture);
                program.VertexGapClampUV(false);
                SetStaticUniforms(program, renderInfo);
                m_geometryRenderer.RenderStaticGeometryFlats();
            }
        }

        PlaneClipFrameBuffer.UnbindFrameBuffer();
        framebuffer.Bind();
        planeClipFrameBuffer.BindPlaneTexture(walls ? BindTextures.WallClipTexture : BindTextures.PlaneClipTexture);
        ResetBlendEquations();
    }

    private bool HasAnyTransparentToRender() =>
        m_entityRenderer.HasDataToRenderByStyle(RenderDataStyle.Fuzzy) ||
        m_entityRenderer.HasOitAlphaToRender() ||
        m_entityRenderer.HasDirectBlendToRender() ||
        m_voxelRenderer.HasDataToRenderByStyle(RenderDataStyle.Fuzzy) ||
        m_voxelRenderer.HasOitAlphaToRender() ||
        m_voxelRenderer.HasDirectBlendToRender() ||
        (!m_vanillaRender && (m_modelRenderer.HasDataToRenderByStyle(RenderDataStyle.Fuzzy) ||
            m_modelRenderer.HasOitAlphaToRender() ||
            m_modelRenderer.HasDirectBlendToRender())) ||
        m_worldDataManager.HasAlphaToRender() ||
        (m_renderStatic && m_geometryRenderer.StaticRenderer.HasAlphaToRender());

    private void RenderTransparent(RenderInfo renderInfo, GLFramebuffer framebuffer)
    {
        var hasEntityFuzzData = m_entityRenderer.HasDataToRenderByStyle(RenderDataStyle.Fuzzy);
        var hasEntityOitAlpha = m_entityRenderer.HasOitAlphaToRender();
        var hasEntityDirectBlend = m_entityRenderer.HasDirectBlendToRender();
        var hasVoxelFuzzData = m_voxelRenderer.HasDataToRenderByStyle(RenderDataStyle.Fuzzy);
        var hasVoxelOitAlpha = m_voxelRenderer.HasOitAlphaToRender();
        var hasVoxelDirectBlend = m_voxelRenderer.HasDirectBlendToRender();
        var hasModelFuzzData = !m_vanillaRender && m_modelRenderer.HasDataToRenderByStyle(RenderDataStyle.Fuzzy);
        var hasModelOitAlpha = !m_vanillaRender && m_modelRenderer.HasOitAlphaToRender();
        var hasModelDirectBlend = !m_vanillaRender && m_modelRenderer.HasDirectBlendToRender();
        var hasDynamicAlphaGeometry = m_worldDataManager.HasAlphaToRender();
        var hasStaticAlphaGeometry = m_renderStatic && m_geometryRenderer.StaticRenderer.HasAlphaToRender();

        var hasAnyOit = hasEntityFuzzData || hasEntityOitAlpha || hasVoxelFuzzData || hasVoxelOitAlpha ||
            hasModelFuzzData || hasModelOitAlpha || hasDynamicAlphaGeometry || hasStaticAlphaGeometry;
        if (!hasAnyOit && !hasEntityDirectBlend && !hasVoxelDirectBlend && !hasModelDirectBlend)
            return;

        m_renderProfiler.WorldTransparent.Start();
        SetPolygonOffsetFloodFill();
        GL.DepthMask(false);

        if (hasAnyOit)
        {
            m_oitFrameBuffer.StartRender();

            if (hasEntityOitAlpha || hasEntityFuzzData)
                m_entityRenderer.RenderOitTransparentPass(renderInfo);

            if (hasVoxelOitAlpha || hasVoxelFuzzData)
                m_voxelRenderer.RenderOitTransparentPass(renderInfo);

            if (hasModelOitAlpha || hasModelFuzzData)
                m_modelRenderer.RenderOitTransparentPass(renderInfo);

            m_oitFrameBuffer.BindTextures(BindTextures.AccumTexture, BindTextures.AccumCountTexture, BindTextures.FuzzTexture, BindTextures.OpaqueTexture, framebuffer);

            if (hasEntityFuzzData || hasVoxelFuzzData || hasModelFuzzData)
            {
                if (m_postProcessingEffects)
                {
                    if (GLInfo.MemoryBarrierSupported)
                        GL.MemoryBarrier(MemoryBarrierFlags.FramebufferBarrierBit);

                    ResetBlendEquations();
                    framebuffer.Bind();
                    // Refract pixels in the opaque framebuffer
                    if (hasEntityFuzzData)
                        m_entityRenderer.RenderOitFuzzRefractionPass(renderInfo, false);
                    if (hasVoxelFuzzData)
                        m_voxelRenderer.RenderOitFuzzRefractionPass(renderInfo, false);
                    if (hasModelFuzzData)
                        m_modelRenderer.RenderOitFuzzRefractionPass(renderInfo, false);
                }

                OitFrameBuffer.SetBlendEquations();
                m_oitFrameBuffer.BindFrameBuffer();

                if (hasEntityFuzzData)
                    m_entityRenderer.RenderOitTransparentFuzzPass(renderInfo);
                if (hasVoxelFuzzData)
                    m_voxelRenderer.RenderOitTransparentFuzzPass(renderInfo);
                if (hasModelFuzzData)
                    m_modelRenderer.RenderOitTransparentFuzzPass(renderInfo);
            }

            if (hasDynamicAlphaGeometry)
            {
                m_programs.InterpolationTransparentProgram.Program.Bind();
                // Alpha walls are the exception to pixel gap correction. Only required for opaque walls.
                m_programs.InterpolationTransparentProgram.Program.VertexGapClampUV(false);
                SetInterpolationUniforms(m_programs.InterpolationTransparentProgram.Program, renderInfo);
                GL.ActiveTexture(BindTextures.BoundTexture);
                m_worldDataManager.RenderAllAlpha();

                if (m_worldDataManager.HasStyleToRender(RenderDataStyle.FogBarrier))
                {
                    m_programs.InterpolationTransparentProgram.Program.FogBarrier(true);
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    m_worldDataManager.Render(RenderDataStyle.FogBarrier);
                    GL.Disable(EnableCap.PolygonOffsetFill);
                }
            }

            if (hasStaticAlphaGeometry)
            {
                m_programs.StaticTransparentProgram.Program.Bind();
                m_programs.StaticTransparentProgram.Program.VertexGapClampUV(false);
                SetStaticUniforms(m_programs.StaticTransparentProgram.Program, renderInfo);
                GL.ActiveTexture(BindTextures.BoundTexture);
                m_geometryRenderer.StaticRenderer.RenderAllAlpha();

                if (m_geometryRenderer.StaticRenderer.HasStyleToRender(RenderDataStyle.FogBarrier))
                {
                    m_programs.StaticTransparentProgram.Program.FogBarrier(true);
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    m_geometryRenderer.StaticRenderer.Render(RenderDataStyle.FogBarrier);
                    GL.Disable(EnableCap.PolygonOffsetFill);
                }
            }

            ResetBlendEquations();
            framebuffer.Bind();

            if (hasEntityOitAlpha)
            {
                m_entityRenderer.StartRenderOitCompositePass(renderInfo);
                m_entityRenderer.Render(RenderDataStyle.Translucent);
            }

            if (hasVoxelOitAlpha)
            {
                SetBlendEquation(RenderDataStyle.Normal);
                m_voxelRenderer.StartRenderOitCompositePass(renderInfo);
                m_voxelRenderer.Render(RenderDataStyle.Translucent);
            }

            if (hasModelOitAlpha)
            {
                SetBlendEquation(RenderDataStyle.Normal);
                m_modelRenderer.StartRenderOitCompositePass(renderInfo);
                m_modelRenderer.Render(RenderDataStyle.Translucent);
            }

            SetBlendEquation(RenderDataStyle.Normal);

            if (hasDynamicAlphaGeometry)
            {
                m_programs.InterpolationCompositeProgram.Program.Bind();
                m_programs.InterpolationCompositeProgram.Program.VertexGapClampUV(false);
                SetInterpolationUniforms(m_programs.InterpolationCompositeProgram.Program, renderInfo);
                GL.ActiveTexture(BindTextures.BoundTexture);
                RenderCompositeStyles(m_worldDataManager);
                SetBlendEquation(RenderDataStyle.Normal);
            }

            if (hasStaticAlphaGeometry)
            {
                m_programs.StaticCompositeProgram.Program.Bind();
                m_programs.StaticCompositeProgram.Program.VertexGapClampUV(false);
                SetStaticUniforms(m_programs.StaticCompositeProgram.Program, renderInfo);
                GL.ActiveTexture(BindTextures.BoundTexture);
                RenderCompositeStyles(m_geometryRenderer.StaticRenderer);
                SetBlendEquation(RenderDataStyle.Normal);
            }

            if (hasEntityFuzzData)
                m_entityRenderer.RenderOitFuzzRefractionPass(renderInfo, true);

            if (hasVoxelFuzzData)
                m_voxelRenderer.RenderOitFuzzRefractionPass(renderInfo, true);

            if (hasModelFuzzData)
                m_modelRenderer.RenderOitFuzzRefractionPass(renderInfo, true);
        }

        // Additive, ColorAdd, and Subtract sprites/voxels/models bypass Weighted-Blended OIT and blend directly
        // onto the scene framebuffer with true hardware blend modes (order-independent, zero cross-style bleed).
        if (hasEntityDirectBlend || hasVoxelDirectBlend || hasModelDirectBlend)
        {
            if (!hasAnyOit)
            {
                ResetBlendEquations();
                framebuffer.Bind();
            }

            if (hasEntityDirectBlend)
                m_entityRenderer.RenderDirectBlendPass(renderInfo);

            if (hasVoxelDirectBlend)
                m_voxelRenderer.RenderDirectBlendPass(renderInfo);

            if (hasModelDirectBlend)
                m_modelRenderer.RenderDirectBlendPass(renderInfo);

            ResetBlendEquations();
        }

        GL.DepthMask(true);
        m_renderProfiler.WorldTransparent.Stop();
    }

    private void RenderCompositeStyles(IStyleRenderer styleRenderer)
    {
        styleRenderer.Render(RenderDataStyle.Translucent);

        if (styleRenderer.HasStyleToRender(RenderDataStyle.FogBarrier))
        {
            m_programs.StaticCompositeProgram.Program.FogBarrier(true);
            GL.Enable(EnableCap.PolygonOffsetFill);
            styleRenderer.Render(RenderDataStyle.FogBarrier);
            GL.Disable(EnableCap.PolygonOffsetFill);
        }

        if (styleRenderer.HasStyleToRender(RenderDataStyle.Add))
        {
            SetBlendEquation(RenderDataStyle.Add);
            styleRenderer.Render(RenderDataStyle.Add);
        }

        if (styleRenderer.HasStyleToRender(RenderDataStyle.ColorAdd))
        {
            SetBlendEquation(RenderDataStyle.ColorAdd);
            styleRenderer.Render(RenderDataStyle.ColorAdd);
        }
    }

    public static void SetBlendEquation(RenderDataStyle style)
    {
        switch (style)
        {
            case RenderDataStyle.Add:
                GL.BlendEquation(BlendEquationMode.FuncAdd);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
                break;
            case RenderDataStyle.ColorAdd:
                GL.BlendEquation(BlendEquationMode.FuncAdd);
                GL.BlendFunc(BlendingFactor.SrcColor, BlendingFactor.One);
                break;
            case RenderDataStyle.Subtract:
                GL.BlendEquation(BlendEquationMode.FuncReverseSubtract);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
                break;
            default:
                GL.BlendEquation(BlendEquationMode.FuncAdd);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                break;
        }
    }

    public static void ResetBlendEquations()
    {
        GL.BlendEquation(BlendEquationMode.FuncAdd);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
    }

    private void RenderTwoSidedMiddleWalls(RenderInfo renderInfo)
    {
        m_programs.InterpolationProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        m_programs.InterpolationProgram.Program.VertexGapClampUV(m_pixelGapCorrection);
        m_worldDataManager.RenderTwoSidedMiddleWalls();

        if (WorldStatic.Sector3D)
            m_worldDataManager.RenderMiddle3D();

        if (m_renderStatic)
        {
            m_programs.StaticProgram.Program.Bind();
            GL.ActiveTexture(BindTextures.BoundTexture);
            SetStaticUniforms(m_programs.StaticProgram.Program, renderInfo);
            m_programs.StaticProgram.Program.VertexGapClampUV(m_pixelGapCorrection);
            m_geometryRenderer.RenderStaticTwoSidedWalls();

            if (WorldStatic.Sector3D)
                m_geometryRenderer.RenderStaticMiddle3D();
        }
    }

    public override void ResetInterpolation(IWorld world)
    {
        m_entityRenderer.ResetInterpolation(world);
        m_voxelRenderer.ResetInterpolation();
        m_modelRenderer.ResetInterpolation();
    }

    public static void SetOccludePosition(in Vec3D position, double angleRadians, double pitchRadians, 
        ref bool occlude, ref Vec2D occludeViewPos)
    {
        // This is a hack until frustum culling exists.
        // Push the position back to stop occluding things that are straight up/down
        if (Math.Abs(pitchRadians) > MathHelper.QuarterPi)
        {
            occlude = false;
            return;
        }

        occlude = true;
        Vec2D unit = Vec2D.UnitCircle(angleRadians + MathHelper.Pi);
        occludeViewPos = position.XY + (unit * 32);
    }

    private void Clear(IWorld world, RenderInfo renderInfo, bool renderTickChange)
    {
        m_geometryRenderer.Clear(renderInfo.TickFraction, renderTickChange);
        m_primitiveRenderer.Clear();

        if (renderTickChange)
        {
            m_entityRenderer.Clear(world);
            double defaultFovY = MathHelper.ToRadians(Math.Clamp(renderInfo.Config.FieldOfView.Value - 26.8, 10.0, 150.0));
            var fovInfo = Renderer.GetFieldOfViewInfo(renderInfo);
            double zoomFactor = Math.Clamp(Math.Tan(defaultFovY * 0.5) / Math.Max(0.01, Math.Tan(fovInfo.FovY * 0.5)), 1.0, 6.0);
            m_voxelRenderer.Clear(renderInfo.Viewport.Width, zoomFactor, world.EffectiveSmoothRotationDistanceSquared, world.Gametick);
            m_modelRenderer.Clear();
            m_worldDataManager.Clear();
        }
    }

    private void PopulatePrimitives(IWorld world, RenderInfo renderInfo)
    {
        var node = world.Player.Tracers.Tracers.First;
        while (node != null)
        {
            var info = node.Value;
            int ticks = info.Ticks <= 0 ? 0 : world.Gametick - info.Gametick;
            if (ticks > info.Ticks)
            {
                var removeNode = node;
                node = node.Next;
                world.Player.Tracers.Tracers.Remove(removeNode);
                continue;
            }
        
            float alpha = ticks == 0 ? 1 : (info.Ticks - ticks) / (float)ticks;
            for (var i = 0; i < info.Segs.Count; i++)
            {
                Seg3D tracer = info.Segs[i];
                AddSeg(tracer, node.Value.Color, alpha, info.Type);
            }

            node = node.Next;
        }

        if (world.Particles.HasUntexturedParticles)
        {
            var particles = world.Particles.ActiveParticles;
            float yaw = renderInfo.Camera.YawRadians;
            float pitch = renderInfo.Camera.PitchRadians;
            float cosYaw = MathF.Cos(yaw);
            float sinYaw = MathF.Sin(yaw);
            float cosPitch = MathF.Cos(pitch);
            float sinPitch = MathF.Sin(pitch);
            // Camera right vector (perpendicular to horizontal view direction in Doom XY plane)
            Vec3F camRight = new(sinYaw, -cosYaw, 0f);
            // Camera up vector (orthogonal to view forward and camRight)
            Vec3F camUp = new(-cosYaw * sinPitch, -sinYaw * sinPitch, cosPitch);
            float frac = renderInfo.TickFraction;
            bool hasOcclude = m_occlude;
            Vec2D occludePos = m_occludeViewPos;
            double viewDirX = cosYaw;
            double viewDirY = sinYaw;
            Vec2D viewPos = renderInfo.Camera.PositionInterpolated.XY.Double;
            double maxDistSq = renderInfo.Uniforms.MaxDistance * renderInfo.Uniforms.MaxDistance;

            for (int i = 0; i < particles.Length; i++)
            {
                ref readonly var p = ref particles[i];
                if (!string.IsNullOrEmpty(p.TextureName))
                    continue;
                if (hasOcclude && (p.Position.X - occludePos.X) * viewDirX + (p.Position.Y - occludePos.Y) * viewDirY < 0.0)
                    continue;
                double pdx = p.Position.X - viewPos.X;
                double pdy = p.Position.Y - viewPos.Y;
                if (pdx * pdx + pdy * pdy > maxDistSq)
                    continue;
                float half = MathF.Max(0.25f, p.Size * 0.5f);
                Vec3F pos = p.PrevPosition + (p.Position - p.PrevPosition) * frac;
                m_primitiveRenderer.AddParticleQuad(pos, camRight * half, camUp * half, p.Color, p.Alpha);
            }
        }
    }

    void AddSeg(Seg3D segment, Vec3F color, float alpha, PrimitiveRenderType type)
    {
        Seg3F seg = (segment.Start.Float, segment.End.Float);
        m_primitiveRenderer.AddSegment(seg, color, alpha, type);
    }

    private bool IsParallaxEnabled()
    {
        if (!m_config.Render.ParallaxMapping)
            return false;

        var gldefs = m_archiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasParallaxMaterials)
            return false;

        var toggleCanvas = gldefs.ParallaxToggleCanvasPath;
        if (toggleCanvas != null &&
            m_previousWorld?.ZScriptRuntime is { } zscript &&
            zscript.TryGetCanvasClearRedChannel(toggleCanvas, out byte red))
        {
            return red > 0;
        }

        return true;
    }

    private void SetInterpolationUniforms(InterpolationShader program, RenderInfo renderInfo)
    {
        program.Bind();
        program.BoundTexture(BindTextures.BoundTexture);
        program.SectorLightTexture(BindTextures.SectorLight);
        program.ColormapTexture(BindTextures.Colormap);
        program.SectorColormapTexture(BindTextures.SectorColormap);
        program.SectorFogTexture(BindTextures.SectorFog);
        program.BrightmapTexture(BindTextures.BrightmapTexture);
        program.HeightmapTexture(BindTextures.HeightmapTexture);
        program.UseParallax(IsParallaxEnabled());
        program.WorldViewPos(renderInfo.Camera.PositionInterpolated);
        program.PlaneClipTexture(BindTextures.PlaneClipTexture);
        program.WallClipTexture(BindTextures.WallClipTexture);
        program.HasInvulnerability(renderInfo.Uniforms.DrawInvulnerability);
        program.PowerupColormap(renderInfo.Uniforms.PowerupColormap);
        program.Mvp(renderInfo.Uniforms.Mvp);
        program.MvpNoPitch(renderInfo.Uniforms.MvpNoPitch);
        program.TimeFrac(renderInfo.TickFraction);
        program.LightLevelMix(renderInfo.Uniforms.Mix);
        program.ExtraLight(renderInfo.Uniforms.ExtraLightOrColorMapIndex);
        program.Spotlight(renderInfo.Uniforms.Spotlight);
        program.DynamicPointLights(renderInfo.Uniforms.DynamicPointLights);
        program.DistanceOffset(renderInfo.Uniforms.DistanceOffset);
        program.ColorMix(renderInfo.Uniforms.ColorMix.Global);
        program.PaletteIndex((int)renderInfo.Uniforms.PaletteIndex);
        program.ColorMapIndex(renderInfo.Uniforms.ColorMapUniforms.GlobalIndex);
        program.LightMode(renderInfo.Uniforms.LightMode);
        program.GammaCorrection(renderInfo.Uniforms.GammaCorrection);
        program.UseBrightmaps(renderInfo.Uniforms.UseBrightmaps);
        program.UseSectorFog(renderInfo.Uniforms.SectorFogIndex);
        program.SetSpriteClipDownScaleAmount(renderInfo.Uniforms.DownScaleAmount);
        program.ScreenBounds((renderInfo.Viewport.Width - 1, renderInfo.Viewport.Height - 1));
        program.CheckPlaneClip(false);
        program.FogBarrier(false);

        if (program is InterpolationCompositeShader)
        {
            program.AccumTexture(BindTextures.AccumTexture);
            program.AccumCountTexture(BindTextures.AccumCountTexture);
        }

        if (program is InterpolationTransparentShader || program is InterpolationCompositeShader)
            program.CheckPlaneClip(m_vanillaRender);
    }

    private void SetStaticUniforms(StaticShader program, RenderInfo renderInfo)
    {
        program.BoundTexture(BindTextures.BoundTexture);
        program.SectorLightTexture(BindTextures.SectorLight);
        program.ColormapTexture(BindTextures.Colormap);
        program.SectorColormapTexture(BindTextures.SectorColormap);
        program.SectorFogTexture(BindTextures.SectorFog);
        program.BrightmapTexture(BindTextures.BrightmapTexture);
        program.HeightmapTexture(BindTextures.HeightmapTexture);
        program.UseParallax(IsParallaxEnabled());
        program.WorldViewPos(renderInfo.Camera.PositionInterpolated);
        program.PlaneClipTexture(BindTextures.PlaneClipTexture);
        program.WallClipTexture(BindTextures.WallClipTexture);
        program.HasInvulnerability(renderInfo.Uniforms.DrawInvulnerability);
        program.PowerupColormap(renderInfo.Uniforms.PowerupColormap);
        program.Mvp(renderInfo.Uniforms.Mvp);
        program.MvpNoPitch(renderInfo.Uniforms.MvpNoPitch);
        program.LightLevelMix(renderInfo.Uniforms.Mix);
        program.ExtraLight(renderInfo.Uniforms.ExtraLightOrColorMapIndex);
        program.Spotlight(renderInfo.Uniforms.Spotlight);
        program.DynamicPointLights(renderInfo.Uniforms.DynamicPointLights);
        program.DistanceOffset(renderInfo.Uniforms.DistanceOffset);
        program.ColorMix(renderInfo.Uniforms.ColorMix.Global);
        program.PaletteIndex((int)renderInfo.Uniforms.PaletteIndex);
        program.ColorMapIndex(renderInfo.Uniforms.ColorMapUniforms.GlobalIndex);
        program.LightMode(renderInfo.Uniforms.LightMode);
        program.GammaCorrection(renderInfo.Uniforms.GammaCorrection);
        program.UseBrightmaps(renderInfo.Uniforms.UseBrightmaps);
        program.UseSectorFog(renderInfo.Uniforms.SectorFogIndex);
        program.SetSpriteClipDownScaleAmount(renderInfo.Uniforms.DownScaleAmount);
        program.ScreenBounds((renderInfo.Viewport.Width - 1, renderInfo.Viewport.Height - 1));
        program.CheckPlaneClip(false);
        program.FogBarrier(false);

        if (program is StaticCompositeShader)
        {
            program.AccumTexture(BindTextures.AccumTexture);
            program.AccumCountTexture(BindTextures.AccumCountTexture);            
        }

        if (program is StaticCompositeShader || program is StaticTransparentShader)
            program.CheckPlaneClip(m_vanillaRender);
    }

    private void ReleaseUnmanagedResources()
    {
        m_previousWorld?.OnResetInterpolation -= World_OnResetInterpolation;
        m_geometryRenderer.Dispose();
        m_worldDataManager.Dispose();
        m_primitiveRenderer.Dispose();
        m_entityRenderer.Dispose();
        m_voxelRenderer.Dispose();
        m_modelRenderer.Dispose();
        m_decalRenderer.Dispose();
        m_programs.Dispose();
        m_planeClipFrameBuffer?.Dispose();
        m_wallClipFrameBuffer?.Dispose();
    }
}
