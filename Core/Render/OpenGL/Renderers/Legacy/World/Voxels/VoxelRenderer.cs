using System;
using System.Collections.Generic;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World.Data;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Render.OpenGL.Renderers.Legacy.World.Geometry.Static;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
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
    private const int StyleCount = 5; // Normal, Translucent, Add, ColorAdd, Fuzzy

    private readonly struct VisibleVoxelEntity
    {
        public readonly Entity Entity;
        public readonly VoxelDefinition Def;
        public readonly RenderDataStyle Style;
        public readonly float SurfaceOptions;
        public readonly float RenderOptions;

        public VisibleVoxelEntity(Entity entity, VoxelDefinition def, RenderDataStyle style, float surfaceOptions, float renderOptions)
        {
            Entity = entity;
            Def = def;
            Style = style;
            SurfaceOptions = surfaceOptions;
            RenderOptions = renderOptions;
        }
    }

    private sealed class MeshStyleBatch
    {
        public readonly DynamicArray<VoxelInstanceVertex> NormalWinding = new(32);
        public readonly DynamicArray<VoxelInstanceVertex> FlippedWinding = new(8);

        public bool HasAny => NormalWinding.Length > 0 || FlippedWinding.Length > 0;

        public void Clear()
        {
            NormalWinding.Clear();
            FlippedWinding.Clear();
        }
    }

    private readonly IConfig m_config;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly RenderProfiler m_renderProfiler;
    private readonly WorldRenderPrograms m_programs;

    private GLVoxelMesh?[] m_meshes = [];
    private readonly Dictionary<KvxVoxelData, GLVoxelMesh> m_meshesByData = new(ReferenceEqualityComparer.Instance);
    private MeshStyleBatch?[,] m_batches = new MeshStyleBatch?[0, StyleCount];
    private readonly List<int>[] m_activeMeshesByStyle = new List<int>[StyleCount];
    private readonly List<VisibleVoxelEntity> m_visibleEntities = new(128);

    private bool m_renderVoxels;
    private bool m_spriteAlpha;
    private bool m_hasOpaque;
    private bool m_hasFuzz;
    private bool m_hasAlpha;
    private bool m_voxelsPreloaded;
    private readonly bool[] m_hasStyle = new bool[StyleCount];
    private bool m_loggedFirstDraw;
    private bool m_disposed;

    public bool HasOpaque => m_hasOpaque;
    public bool HasAnyVisible => m_visibleEntities.Count > 0;

    internal VoxelRenderer(IConfig config, ArchiveCollection archiveCollection, RenderProfiler renderProfiler, WorldRenderPrograms programs)
    {
        m_config = config;
        m_archiveCollection = archiveCollection;
        m_renderProfiler = renderProfiler;
        m_programs = programs;

        for (int i = 0; i < StyleCount; i++)
            m_activeMeshesByStyle[i] = new List<int>(32);

        m_renderVoxels = config.Render.Voxels;
        m_spriteAlpha = config.Render.SpriteTransparency;
    }

    public void Clear()
    {
        m_visibleEntities.Clear();
        ClearBatches();
        m_renderVoxels = m_config.Render.Voxels;
        m_spriteAlpha = m_config.Render.SpriteTransparency;
    }

    public void ResetInterpolation() => Clear();

    public bool HasDataToRenderByStyle(RenderDataStyle style) =>
        (uint)StyleToSlot(style) < StyleCount && m_hasStyle[StyleToSlot(style)];

    public override bool HasStyleToRender(RenderDataStyle style) => HasDataToRenderByStyle(style);

    public new bool HasAlphaToRender() => m_hasAlpha;

    public void PreloadAllMeshes()
    {
        if (m_voxelsPreloaded || !m_config.Render.Voxels || !m_archiveCollection.Voxels.HasAnyVoxels)
            return;

        m_voxelsPreloaded = true;
        var voxels = m_archiveCollection.Voxels.Voxels;
        EnsureCapacity(voxels.Count);
        for (int i = 0; i < voxels.Count; i++)
        {
            var def = voxels[i];
            if (m_archiveCollection.Voxels.IsActiveVoxel(def))
                GetOrCreateMesh(def);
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
            mesh = GLVoxelMesh.Create(def, m_archiveCollection.Palette, m_archiveCollection.PaletteColorLookup);
            m_meshesByData[def.Data] = mesh;
        }

        m_meshes[id] = mesh;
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
        m_visibleEntities.Add(new VisibleVoxelEntity(entity, voxelDef, dataStyle, surfaceOptions, renderOptions));
        return true;
    }

    /// <summary>
    /// Updates per-instance orientation matrices using the live frame tickFraction so spinning pickups
    /// and RF_INTERPOLATEANGLES actors render smoothly at unlimited monitor refresh rates.
    /// </summary>
    public void PrepareFrame(IWorld world, RenderInfo renderInfo)
    {
        ClearBatches();
        if (m_visibleEntities.Count == 0)
            return;

        EnsureCapacity(m_archiveCollection.Voxels.Voxels.Count);
        int gametick = world.Gametick;
        double tickFrac = renderInfo.TickFraction;
        bool paused = world.DrawPause;

        for (int i = 0; i < m_visibleEntities.Count; i++)
        {
            var item = m_visibleEntities[i];
            var entity = item.Entity;
            if (entity.IsDisposed)
                continue;

            int voxelId = item.Def.VoxelId;
            if ((uint)voxelId >= (uint)m_meshes.Length || m_meshes[voxelId] == null)
                GetOrCreateMesh(item.Def);

            var xform = VoxelTransform.Compute(entity, item.Def, gametick, tickFrac, paused);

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
            var batch = m_batches[voxelId, slot];
            if (batch == null)
            {
                batch = new MeshStyleBatch();
                m_batches[voxelId, slot] = batch;
            }

            if (!batch.HasAny)
                m_activeMeshesByStyle[slot].Add(voxelId);

            if (xform.NegativeDeterminant)
                batch.FlippedWinding.Add(inst);
            else
                batch.NormalWinding.Add(inst);

            m_hasStyle[slot] = true;
            if (item.Style == RenderDataStyle.Normal)
                m_hasOpaque = true;
            else if (item.Style == RenderDataStyle.Fuzzy)
                m_hasFuzz = true;
            else
                m_hasAlpha = true;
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
        if (!m_hasAlpha && !m_hasFuzz)
            return;

        m_programs.VoxelTransparentProgram.Program.Bind();
        m_programs.VoxelTransparentProgram.Program.RenderFuzz(false);
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.VoxelTransparentProgram.Program, renderInfo);
        RenderStyleBatches(RenderDataStyle.Translucent);
        RenderStyleBatches(RenderDataStyle.Add);
        RenderStyleBatches(RenderDataStyle.Fuzzy);
        m_programs.VoxelTransparentProgram.Program.ColorClamp(0.9f);
        RenderStyleBatches(RenderDataStyle.ColorAdd);
        m_programs.VoxelTransparentProgram.Program.Unbind();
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
        if (activeIds.Count == 0)
            return;

        GL.Enable(EnableCap.CullFace);
        GL.CullFace(TriangleFace.Back);

        for (int i = 0; i < activeIds.Count; i++)
        {
            int id = activeIds[i];
            var mesh = m_meshes[id];
            var batch = m_batches[id, slot];
            if (mesh == null || batch == null || !batch.HasAny)
                continue;

            mesh.BindPaletteTexture();

            if (batch.NormalWinding.Length > 0)
            {
                mesh.DrawInstances(batch.NormalWinding.Data.AsSpan(0, batch.NormalWinding.Length));
                m_renderProfiler.DrawCounts.Sprites++;
            }

            if (batch.FlippedWinding.Length > 0)
            {
                GL.CullFace(TriangleFace.Front);
                mesh.DrawInstances(batch.FlippedWinding.Data.AsSpan(0, batch.FlippedWinding.Length));
                GL.CullFace(TriangleFace.Back);
                m_renderProfiler.DrawCounts.Sprites++;
            }
        }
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

    private void ClearBatches()
    {
        m_hasOpaque = false;
        m_hasFuzz = false;
        m_hasAlpha = false;
        for (int s = 0; s < StyleCount; s++)
        {
            m_hasStyle[s] = false;
            var active = m_activeMeshesByStyle[s];
            for (int i = 0; i < active.Count; i++)
                m_batches[active[i], s]?.Clear();
            active.Clear();
        }
    }

    private void EnsureCapacity(int required)
    {
        if (required <= m_meshes.Length)
            return;

        int newLen = Math.Max(required, Math.Max(16, m_meshes.Length * 2));
        Array.Resize(ref m_meshes, newLen);

        var newBatches = new MeshStyleBatch?[newLen, StyleCount];
        int oldRows = m_batches.GetLength(0);
        for (int r = 0; r < oldRows; r++)
            for (int c = 0; c < StyleCount; c++)
                newBatches[r, c] = m_batches[r, c];
        m_batches = newBatches;
    }

    private static RenderDataStyle ToRenderDataStyle(RenderStyle style) => style switch
    {
        RenderStyle.Translucent => RenderDataStyle.Translucent,
        RenderStyle.Add => RenderDataStyle.Add,
        RenderStyle.ColorAdd => RenderDataStyle.ColorAdd,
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
        m_visibleEntities.Clear();
        m_disposed = true;
        GC.SuppressFinalize(this);
    }
}
