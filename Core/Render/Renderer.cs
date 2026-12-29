using GlmSharp;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Geometry;
using Helion.Graphics.Palettes;
using Helion.Layer.Worlds.StatusBar;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL;
using Helion.Render.OpenGL.Commands;
using Helion.Render.OpenGL.Commands.Types;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Framebuffer;
using Helion.Render.OpenGL.Renderers;
using Helion.Render.OpenGL.Renderers.Legacy;
using Helion.Render.OpenGL.Renderers.Legacy.Hud;
using Helion.Render.OpenGL.Renderers.Legacy.World;
using Helion.Render.OpenGL.Renderers.Legacy.World.Automap;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Texture;
using Helion.Render.OpenGL.Texture.Legacy;
using Helion.Render.OpenGL.Util;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Zdoom;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Profiling;
using Helion.Util.Profiling.Timers;
using Helion.Util.Timing;
using Helion.Window;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Geometry.Sectors;
using Helion.ZScript.Runtime;
using NLog;
using OpenTK.Graphics.OpenGL;
using System;
using static Helion.Util.Assertion.Assert;

namespace Helion.Render;

public record struct FieldOfViewInfo(float Width, float Height, float FovY);

public partial class Renderer : IProfilerRenderCounts, IDisposable
{
    public const float ZNearMin = 0.2f;
    public const float ZNearMax = 7.9f;
    public const float ZFar = 65536;
    public const float ReversedZNear = 0.01f;

    public readonly LegacyGLTextureManager Textures;
    public readonly StatusBarRenderer StatusBarRenderer;
    public Dimension RenderDimension => UseVirtualResolution ? m_config.Window.Virtual.Dimension : Window.ClientDimension;
    public IImageDrawInfoProvider DrawInfo => Textures.ImageDrawInfoProvider;

    public static readonly Color OffBlackBackground = (16, 16, 16);
    public static readonly Color BlackBackground = (0, 0, 0);
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private static bool InfoPrinted;

    public readonly IWindow Window;
    public readonly GLSurface Default;
    public readonly RenderProfiler RenderProfiler;
    public DrawCounts LastDrawCounts;
    public DrawCounts LastVertexCounts;
    private GLFramebuffer m_mainFramebuffer;
    private GLFramebuffer? m_virtualFramebuffer;
    private GLFramebuffer m_worldFramebuffer;

    private readonly GLFramebuffer m_screenshotFramebuffer;
    internal readonly IConfig m_config;
    internal readonly FpsTracker m_fpsTracker;
    internal readonly ArchiveCollection m_archiveCollection;
    private readonly WorldRenderer m_worldRenderer;
    private readonly HudRenderer m_hudRenderer;
    private readonly RenderInfo m_renderInfo = new();
    private readonly FramebufferRenderer m_framebufferRenderer = new();
    private readonly CustomPostProcessRenderer m_customPostProcessRenderer;
    private readonly LegacyAutomapRenderer m_automapRenderer;
    private readonly TransitionRenderer m_transitionRenderer;
    private readonly RenderPrograms m_renderPrograms;
    private readonly Image m_framebufferImage = new([], (0, 0), ImageType.Rgba, (0, 0), Resources.ResourceNamespace.Global);
    private readonly bool m_vanillaRender;
    private readonly Action m_hudDrawImagesAction;
    private uint[] m_imageRowFlip = [];
    private int m_blackColorMapIndex;

    private IWorld? m_world;
    private Rectangle m_viewport = new(0, 0, 800, 600);
    private uint[] m_frameBufferPixelData = [];
    private bool m_disposed;
    private bool m_useVirtualBuffer;
    private bool m_mainOffscreen;
    private bool m_hdrPipelineActive;
    private bool m_renderedWorldThisFrame;
    private DrawWorldCommand m_lastDrawWorldCmd;
    private TextureMinFilter m_virtualMinFilter;
    private TextureMagFilter m_virtualMagFilter;

    private bool UseVirtualResolution => (m_config.Window.Virtual.Enable && m_config.Window.Virtual.Dimension.Value.HasPositiveArea);
    private bool UseOffscreenMainFramebuffer => Window.PresentationSurface?.IsActive == true;
    private bool IsHdrPipelineActive => Window.PresentationSurface?.IsHdrActive == true;

    public Renderer(IWindow window, IConfig config, ArchiveCollection archiveCollection, FpsTracker fpsTracker, Profiler profiler)
    {
        GLTexture.RegisterGlThread();
        Window = window;
        RenderProfiler = profiler.Render;
        StatusBarRenderer = new(archiveCollection);
        m_config = config;
        m_archiveCollection = archiveCollection;
        m_fpsTracker = fpsTracker;
        m_hudDrawImagesAction = DrawHudImagesAction;

        SetGLDebugger();
        SetShaderVars();

        m_renderPrograms = new();

        Textures = new LegacyGLTextureManager(config, archiveCollection);
        m_worldRenderer = new LegacyWorldRenderer(config, archiveCollection, Textures, m_renderPrograms.WorldRenderPrograms, RenderProfiler);
        m_hudRenderer = new LegacyHudRenderer(config, Textures, m_renderPrograms.HudProgram, RenderProfiler);
        m_automapRenderer = new LegacyAutomapRenderer(archiveCollection, profiler.Automap);
        m_customPostProcessRenderer = new CustomPostProcessRenderer(archiveCollection);
        m_transitionRenderer = new TransitionRenderer(window);
        Default = new(window, this, profiler);
        m_useVirtualBuffer = ShouldUseVirtualBuffer();
        m_mainOffscreen = UseOffscreenMainFramebuffer;
        m_hdrPipelineActive = IsHdrPipelineActive;
        m_mainFramebuffer = GenerateMainFramebuffer();
        m_virtualFramebuffer = GenerateVirtualFramebuffer();
        m_worldFramebuffer = (m_useVirtualBuffer && m_virtualFramebuffer != null) ? m_virtualFramebuffer : m_mainFramebuffer;
        // Temporary frame buffer for smaller save game screenshots. Significantly faster than pulling the full sized pixel buffer and downsizing using image sharp.
        m_screenshotFramebuffer = new("Screenshot", (Constants.ScreenshotSaveWidth, Constants.ScreenshotSaveHeight), 1);

        m_config.Render.PixelGapCorrection.OnChanged += PixelGapCorrection_OnChanged;

        m_vanillaRender = m_config.Render.VanillaRender;

        SetPixelGapCorrection(m_config.Render.PixelGapCorrection.Value);

        PrintGLInfo();
        SetGLStates();
    }

    public void RecreateRenderPrograms()
    {
        m_renderPrograms.RecreateHud();
        m_renderPrograms.RecreateWorld();
    }

    private mat4 CalculateVirtualMvp(GLFramebuffer buffer, Dimension bufferDimension)
    {
        // If stretching or dimensions match then it's always Identity.
        if (bufferDimension == Window.ClientDimension || m_config.Window.Virtual.Stretch)
            return mat4.Identity;

        // We already draw to the unit plane, which means instead of doing a bunch
        // of orthographic stuff, we can instead scale the X axis to add black bars
        // depending on whether we want stretched or widescreen.

        // How much we stretch depends on the window resolution, and the virtual
        // dimension's resolution. Also don't let it be larger than the NDC box.
        // Since our vertices are in NDC coordinates, 1.0 is the max we can go.
        var windowDim = Window.ClientDimension;
        var textureDim = buffer.ColorAttachment0.Dimension;
        var scaleX = Math.Min(textureDim.AspectRatio / windowDim.AspectRatio, 1.0f);

        return mat4.Scale(scaleX, 1.0f, 1.0f);
    }

    private void UpdateVirtualTextureFilter(GLFramebuffer buffer)
    {
        if (m_virtualFramebuffer == null)
            return;

        CalculateBufferTextureFilter(m_virtualFramebuffer, m_config.Window.Virtual.Filter, out var magFilter, out var minFilter);
        if (magFilter == m_virtualMagFilter && minFilter == m_virtualMinFilter)
            return;

        m_virtualMagFilter = magFilter;
        m_virtualMinFilter = minFilter;

        buffer.ColorAttachment0.Bind();
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)magFilter);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)minFilter);
    }

    private void CalculateBufferTextureFilter(GLFramebuffer buffer, VirtualDrawFilter filter, out TextureMagFilter magFilter, out TextureMinFilter minFilter)
    {
        buffer.ColorAttachment0.Bind();
        var isDimensionMatch = buffer.Dimension == Window.ClientDimension;
        var filterNearest = (
            isDimensionMatch
            || filter == VirtualDrawFilter.Nearest
            || (filter == VirtualDrawFilter.Auto && m_config.Render.Filter.Texture == FilterType.Nearest)
        );
        magFilter = (filterNearest ? TextureMagFilter.Nearest : TextureMagFilter.Linear);
        minFilter = (filterNearest ? TextureMinFilter.Nearest : TextureMinFilter.Linear);
    }

    private void PixelGapCorrection_OnChanged(object? sender, bool e) => SetPixelGapCorrection(e);
    private static void SetPixelGapCorrection(bool set)
    {
        if (set)
        {
            WorldStatic.LineVertexGapTopZ = Constants.VertexGapPush;
            WorldStatic.LineVertexGapBottomZ = Constants.VertexGapPush;
            WorldStatic.LineVertexGap = Constants.VertexGapPush;
            WorldStatic.LineVertexOffset = -(float)Constants.VertexGapPush;
            WorldStatic.CoverWallOffset = -(float)Constants.VertexGapPush * 2;
        }
        else
        {
            WorldStatic.LineVertexGapTopZ = 0;
            WorldStatic.LineVertexGapBottomZ = 0;
            WorldStatic.LineVertexGap = 0;
            WorldStatic.LineVertexOffset = 0;
            WorldStatic.CoverWallOffset = 0;
        }
    }

    private GLFramebuffer GenerateMainFramebuffer()
    {
        bool offscreenMain = UseOffscreenMainFramebuffer;
        PixelInternalFormat colorFormat = IsHdrPipelineActive
            ? PixelInternalFormat.Rgba16f
            : (offscreenMain ? PixelInternalFormat.Rgba8 : PixelInternalFormat.Rgb);
        // Depth attachment only required if not using the virtual buffer. This only happens with render.postprocessingeffects = 0.
        return new("Main", Window.ClientDimension, 1,
            ShouldUseVirtualBuffer() ? GLFrameBufferOptions.None : GLFrameBufferOptions.DepthStencilAttachment,
            mainBackBuffer: !offscreenMain,
            colorFormat: colorFormat);
    }

    private GLFramebuffer? GenerateVirtualFramebuffer()
    {
        if (!ShouldUseVirtualBuffer())
            return null;

        PixelInternalFormat colorFormat = IsHdrPipelineActive ? PixelInternalFormat.Rgba16f : PixelInternalFormat.Rgb;
        return new("Virtual", RenderDimension, 1, GLFrameBufferOptions.DepthStencilAttachment, colorFormat: colorFormat);
    }

    private bool ShouldUseVirtualBuffer()
    {
        // Keep the 3D world separated from HUD/Menus in HDR so world highlight expansion never over-brightens UI.
        if (IsHdrPipelineActive)
            return true;

        var useVirtual = m_config.Window.Virtual.Enable && m_config.Window.Virtual.Dimension != Window.ClientDimension;
        if (useVirtual)
            return true;

        // Requires FBO to sample pixels from the color attachment. Direct write to backbuffer can't be used.
        if (m_config.Render.PostProcessingEffects.Value)
            return true;

        // GLDEFS HardwareShader PostProcess passes sample the world color attachment before HUD draw.
        if (m_archiveCollection.Definitions.GldefsDefinition.HasPostProcessShaders)
            return true;

        // This value is cached since it doesn't take affect until a new world is loaded.
        if (!m_vanillaRender)
            return false;

        // Software sprite clipping emulate requires an FBO for MRT rendering and cannot use the backbuffer directly.
        return m_config.Render.DownScaleVanillaRenderSampleBuffer.Value <= 1;
    }

    private Dimension GetVirtualDimension()
    {
        var useVirtual = m_config.Window.Virtual.Enable && m_config.Window.Virtual.Dimension != Window.ClientDimension;
        if (useVirtual)
            return m_config.Window.Virtual.Dimension;

        return Window.ClientDimension;
    }

    public unsafe void UploadColorMap()
    {
        if (!(ShaderVars.PaletteColorMode || ShaderVars.EmulateInvulnerabilityColorMap) || m_colorMapBuffer != null)
            return;

        var colorMapData = ColorMapBuffer.CreateRgba(m_archiveCollection.Palette, m_archiveCollection.Definitions.Colormaps);
        m_colorMapBuffer = new("Colormap buffer", colorMapData, SizedInternalFormat.Rgba32f, GLInfo.MapPersistentBitSupported);

        if (m_archiveCollection.Definitions.Colormaps.Count > 0)
        {
            var indices = m_archiveCollection.Definitions.Colormaps[0].IndexLayer(0);
            var nearestBlack = m_archiveCollection.PaletteColorLookup.GetIndex(Color.Black);
            for (int i = 0; i < indices.Length; i++)
            {
                if (indices[i] == nearestBlack)
                    m_blackColorMapIndex = i;
            }
        }

        m_colorMapBuffer.Map(data =>
        {
            float* destBuffer = (float*)data.ToPointer();
            fixed (float* colorMapBuffer = &colorMapData[0])
            {
                int length = sizeof(float) * colorMapData.Length;
                System.Buffer.MemoryCopy(colorMapBuffer, destBuffer, length, length);
            };
        });
    }

    private void SetShaderVars()
    {
        SetReverseZ();
        ShaderVars.Depth = ShaderVars.ReversedZ ? "w" : "z";
        ShaderVars.PaletteColorMode = m_config.Window.ColorMode.Value == RenderColorMode.Palette;
        ShaderVars.EmulateInvulnerabilityColorMap = m_config.Render.EmulateInvulnerabilityColorMap;
        ShaderVars.SoftwareSpriteEmulation = m_config.Render.VanillaRender;
    }

    private void SetReverseZ()
    {
        if (!m_config.Developer.UseReversedZ)
        {
            // Not possible if post processing effects are disabled since it skips the intermediate FBO
            if (GLInfo.ClipControlSupported && !m_config.Render.PostProcessingEffects)
                Log.Warn("Post processing effects disabled: Not using reverse Z projection.");
            ShaderVars.ReversedZ = GLInfo.ClipControlSupported && m_config.Render.PostProcessingEffects;
            return;
        }

        ShaderVars.ReversedZ = m_config.Developer.ReversedZ;
    }

    ~Renderer()
    {
        Dispose(false);
    }

    public static float GetTimeFrac()
    {
        if (WorldStatic.World == null)
            return 0;

        const int TicksPerFrame = 4;
        const int DifferentFrames = 8;

        return ((WorldStatic.World.GameTicker / TicksPerFrame) % DifferentFrames) + 1;
    }

    public static float GetFuzzDiv(ConfigRender config, in Rectangle viewport)
    {
        return viewport.Height / 480f / 2 * (float)config.FuzzAmount;
    }

    public static ShaderUniforms GetShaderUniforms(IConfig config, RenderInfo renderInfo, int blackColorMapIndex = 0)
    {
        bool drawInvulnerability = false;
        PowerupColormapUniforms powerupColormap = default;
        int extraLightOrColorMapIndex = 0;
        float mix = 0.0f;
        var colorMix = GetColorMix(renderInfo.ViewerEntity, renderInfo.Camera);
        var spotlight = GetActiveSpotlight(renderInfo.ViewerEntity, renderInfo.Camera);
        var dynamicPointLights = GetDynamicPointLights(renderInfo.ViewerEntity, renderInfo.Camera);
        PaletteIndex paletteIndex = PaletteIndex.Normal;
        ColorMapUniforms colorMapUniforms = default;

        if (renderInfo.ViewerEntity.PlayerObj != null)
        {
            var player = renderInfo.ViewerEntity.PlayerObj;
            extraLightOrColorMapIndex = player.GetExtraLightRender();

            if (!player.DrawInvulnerableColorMap() && player.DrawFullBright())
            {
                extraLightOrColorMapIndex = ShaderUniforms.GetFixedColorMapIndex(Constants.ColorMapIndex.FullBright);
                mix = 1.0f;            
            }

            if (player.DrawInvulnerableColorMap())
                drawInvulnerability = true;
            else if (player.TryGetActivePowerupColorMap(out Vec3F cmStart, out Vec3F cmEnd))
                powerupColormap = new PowerupColormapUniforms(true, cmStart, cmEnd);

            if (ShaderVars.PaletteColorMode)
            {
                colorMapUniforms = GetColorMapUniforms(renderInfo.ViewerEntity, renderInfo.Camera);

                if (!config.Window.PaletteTrueColorOverlay)
                    paletteIndex = PaletteUtil.GetPalette(config, player);

                // Force to use 1st colormap to match original fixedcolormap behavior
                if (player.HasLightAmp())
                {
                    mix = 0;
                    extraLightOrColorMapIndex = ShaderUniforms.GetFixedColorMapIndex(Constants.ColorMapIndex.LightAmp);
                }
            }
        }

        int viewBlendSectorFogIndex = ShaderUniforms.NoViewBlendSectorIndex;
        if (renderInfo.Options.SectorFog && renderInfo.ViewerEntity.Sector.GetViewSector3D(renderInfo.ViewerEntity, out var viewSector3D) &&
            (viewSector3D.Flags & SectorFlags3D.NoViewFade) == 0 && viewSector3D.ControlSector.FogColor.Uint != 0)
        {
            viewBlendSectorFogIndex = viewSector3D.ControlSector.Id;
        }

        int maxDistance = config.Render.MaxDistance.Value;
        if (maxDistance <= 0)
            maxDistance = Constants.DefaultMaxDistance;

        return new ShaderUniforms(
            CalculateMvpMatrix(renderInfo),
            CalculateMvpMatrix(renderInfo, true),
            GetTimeFrac(),
            drawInvulnerability,
            mix,
            extraLightOrColorMapIndex,
            GetDistanceOffset(renderInfo),
            colorMix,
            GetFuzzDiv(renderInfo.Config, renderInfo.Viewport),
            colorMapUniforms,
            paletteIndex,
            config.Render.LightMode,
            (float)config.Render.GammaCorrection.Value,
            maxDistance,
            renderInfo.BrightMaps,
            renderInfo.Options.SectorColor,
            renderInfo.Options.SectorFog,
            viewBlendSectorFogIndex,
            GetDownScaleAmount(config, renderInfo),
            spotlight,
            powerupColormap,
            blackColorMapIndex,
            dynamicPointLights);
    }

    private static readonly float[] s_pointLightPosRadius = new float[DynamicPointLightsUniforms.MaxLights * 4];
    private static readonly float[] s_pointLightColorFlags = new float[DynamicPointLightsUniforms.MaxLights * 4];
    private static readonly float[] s_pointLightDistSq = new float[DynamicPointLightsUniforms.MaxLights];

    public static DynamicPointLightsUniforms GetDynamicPointLights(Entity viewer, OldCamera camera)
    {
        var world = viewer.World;
        if (world == null)
            return default;

        var gldefs = world.ArchiveCollection.Definitions.GldefsDefinition;
        var lightEntities = world.EntityManager.DynamicLightEntities;
        bool hasPlayerWeapon = viewer.PlayerObj?.Weapon != null;
        if (lightEntities.Count == 0 && !hasPlayerWeapon)
            return default;

        Vec3F camPos = camera.PositionInterpolated;
        float gameTimeSec = world.Gametick / (float)Constants.TicksPerSecond;
        int gameTick = world.Gametick;
        int count = 0;

        // Player weapon / flash / overlay GLDEFS Light("...") states (muzzle flashes, glowing weapons)
        if (hasPlayerWeapon && gldefs.HasDynamicLights)
        {
            var weapon = viewer.PlayerObj!.Weapon!;
            Vec3F muzzlePos = camPos + (camera.Direction * 16f);
            AddWeaponStateLight(gldefs, weapon.FrameState.Frame.Properties.Light, muzzlePos, viewer, gameTimeSec, gameTick, camPos, ref count);
            if (!weapon.FlashState.Frame.IsNullFrame)
                AddWeaponStateLight(gldefs, weapon.FlashState.Frame.Properties.Light, muzzlePos, viewer, gameTimeSec, gameTick, camPos, ref count);
            if (weapon.Overlays != null)
            {
                foreach (var overlay in weapon.Overlays.Values)
                {
                    if (!overlay.Frame.IsNullFrame)
                        AddWeaponStateLight(gldefs, overlay.Frame.Properties.Light, muzzlePos, viewer, gameTimeSec, gameTick, camPos, ref count);
                }
            }
        }

        const float MaxLightDistance = 2048f;
        const float MaxLightDistanceSq = MaxLightDistance * MaxLightDistance;
        var rbm = world.RenderBlockmap;
        if (lightEntities.Count > 256 && rbm != null && rbm.HeadRenderEntities.Length > 0 && rbm.Width > 0 && rbm.Height > 0)
        {
            int rawMinBx = ((int)Math.Floor(camPos.X - MaxLightDistance - rbm.Origin.X)) >> rbm.DimensionShift;
            int rawMaxBx = ((int)Math.Ceiling(camPos.X + MaxLightDistance - rbm.Origin.X)) >> rbm.DimensionShift;
            int rawMinBy = ((int)Math.Floor(camPos.Y - MaxLightDistance - rbm.Origin.Y)) >> rbm.DimensionShift;
            int rawMaxBy = ((int)Math.Ceiling(camPos.Y + MaxLightDistance - rbm.Origin.Y)) >> rbm.DimensionShift;
            if (rawMaxBx >= 0 && rawMinBx < rbm.Width && rawMaxBy >= 0 && rawMinBy < rbm.Height)
            {
                int minBx = Math.Max(0, rawMinBx);
                int maxBx = Math.Min(rbm.Width - 1, rawMaxBx);
                int minBy = Math.Max(0, rawMinBy);
                int maxBy = Math.Min(rbm.Height - 1, rawMaxBy);
                var headEntities = rbm.HeadRenderEntities;
                for (int by = minBy; by <= maxBy; by++)
                {
                    int row = by * rbm.Width;
                    for (int bx = minBx; bx <= maxBx; bx++)
                    {
                        for (var entity = headEntities[row + bx]; entity != null; entity = entity.RenderBlockNext)
                        {
                            if (entity.DynamicLightListIndex >= 0)
                                EvaluateDynamicLightEntity(entity, gldefs, camPos, MaxLightDistanceSq, gameTimeSec, gameTick, ref count);
                        }
                    }
                }
            }

            // Cover any placeable dynamic lights outside blockmap bounds
            var placeableLights = world.EntityManager.DynamicLights;
            for (int i = 0; i < placeableLights.Count; i++)
            {
                var entity = placeableLights[i];
                if (entity.RenderBlock == -1 && entity.DynamicLightListIndex >= 0)
                    EvaluateDynamicLightEntity(entity, gldefs, camPos, MaxLightDistanceSq, gameTimeSec, gameTick, ref count);
            }
        }
        else
        {
            for (int i = 0; i < lightEntities.Count; i++)
                EvaluateDynamicLightEntity(lightEntities[i], gldefs, camPos, MaxLightDistanceSq, gameTimeSec, gameTick, ref count);
        }

        if (count == 0)
            return default;

        return new DynamicPointLightsUniforms(count, s_pointLightPosRadius, s_pointLightColorFlags);
    }

    private static void EvaluateDynamicLightEntity(
        Entity entity,
        GldefsDefinition gldefs,
        in Vec3F camPos,
        float maxLightDistanceSq,
        float gameTimeSec,
        int gameTick,
        ref int count)
    {
        if (entity.IsDisposed || entity.Flags.Dormant())
            return;

        float ex = (float)entity.Position.X;
        float ey = (float)entity.Position.Y;
        float ez = (float)entity.Position.Z;
        float dx = ex - camPos.X;
        float dy = ey - camPos.Y;
        float dz = ez - camPos.Z;
        float distSq = dx * dx + dy * dy + dz * dz;
        if (distSq > maxLightDistanceSq)
            return;

        // 1. Placeable PointLight / PulseLight / FlickerLight actor subclasses
        if (entity.Definition.IsDynamicLight && !entity.Definition.IsSpotlight && entity.Args.Arg3 > 0)
        {
            float radius = entity.Args.Arg3 * 2f;
            Vec3F color = (entity.Args.Arg0 == 0 && entity.Args.Arg1 == 0 && entity.Args.Arg2 == 0)
                ? Vec3F.One
                : new Vec3F(
                    Math.Clamp(entity.Args.Arg0, 0, 255) / 255f,
                    Math.Clamp(entity.Args.Arg1, 0, 255) / 255f,
                    Math.Clamp(entity.Args.Arg2, 0, 255) / 255f);
            TryInsertPointLight(ex, ey, ez, radius, color.X, color.Y, color.Z, 1f, distSq, ref count);
        }

        // 2. Script-attached lights via A_AttachLight / A_AttachLightDef
        if (entity.AttachedLights != null && entity.AttachedLights.Count > 0)
        {
            for (int j = 0; j < entity.AttachedLights.Count; j++)
            {
                ref readonly var attached = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entity.AttachedLights)[j];
                float radius = EvaluateDynamicLightRadius(
                    attached.Type, attached.Size, attached.SecondarySize, attached.Interval,
                    attached.Chance, 1f, entity, gameTimeSec, gameTick);
                if (radius <= 0.5f)
                    continue;

                ComputeLightWorldPos(entity, attached.Offset, attached.IsWorldOffset, out float lx, out float ly, out float lz);
                float ldx = lx - camPos.X;
                float ldy = ly - camPos.Y;
                float ldz = lz - camPos.Z;
                float lDistSq = ldx * ldx + ldy * ldy + ldz * ldz;
                float intensity = attached.Subtractive ? -1f : 1f;
                TryInsertPointLight(lx, ly, lz, radius * 2f, attached.Color.X, attached.Color.Y, attached.Color.Z, intensity, lDistSq, ref count);
            }
        }

        // 3. GLDEFS state Light("...") property and GLDEFS object { frame { light } } bindings
        if (gldefs.HasDynamicLights)
        {
            var frame = entity.FrameState.Frame;
            if (!string.IsNullOrEmpty(frame.Properties.Light))
            {
                if (!ReferenceEquals(frame.CachedFrameLightGldefs, gldefs))
                {
                    gldefs.DynamicLights.TryGetValue(frame.Properties.Light, out frame.CachedFrameLightDef);
                    frame.CachedFrameLightGldefs = gldefs;
                }
                if (frame.CachedFrameLightDef != null)
                    AddGldefsLightDef(frame.CachedFrameLightDef, entity, gameTimeSec, gameTick, camPos, ref count);
            }

            var def = entity.Definition;
            if (!ReferenceEquals(def.CachedGldefsSource, gldefs))
                InitializeEntityGldefsCache(def, gldefs);

            if (!def.CachedGldefsHasNoObjectLights)
            {
                int frameIdx = entity.ScriptFrame >= 0 ? entity.ScriptFrame : frame.Frame;
                var objLightDefs = ResolveCachedObjectLights(gldefs, def, frame.SpriteIndex, frame.Sprite, frameIdx);
                if (objLightDefs != null)
                {
                    for (int j = 0; j < objLightDefs.Length; j++)
                        AddGldefsLightDef(objLightDefs[j], entity, gameTimeSec, gameTick, camPos, ref count);
                }
            }
        }
    }

    private static void InitializeEntityGldefsCache(World.Entities.Definition.EntityDefinition def, GldefsDefinition gldefs)
    {
        bool hasAny = gldefs.ObjectLights.ContainsKey(def.Name);
        if (!hasAny)
        {
            var parents = def.ParentClassNames;
            for (int i = 0; i < parents.Count; i++)
            {
                if (gldefs.ObjectLights.ContainsKey(parents[i]))
                {
                    hasAny = true;
                    break;
                }
            }
        }
        def.CachedGldefsHasNoObjectLights = !hasAny;
        def.CachedGldefsObjectLights = hasAny ? new System.Collections.Generic.Dictionary<long, DynamicLightDefinition[]?>() : null;
        def.CachedGldefsSource = gldefs;
    }

    private static DynamicLightDefinition[]? ResolveCachedObjectLights(
        GldefsDefinition gldefs,
        World.Entities.Definition.EntityDefinition def,
        int spriteIndex,
        string spriteName,
        int frameIdx)
    {
        var cache = def.CachedGldefsObjectLights;
        if (cache == null)
            return null;

        long key = ((long)spriteIndex << 8) | (uint)(frameIdx & 0xFF);
        if (cache.TryGetValue(key, out var cached))
            return cached;

        DynamicLightDefinition[]? resolved = null;
        if (TryResolveObjectLightNames(gldefs, def, spriteName, frameIdx, out var objectLightNames) &&
            objectLightNames != null && objectLightNames.Count > 0)
        {
            int valid = 0;
            for (int j = 0; j < objectLightNames.Count; j++)
            {
                if (gldefs.DynamicLights.ContainsKey(objectLightNames[j]))
                    valid++;
            }
            if (valid > 0)
            {
                resolved = new DynamicLightDefinition[valid];
                int dst = 0;
                for (int j = 0; j < objectLightNames.Count; j++)
                {
                    if (gldefs.DynamicLights.TryGetValue(objectLightNames[j], out var ldef))
                        resolved[dst++] = ldef;
                }
            }
        }
        cache[key] = resolved;
        return resolved;
    }

    private static void AddWeaponStateLight(
        GldefsDefinition gldefs,
        string? lightName,
        in Vec3F muzzlePos,
        Entity viewer,
        float gameTimeSec,
        int gameTick,
        in Vec3F camPos,
        ref int count)
    {
        if (string.IsNullOrEmpty(lightName) || !gldefs.DynamicLights.TryGetValue(lightName, out var def))
            return;

        float radius = EvaluateDynamicLightRadius(def.Type, def.Size, def.SecondarySize, def.Interval, def.Chance, def.Scale, viewer, gameTimeSec, gameTick);
        if (radius <= 0.5f)
            return;

        float dx = muzzlePos.X - camPos.X;
        float dy = muzzlePos.Y - camPos.Y;
        float dz = muzzlePos.Z - camPos.Z;
        float intensity = def.Subtractive ? -1f : (def.Additive ? 1.15f : 1f);
        TryInsertPointLight(muzzlePos.X, muzzlePos.Y, muzzlePos.Z, radius * 2f, def.Color.X, def.Color.Y, def.Color.Z, intensity, dx * dx + dy * dy + dz * dz, ref count);
    }

    private static bool TryResolveObjectLightNames(
        GldefsDefinition gldefs,
        World.Entities.Definition.EntityDefinition def,
        string spriteName,
        int frameIdx,
        out System.Collections.Generic.List<string>? lightNames)
    {
        if (gldefs.TryGetObjectLightNames(def.Name, spriteName, frameIdx, out lightNames))
            return true;

        var parents = def.ParentClassNames;
        for (int i = 0; i < parents.Count; i++)
        {
            if (gldefs.TryGetObjectLightNames(parents[i], spriteName, frameIdx, out lightNames))
                return true;
        }

        lightNames = null;
        return false;
    }

    private static void AddGldefsLightDef(
        DynamicLightDefinition def,
        Entity entity,
        float gameTimeSec,
        int gameTick,
        in Vec3F camPos,
        ref int count)
    {
        float radius = EvaluateDynamicLightRadius(def.Type, def.Size, def.SecondarySize, def.Interval, def.Chance, def.Scale, entity, gameTimeSec, gameTick);
        if (radius <= 0.5f)
            return;

        ComputeLightWorldPos(entity, def.Offset, isWorldOffset: false, out float lx, out float ly, out float lz);
        float dx = lx - camPos.X;
        float dy = ly - camPos.Y;
        float dz = lz - camPos.Z;
        float intensity = def.Subtractive ? -1f : (def.Additive ? 1.15f : 1f);
        TryInsertPointLight(lx, ly, lz, radius * 2f, def.Color.X, def.Color.Y, def.Color.Z, intensity, dx * dx + dy * dy + dz * dz, ref count);
    }

    private static void ComputeLightWorldPos(Entity entity, in Vec3F offset, bool isWorldOffset, out float x, out float y, out float z)
    {
        if (isWorldOffset)
        {
            x = (float)entity.Position.X + offset.X;
            y = (float)entity.Position.Y + offset.Y;
            z = (float)entity.Position.Z + offset.Z;
            return;
        }

        float baseZ = (float)(entity.Position.Z + (entity.Height * 0.5));
        if (offset.X == 0f && offset.Y == 0f)
        {
            x = (float)entity.Position.X;
            y = (float)entity.Position.Y;
            z = baseZ + offset.Z;
            return;
        }

        float cosA = (float)Math.Cos(entity.AngleRadians);
        float sinA = (float)Math.Sin(entity.AngleRadians);
        // offset.X = right (+sinA, -cosA), offset.Y = forward (cosA, sinA), offset.Z = up
        x = (float)entity.Position.X + (offset.Y * cosA) + (offset.X * sinA);
        y = (float)entity.Position.Y + (offset.Y * sinA) - (offset.X * cosA);
        z = baseZ + offset.Z;
    }

    private static float EvaluateDynamicLightRadius(
        DynamicLightType type,
        float size,
        float secondarySize,
        float interval,
        float chance,
        float scale,
        Entity entity,
        float gameTimeSec,
        int gameTick)
    {
        switch (type)
        {
            case DynamicLightType.Pulse:
            {
                float period = interval > 0.01f ? interval : 1f;
                float phase = 0.5f + 0.5f * (float)Math.Sin((gameTimeSec + (entity.Id * 0.137f)) * (2.0 * Math.PI / period));
                return size + (secondarySize - size) * phase;
            }
            case DynamicLightType.Flicker:
            {
                uint h = (uint)((gameTick >> 1) * 2654435761u ^ (uint)(entity.Id * 2246822519u));
                float rnd = (h & 0xFFFF) / 65535f;
                return rnd < chance ? secondarySize : size;
            }
            case DynamicLightType.Flicker2:
            {
                int stepTics = Math.Max(1, (int)(interval * Constants.TicksPerSecond));
                int step = gameTick / stepTics;
                uint h = (uint)(step * 2654435761u ^ (uint)(entity.Id * 3266489917u));
                float rnd = (h & 0xFFFF) / 65535f;
                return size + (secondarySize - size) * rnd;
            }
            case DynamicLightType.Sector:
            {
                float sectorLight = entity.Sector?.LightLevel ?? 128;
                return Math.Max(0f, sectorLight * (scale > 0f ? scale : 1f) * 0.5f);
            }
            default:
                return size;
        }
    }

    private static void TryInsertPointLight(
        float x, float y, float z, float radius,
        float r, float g, float b, float intensity,
        float distSq, ref int count)
    {
        int slot;
        if (count < DynamicPointLightsUniforms.MaxLights)
        {
            slot = count++;
        }
        else
        {
            int farthestSlot = 0;
            float farthestDistSq = s_pointLightDistSq[0];
            for (int i = 1; i < DynamicPointLightsUniforms.MaxLights; i++)
            {
                if (s_pointLightDistSq[i] > farthestDistSq)
                {
                    farthestDistSq = s_pointLightDistSq[i];
                    farthestSlot = i;
                }
            }
            if (distSq >= farthestDistSq)
                return;
            slot = farthestSlot;
        }

        s_pointLightDistSq[slot] = distSq;
        int idx = slot * 4;
        s_pointLightPosRadius[idx] = x;
        s_pointLightPosRadius[idx + 1] = y;
        s_pointLightPosRadius[idx + 2] = z;
        s_pointLightPosRadius[idx + 3] = radius;
        s_pointLightColorFlags[idx] = r;
        s_pointLightColorFlags[idx + 1] = g;
        s_pointLightColorFlags[idx + 2] = b;
        s_pointLightColorFlags[idx + 3] = intensity;
    }

    private static SpotlightUniforms GetActiveSpotlight(Entity viewer, OldCamera camera)
    {
        var spotlights = viewer.World.EntityManager.Spotlights;
        if (spotlights.Count == 0)
            return default;

        Entity? attachedSpotlight = null;
        double closestAttachedDistanceSquared = double.MaxValue;
        Entity? activeSpotlight = null;
        double closestDistanceSquared = double.MaxValue;
        for (int i = 0; i < spotlights.Count; i++)
        {
            var entity = spotlights[i];
            if (entity.IsDisposed || entity.Flags.Dormant() || entity.Args.Arg3 <= 0)
                continue;

            double dx = entity.Position.X - viewer.Position.X;
            double dy = entity.Position.Y - viewer.Position.Y;
            double dz = entity.Position.Z - viewer.Position.Z;
            double distanceSquared = (dx * dx) + (dy * dy) + (dz * dz);
            bool attachedToViewer = IsAttachedToViewer(entity, viewer, distanceSquared);
            if (attachedToViewer)
            {
                bool closer = distanceSquared + 16.0 < closestAttachedDistanceSquared;
                bool tiedAndBrighter = attachedSpotlight != null &&
                    Math.Abs(distanceSquared - closestAttachedDistanceSquared) <= 16.0 &&
                    (entity.Args.Arg0 + entity.Args.Arg1 + entity.Args.Arg2) >
                    (attachedSpotlight.Args.Arg0 + attachedSpotlight.Args.Arg1 + attachedSpotlight.Args.Arg2);
                if (attachedSpotlight == null || closer || tiedAndBrighter)
                {
                    closestAttachedDistanceSquared = distanceSquared;
                    attachedSpotlight = entity;
                }
            }
            else if (distanceSquared < closestDistanceSquared)
            {
                closestDistanceSquared = distanceSquared;
                activeSpotlight = entity;
            }
        }

        bool isAttachedToViewer = attachedSpotlight != null;
        activeSpotlight = attachedSpotlight ?? activeSpotlight;
        if (activeSpotlight == null)
            return default;

        double innerAngle = activeSpotlight.SpotInnerAngle > 0
            ? Math.Clamp(activeSpotlight.SpotInnerAngle, 0, 178.99)
            : 12;
        double configuredOuterAngle = activeSpotlight.SpotOuterAngle > 0 ? activeSpotlight.SpotOuterAngle : 26;
        double outerAngle = Math.Clamp(configuredOuterAngle, innerAngle + 0.01, 179);
        Vec3F position = isAttachedToViewer
            ? camera.PositionInterpolated
            : new Vec3F((float)activeSpotlight.Position.X, (float)activeSpotlight.Position.Y, (float)activeSpotlight.Position.Z);
        Vec3F direction = isAttachedToViewer ? camera.Direction : GetSpotlightDirection(activeSpotlight);

        Vec3F color = (activeSpotlight.Args.Arg0 == 0 && activeSpotlight.Args.Arg1 == 0 && activeSpotlight.Args.Arg2 == 0)
            ? Vec3F.One
            : new Vec3F(
                Math.Clamp(activeSpotlight.Args.Arg0, 0, 255) / 255f,
                Math.Clamp(activeSpotlight.Args.Arg1, 0, 255) / 255f,
                Math.Clamp(activeSpotlight.Args.Arg2, 0, 255) / 255f);

        return new SpotlightUniforms(
            true,
            position,
            direction,
            activeSpotlight.Args.Arg3,
            (float)Math.Cos(innerAngle * Math.PI / 180.0),
            (float)Math.Cos(outerAngle * Math.PI / 180.0),
            color);
    }

    private static bool IsAttachedToViewer(Entity spotlight, Entity viewer, double distanceSquared)
    {
        if (ReferenceEquals(spotlight.Master(), viewer) || ReferenceEquals(spotlight.Owner(), viewer))
            return true;

        if (distanceSquared <= 96.0 * 96.0 &&
            (ReferenceEquals(spotlight.Target(), viewer) || ReferenceEquals(spotlight.Tracer(), viewer)))
            return true;

        if (spotlight.ScriptInstance is not { } instance)
            return false;

        var actorFields = spotlight.Definition.ScriptActorRefFields;
        if (actorFields == null)
            return false;

        for (int i = 0; i < actorFields.Length; i++)
        {
            if (instance.GetScriptField(actorFields[i]).RefVal is ZScriptObject followed &&
                ReferenceEquals(followed.NativeHost, viewer))
                return true;
        }

        return false;
    }

    private static Vec3F GetSpotlightDirection(Entity spotlight)
    {
        double cosPitch = Math.Cos(spotlight.PitchRadians);
        return new Vec3F(
            (float)(Math.Cos(spotlight.AngleRadians) * cosPitch),
            (float)(Math.Sin(spotlight.AngleRadians) * cosPitch),
            (float)Math.Sin(spotlight.PitchRadians));
    }

    public static bool GetNativeLetterBoxes(IConfig config, Dimension renderDimension, out Box2I left, out Box2I right)
    {
        if (!config.Window.Virtual.Enable || config.Window.Virtual.Stretch || config.Window.Virtual.Dimension == renderDimension)
        {
            left = default;
            right = default;
            return false;
        }

        var virtualDim = config.Window.Virtual.Dimension.Value;
        var scale = Math.Min((float)renderDimension.Width / virtualDim.Width, (float)renderDimension.Height / virtualDim.Height);

        var scaledWidth = (int)(virtualDim.Width * scale);
        var offsetX = (renderDimension.Width - scaledWidth) / 2;

        left = new Box2I(new Vec2I(0, 0), new Vec2I(offsetX, renderDimension.Height));
        right = new Box2I(new Vec2I(renderDimension.Width - offsetX, 0), new Vec2I(renderDimension.Width, renderDimension.Height));
        return true;
    }

    private static float GetDownScaleAmount(IConfig config, RenderInfo renderInfo)
    {
        if (renderInfo.Viewport.Height <= 480)
            return 1;

        return (float)config.Render.DownScaleVanillaRenderSampleBuffer;
    }

    private static ColorMapUniforms GetColorMapUniforms(Entity viewer, OldCamera camera)
    {
        ColorMapUniforms uniforms = default;
        if (ShaderVars.PaletteColorMode)
        {
            GetViewerColorMap(viewer, camera, out var globalColormap, out var sectorColormap, out var skyColormap);
            if (globalColormap != null)
                uniforms.GlobalIndex = globalColormap.Index;
            if (sectorColormap != null)
                uniforms.SectorIndex = sectorColormap.Index;
            if (skyColormap != null)
                uniforms.SkyIndex = skyColormap.Index;
        }
        return uniforms;
    }

    public static ColorMixUniforms GetColorMix(Entity viewer, OldCamera camera)
    {
        ColorMixUniforms uniforms = new(Vec3F.One, Vec3F.One, Vec3F.One);
        GetViewerColorMap(viewer, camera, out var globalColormap, out var sectorColormap, out var skyColormap);
        if (ShaderVars.PaletteColorMode)
        {
            // Sectors that have rgb set will always use true color mix even in palette color mode.
            if (sectorColormap != null && sectorColormap.Type == ColorMapType.SectorRgb)
                uniforms.Sector = sectorColormap.ColorMix;
        }
        else
        {
            if (globalColormap != null)
                uniforms.Global = globalColormap.ColorMix;
            if (sectorColormap != null)
                uniforms.Sector = sectorColormap.ColorMix;
            if (skyColormap != null)
                uniforms.Sky = skyColormap.ColorMix;
        }
        return uniforms;
    }

    private static void GetViewerColorMap(Entity viewer, OldCamera camera,
        out Colormap? globalColormap, out Colormap? sectorColormap, out Colormap? skyColormap)
    {
        globalColormap = null;
        sectorColormap = null;
        skyColormap = null;

        if (viewer.Sector.TransferHeights != null)
        {
            viewer.Sector.TransferHeights.TryGetColormap(viewer.Sector, camera.PositionInterpolated.Z, out globalColormap);
            skyColormap = globalColormap;
        }

        if (viewer.WaterControlSector != null && viewer.Position.Z + viewer.ViewZ < viewer.WaterControlSector.Ceiling.Z && viewer.WaterControlSector.Colormap != null)
            sectorColormap = viewer.WaterControlSector.Colormap;
        else if (Sector3D.TryGetValidViewLightSector3D(viewer, out var lightSector3D) && lightSector3D.Colormap != null)
            sectorColormap = lightSector3D.Colormap;
        else if (viewer.Sector.Sectors3D.Length == 0 && viewer.Sector.TransferFloorLightSector.Colormap != null)
            sectorColormap = viewer.Sector.TransferFloorLightSector.Colormap;
    }

    public static mat4 CalculateMvpMatrix(RenderInfo renderInfo, bool onlyXY = false)
    {
        mat4 model = mat4.Identity;
        mat4 view = renderInfo.Camera.CalculateViewMatrix(onlyXY);
        return GetProjection(renderInfo) * view * model;
    }

    internal static mat4 GetProjection(RenderInfo renderInfo)
    {
        var fovInfo = GetFieldOfViewInfo(renderInfo);
        if (!ShaderVars.ReversedZ)
            return mat4.PerspectiveFov(fovInfo.FovY, fovInfo.Width, fovInfo.Height, GetZNear(renderInfo), ZFar);

        // Adapted from https://nlguillemot.wordpress.com/2016/12/07/reversed-z-in-opengl/
        var viewFov = Math.Cos((double)fovInfo.FovY / 2.0) / Math.Sin((double)fovInfo.FovY / 2.0);
        var viewAspect = viewFov * (double)(fovInfo.Height / fovInfo.Width);
        mat4 projection = mat4.Zero;
        projection.m00 = (float)viewAspect;
        projection.m11 = (float)viewFov;
        projection.m23 = -1;
        projection.m32 = ReversedZNear;
        return projection;
    }

    public static FieldOfViewInfo GetFieldOfViewInfo(RenderInfo renderInfo)
    {
        float w = renderInfo.Viewport.Width;
        float h = renderInfo.Viewport.Height * 0.825f;
        var player = renderInfo.ViewerEntity?.PlayerObj;
        if (player != null && (player.ScriptFov > 0 || Math.Abs(player.ScriptZoomFactor - 1.0) > 1e-6))
        {
            double fovX = Math.Clamp(player.ScriptFov > 0 ? player.ScriptFov : renderInfo.Config.FieldOfView.Value, 5.0, 170.0);
            double zoom = Math.Clamp(player.ScriptZoomFactor, 0.1, 50.0);
            // tan(63.2 deg / 2) / tan(90 deg / 2) matches Helion's 90 -> 63.2 vertical FOV calibration
            // while supporting arbitrary zoomed FOVs (e.g. fov 20) without negative angles.
            const double VerticalFovScale = 0.6152048321;
            double halfTan = Math.Tan(MathHelper.ToRadians(fovX) * 0.5) * VerticalFovScale / zoom;
            float zoomedFovY = (float)(2.0 * Math.Atan(Math.Clamp(halfTan, 0.01, 20.0)));
            return new(w, h, zoomedFovY);
        }

        // Default FOV is 63.2. Config default is 90 so we need to convert. (90 - 63.2 = 26.8).
        float fovY = (float)MathHelper.ToRadians(renderInfo.Config.FieldOfView - 26.8);
        return new(w, h, fovY);
    }

    public static float GetZNear(RenderInfo renderInfo)
    {
        if (ShaderVars.ReversedZ)
            return ReversedZNear;

        // Optimally this should be handled in the shader. Setting this variable and using it for a low zNear is good enough for now.
        // If we are being crushed or clipped into a line with a middle texture then use a lower zNear.
        float zNear = (float)((renderInfo.ViewerEntity.LowestCeilingZ - renderInfo.ViewerEntity.HighestFloorZ - renderInfo.ViewerEntity.ViewZ) * 0.68);
        var player = renderInfo.ViewerEntity.PlayerObj;
        if (player != null && (player.ViewLineClip || player.ViewPlaneClip))
            zNear = ZNearMin;
        double effectiveFov = player != null && player.ScriptFov > 0 ? player.ScriptFov : renderInfo.Config.FieldOfView;
        if (effectiveFov > 100)
            zNear = Math.Min(zNear, 6);

        float aspectRatio = renderInfo.Viewport.Width / (float)renderInfo.Viewport.Height;
        if (aspectRatio > 1.78f)
            zNear = Math.Min(zNear, 2.2f + 2.2f * (3.5555f - aspectRatio));

        return MathHelper.Clamp(zNear, ZNearMin, ZNearMax);
    }

    public static float GetDistanceOffset(RenderInfo renderInfo) =>
        (ZNearMax - GetZNear(renderInfo)) * 2;

    private void UpdateFramebufferDimensionsIfNeeded()
    {
        var useVirtualBuffer = ShouldUseVirtualBuffer();
        bool offscreenMain = UseOffscreenMainFramebuffer;
        bool hdrActive = IsHdrPipelineActive;

        if (Window.ClientDimension.HasPositiveArea &&
            (m_mainFramebuffer.Dimension != Window.ClientDimension ||
             m_useVirtualBuffer != useVirtualBuffer ||
             m_mainOffscreen != offscreenMain ||
             m_hdrPipelineActive != hdrActive))
        {
            m_mainFramebuffer.Dispose();
            m_mainFramebuffer = GenerateMainFramebuffer();
        }

        if (RenderDimension.HasPositiveArea &&
            ((useVirtualBuffer && m_virtualFramebuffer == null) ||
            (m_virtualFramebuffer != null && !useVirtualBuffer) ||
            (m_virtualFramebuffer != null && m_virtualFramebuffer.Dimension != GetVirtualDimension()) ||
            (m_virtualFramebuffer != null && m_hdrPipelineActive != hdrActive)))
        {
            m_virtualFramebuffer?.Dispose();
            m_virtualFramebuffer = GenerateVirtualFramebuffer();
            m_virtualMagFilter = 0;
            m_virtualMinFilter = 0;
        }

        if (useVirtualBuffer && m_virtualFramebuffer != null)
            m_worldFramebuffer = m_virtualFramebuffer;
        else
            m_worldFramebuffer = m_mainFramebuffer;

        m_transitionRenderer.UpdateFramebufferDimensionsIfNeeded();
        m_useVirtualBuffer = useVirtualBuffer;
        m_mainOffscreen = offscreenMain;
        m_hdrPipelineActive = hdrActive;
    }

    public void Render(RenderCommands renderCommands)
    {
        GLTexture.FlushDeferredDeletes();
        Textures.ProcessPendingUpscaleWork();
        m_hudRenderer.Clear();
        UpdateFramebufferDimensionsIfNeeded();
        m_worldFramebuffer.Bind();
        BindColorMapBuffer();
        BindSectorColorMapBuffer();
        BindSectorFogBuffer();
        BindLightBuffer();
        BindMapDataBuffer();
        BindLineHeightsBuffer();

        // This has to be tracked beyond just the rendering command, and it
        // also prevents something from going terribly wrong if there is no
        // call to setting the viewport.
        bool virtualFrameBufferDraw = false;
        m_renderedWorldThisFrame = false;
        for (int i = 0; i < renderCommands.Commands.Count; i++)
        {
            RenderCommand cmd = renderCommands.Commands[i];
            switch (cmd.Type)
            {
                case RenderCommandType.Image:
                    HandleDrawImage(renderCommands.ImageCommands[cmd.Index]);
                    break;
                case RenderCommandType.Shape:
                    HandleDrawShape(renderCommands.ShapeCommands[cmd.Index]);
                    break;
                case RenderCommandType.Text:
                    HandleDrawText(renderCommands.TextCommands[cmd.Index]);
                    break;
                case RenderCommandType.Clear:
                    HandleClearCommand(renderCommands.ClearCommands[cmd.Index]);
                    break;
                case RenderCommandType.World:
                    m_renderedWorldThisFrame = true;
                    HandleRenderWorldCommand(renderCommands.WorldCommands[cmd.Index], m_viewport);
                    break;
                case RenderCommandType.Automap:
                    HandleRenderAutomapCommand(renderCommands.AutomapCommands[cmd.Index], m_viewport);
                    break;
                case RenderCommandType.Hud:
                    ScissorLetterBox(false, m_hudDrawImagesAction);
                    break;
                case RenderCommandType.Viewport:
                    HandleViewportCommand(renderCommands.ViewportCommands[cmd.Index], out m_viewport);
                    break;
                case RenderCommandType.DrawVirtualFrameBuffer:
                    virtualFrameBufferDraw = true;
                    DrawVirtualFramebufferToMain();
                    break;
                case RenderCommandType.Transition:
                    var tranCmd = renderCommands.TransitionCommands[cmd.Index];
                    if (tranCmd.Init == true)
                        m_transitionRenderer.PrepareNewTransition(m_mainFramebuffer, tranCmd.Type);
                    if (tranCmd.Progress.HasValue)
                        m_transitionRenderer.Render(m_mainFramebuffer, tranCmd.Progress.Value);
                    break;
                case RenderCommandType.Scissor:
                    HandleScissorCommand(renderCommands.ScissorCommands[cmd.Index]);
                    break;
                case RenderCommandType.DepthTest:
                    HandleDepthCommand(renderCommands.DepthCommands[cmd.Index]);
                    break;
                case RenderCommandType.TexturedTriangles:
                    HandleDrawTexturedTriangles(renderCommands.TexturedTriangleCommands[cmd.Index]);
                    break;
                default:
                    Fail($"Unsupported render command type: {cmd.Type}");
                    break;
            }
        }

        m_mainFramebuffer.Bind();
        DrawHudImagesIfAnyQueued(m_viewport, m_renderInfo.Uniforms);

        if (!virtualFrameBufferDraw)
            DrawVirtualFramebufferToMain();

        LastDrawCounts = RenderProfiler.DisplayDrawCounts;
        LastVertexCounts = RenderProfiler.DisplayVertexCounts;
    }

    private void DrawHudImagesAction()
    {
        DrawHudImagesIfAnyQueued(m_viewport, m_renderInfo.Uniforms);
    }

    private void HandleScissorCommand(ScissorCommand cmd)
    {
        if (cmd.Enable != ScissorEnable.KeepState)
        {
            DrawHudImagesIfAnyQueued(m_viewport, m_renderInfo.Uniforms);

            if (cmd.Enable == ScissorEnable.Enable)
                GL.Enable(EnableCap.ScissorTest);
            else
                GL.Disable(EnableCap.ScissorTest);
        }

        GL.Scissor(cmd.Box.Min.X, cmd.Box.Min.Y, cmd.Box.Width, cmd.Box.Height);
    }

    private static void HandleDepthCommand(DepthCommand depthCommand)
    {
        if (depthCommand.Enable)
            GL.Enable(EnableCap.DepthTest);
        else
            GL.Disable(EnableCap.DepthTest);
    }

    private void BindColorMapBuffer()
    {
        m_colorMapBuffer?.BindTexture(BindTextures.Colormap);
    }

    private void BindSectorColorMapBuffer()
    {
        m_sectorColorMapsBuffer?.BindTexture(BindTextures.SectorColormap);
    }

    private void BindSectorFogBuffer()
    {
        m_sectorFogBuffer?.BindTexture(BindTextures.SectorFog);
    }

    private void BindLightBuffer()
    {
        m_sectorLightsBuffer?.BindTexture(BindTextures.SectorLight);
    }

    private void BindMapDataBuffer()
    {
        m_mapDataBuffer?.BindTexture(BindTextures.MapLineData);
    }

    private void BindLineHeightsBuffer()
    {
        m_lineHeightsBuffer?.BindTexture(BindTextures.LineHeights);
    }

    public void PerformThrowableErrorChecks()
    {
        if (m_config.Developer.Render.Debug)
            GLHelper.AssertNoGLError();
    }

    public static void FlushPipeline()
    {
        GL.Finish();
    }

    private static void PrintGLInfo()
    {
        if (InfoPrinted)
            return;

        Log.Info("OpenGL v{0}", GLVersion.Version);
        Log.Info("OpenGL Shading Language: {0}", GLInfo.ShadingVersion);
        Log.Info("OpenGL Vendor: {0}", GLInfo.Vendor);
        Log.Info("OpenGL Hardware: {0}", GLInfo.Renderer);
        Log.Info("OpenGL Extensions: {0}", GLExtensions.Count);
        Log.Info("GL_ARB_clip_control {0}", GLInfo.ClipControlSupported);
        Log.Info("GL_ARB_shader_image_load_store {0}", GLInfo.MemoryBarrierSupported);
        Log.Info("GL_ARB_buffer_storage {0}", GLInfo.MapPersistentBitSupported);
        Log.Info("MaxArrayLayers {0}", GLInfo.MaxArrayLayers);

        InfoPrinted = true;
    }

    private static void SetGLStates()
    {
        GL.Enable(EnableCap.DepthTest);

        GL.Enable(EnableCap.TextureCubeMapSeamless);

        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        GL.Enable(EnableCap.CullFace);
        GL.FrontFace(FrontFaceDirection.Ccw);
        GL.CullFace(TriangleFace.Back);
        GL.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);

        // Required for uv clamping in the vertex shader for pixel gap correction
        GL.ProvokingVertex(ProvokingVertexMode.FirstVertexConvention);
    }

    private void SetGLDebugger()
    {
        // Note: This means it's not set if `RenderDebug` changes. As far
        // as I can tell, we can't unhook actions, but maybe we could do
        // some glDebugControl... setting that changes them all to don't
        // cares if we have already registered a function? See:
        // https://www.khronos.org/opengl/wiki/GLAPI/glDebugMessageControl
        if (!GLExtensions.DebugOutput || !m_config.Developer.Render.Debug)
            return;

        GL.Enable(EnableCap.DebugOutput);
        GL.Enable(EnableCap.DebugOutputSynchronous);

        // TODO: We should filter messages we want to get since this could
        //       pollute us with lots of messages and we wouldn't know it.
        //       https://www.khronos.org/opengl/wiki/GLAPI/glDebugMessageControl
        GLHelper.DebugMessageCallback((level, message) =>
        {
            switch (level.Ordinal)
            {
                case 2:
                    Log.Warn("OpenGL minor issue: {0}", message);
                    return;
                case 3:
                    Log.Error("OpenGL warning: {0}", message);
                    return;
                case 4:
                    Log.Error("OpenGL major error: {0}", message);
                    return;
                default:
                    throw new ArgumentOutOfRangeException($"Unsupported enumeration debug callback: {level}");
            }
        });
    }

    public Image GetMainFramebufferData() => GenerateFrameBufferImage(m_mainFramebuffer);

    public Image GetScreenshotFrameBufferData()
    {
        // Need to re-render the world if everything is being draw to the world framebuffer
        if (m_worldFramebuffer.IsMainBackBuffer && m_lastDrawWorldCmd.World != null)
            HandleRenderWorldCommand(m_lastDrawWorldCmd, m_viewport);

        BlitToScreenshotBuffer();
        return GenerateFrameBufferImage(m_screenshotFramebuffer);
    }

    private Image GenerateFrameBufferImage(GLFramebuffer framebuffer)
    {
        var (w, h, rgba) = GetFramebufferDataRaw(framebuffer);
        if (w > m_imageRowFlip.Length)
            m_imageRowFlip = new uint[Math.Max(w, m_mainFramebuffer.Dimension.Width)];

        // OpenGL returns the Y pixel rows flipped
        var rowSize = w;
        for (int y = 0; y < h / 2; y++)
        {
            var topRowIndex = y * rowSize;
            var bottomRowIndex = (h - y - 1) * rowSize;

            Array.Copy(rgba, topRowIndex, m_imageRowFlip, 0, rowSize);
            Array.Copy(rgba, bottomRowIndex, rgba, topRowIndex, rowSize);
            Array.Copy(m_imageRowFlip, 0, rgba, bottomRowIndex, rowSize);
        }

        m_framebufferImage.SetPixels(rgba, (w, h));
        return m_framebufferImage;
    }

    private unsafe (int width, int height, uint[] rgba) GetFramebufferDataRaw(GLFramebuffer framebuffer)
    {
        GL.Finish();
        (int w, int h) = framebuffer.Dimension;
        if (m_frameBufferPixelData.Length < w * h)
        {
            // Keep array for framebuffer pixel data. Used for savegame and main buffer screenshots. Take the maximum to not realloc later.
            var allocWidth = Math.Max(w, m_mainFramebuffer.Dimension.Width);
            var allocHeight = Math.Max(h, m_mainFramebuffer.Dimension.Height);
            m_frameBufferPixelData = new uint[allocWidth * allocHeight];
        }

        framebuffer.BindRead();
        fixed (uint* rgbPtr = m_frameBufferPixelData)
        {
            IntPtr ptr = new(rgbPtr);
            GL.ReadPixels(0, 0, w, h, PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
        }

        return (w, h, m_frameBufferPixelData);
    }

    private static void HandleClearCommand(ClearRenderCommand clearRenderCommand)
    {
        Color color = clearRenderCommand.ClearColor;
        GL.ClearColor(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f, color.A / 255.0f);

        ClearBufferMask clearMask = 0;
        if (clearRenderCommand.Color)
            clearMask |= ClearBufferMask.ColorBufferBit;
        if (clearRenderCommand.Depth)
            clearMask |= ClearBufferMask.DepthBufferBit;
        if (clearRenderCommand.Stencil)
            clearMask |= ClearBufferMask.StencilBufferBit;

        GL.Clear(clearMask);
    }

    private void HandleDrawImage(DrawImageCommand cmd)
    {
        ImageBox2I? crop = cmd.HasCrop ? cmd.CropArea : null;

        if (cmd.AreaIsTextureDimension)
        {
            Vec2I topLeft = (cmd.DrawArea.Top, cmd.DrawArea.Left);
            m_hudRenderer.DrawImage(
                cmd.TextureName, 
                cmd.ResourceNamespace, 
                topLeft, 
                cmd.MultiplyColor, 
                cmd.Alpha, 
                cmd.DrawColorMap, 
                cmd.DrawFuzz, 
                cmd.DrawPalette, 
                cmd.ColorMapIndex, 
                cmd.Brightmap, 
                crop,
                cmd.FlipX);
        }
        else
        {
            m_hudRenderer.DrawImage(
                cmd.TextureName, 
                cmd.ResourceNamespace, 
                cmd.DrawArea, 
                cmd.MultiplyColor, 
                cmd.Alpha, 
                cmd.DrawColorMap, 
                cmd.DrawFuzz, 
                cmd.DrawPalette, 
                cmd.ColorMapIndex, 
                cmd.Brightmap, 
                crop,
                cmd.FlipX);
        }
    }

    private void HandleDrawTexturedTriangles(DrawTexturedTrianglesCommand cmd)
    {
        m_hudRenderer.DrawTexturedTriangles(
            cmd.TextureName,
            cmd.ResourceNamespace,
            cmd.Positions,
            cmd.Uvs,
            cmd.Indices,
            cmd.MultiplyColor,
            cmd.Alpha);
    }

    private void HandleDrawShape(DrawShapeCommand cmd)
    {
        m_hudRenderer.DrawShape(cmd.Rectangle, cmd.Color, cmd.Alpha);
    }

    private void HandleDrawText(DrawTextCommand cmd)
    {
        m_hudRenderer.DrawText(cmd.Text, cmd.DrawArea, cmd.Alpha, cmd.DrawColorMap);
        cmd.Text.Free();
    }

    private void HandleRenderAutomapCommand(DrawWorldCommand cmd, Rectangle viewport)
    {
        if (viewport.Width == 0 || viewport.Height == 0 || cmd.World.IsDisposed)
            return;

        var viewSector = cmd.World.ToSubsector(cmd.Camera.PositionInterpolated.X, cmd.Camera.PositionInterpolated.Y).Sector;
        var transferHeightsView = TransferHeights.GetView(viewSector, cmd.Camera.PositionInterpolated.Z);

        m_renderInfo.Set(cmd.Camera, cmd.GametickFraction, viewport, cmd.ViewerEntity, cmd.DrawAutomap,
            cmd.AutomapOffset, cmd.AutomapScale, m_config.Render, viewSector, transferHeightsView, false, false, false, false);

        m_automapRenderer.Render(cmd.World, m_renderInfo);
    }

    private bool ConsumeSectorColorFetchChange()
    {
        var sectorColorChange = m_sectorColor.ConsumeChangeTrue();
        var sectorFogChange = m_sectorFog.ConsumeChangeTrue();
        return sectorColorChange || sectorFogChange;
    }

    private void HandleRenderWorldCommand(DrawWorldCommand cmd, Rectangle viewport)
    {
        if (viewport.Width == 0 || viewport.Height == 0 || cmd.World.IsDisposed)
            return;

        var viewSector = cmd.World.ToSubsector(cmd.Camera.PositionInterpolated.X, cmd.Camera.PositionInterpolated.Y).Sector;
        var transferHeightsView = TransferHeights.GetView(viewSector, cmd.Camera.PositionInterpolated.Z);

        m_renderInfo.Set(cmd.Camera, cmd.GametickFraction, viewport, cmd.ViewerEntity, cmd.DrawAutomap,
            cmd.AutomapOffset, cmd.AutomapScale, m_config.Render, viewSector, transferHeightsView,
            m_archiveCollection.BrightMapFetched, m_sectorColor.Current, m_sectorFog.Current, ConsumeSectorColorFetchChange());
        m_renderInfo.Uniforms = GetShaderUniforms(m_config, m_renderInfo, m_blackColorMapIndex);

        if (m_renderInfo.Uniforms.SectorFog && m_renderInfo.Uniforms.ViewBlendFogSectorIndex != ShaderUniforms.NoViewBlendSectorIndex)
            SetGlobalViewFog(m_renderInfo.Uniforms.ViewBlendFogSectorIndex);

        if (m_renderInfo.Options.SectorColorFetchChange)
            RecreateWorldShaderPrograms(m_renderInfo.Options);

        DrawHudImagesIfAnyQueued(viewport, m_renderInfo.Uniforms);

        if (ShaderVars.ReversedZ)
        {
            GL.ClipControl(ClipOrigin.LowerLeft, ClipDepthMode.ZeroToOne);
            GL.DepthFunc(DepthFunction.Greater);
            GL.Enable(EnableCap.DepthTest);
            GL.ClearDepth(0.0);
            // WorldLayer.RenderWorld issues ctx.ClearDepth() before HandleRenderWorldCommand while
            // ClearDepth is restored to 1.0 for 2D/UI passes; re-clear depth to 0.0 for Reversed-Z.
            m_worldFramebuffer.Bind();
            GL.DepthMask(true);
            GL.Clear(ClearBufferMask.DepthBufferBit);
        }

        m_lastDrawWorldCmd = cmd;
        UpdateBuffers();
        m_worldRenderer.Render(cmd.World, m_renderInfo, m_worldFramebuffer);

        if (ShaderVars.ReversedZ)
        {
            GL.ClipControl(ClipOrigin.LowerLeft, ClipDepthMode.NegativeOneToOne);
            GL.DepthFunc(DepthFunction.Less);
            GL.Disable(EnableCap.DepthTest);
            GL.ClearDepth(1.0);
        }

        m_customPostProcessRenderer.Apply(cmd.World, m_worldFramebuffer);
    }

    private static void HandleViewportCommand(ViewportCommand viewportCommand, out Rectangle viewport)
    {
        Vec2I offset = viewportCommand.Offset;
        Dimension dimension = viewportCommand.Dimension;
        viewport = new Rectangle(offset.X, offset.Y, dimension.Width, dimension.Height);

        GL.Viewport(offset.X, offset.Y, dimension.Width, dimension.Height);
    }

    private void DrawHudImagesIfAnyQueued(Rectangle viewport, ShaderUniforms uniforms)
    {
        // Bind main buffer for fuzz refraction sampling when player has partial invisibility
        if (m_virtualFramebuffer != null)
        {
            GL.ActiveTexture(BindTextures.OpaqueTexture);
            GL.BindTexture(TextureTarget.Texture2D, m_virtualFramebuffer.ColorAttachment0.Name);
        }
        m_hudRenderer.Render(viewport, m_mainFramebuffer.Dimension, m_virtualFramebuffer?.Dimension ?? m_mainFramebuffer.Dimension, uniforms);
        m_hudRenderer.Clear();
    }

    private void BlitToScreenshotBuffer()
    {
        var screenshotDimension = m_screenshotFramebuffer.Dimension;
        var virtualDimension = m_worldFramebuffer.Dimension;
        float scaleX = Math.Min(screenshotDimension.AspectRatio / virtualDimension.AspectRatio, 1.0f);
        int sourceWidth = (int)(virtualDimension.Width * scaleX);
        int offsetX = (virtualDimension.Width - sourceWidth) / 2;

        m_screenshotFramebuffer.BindDraw();
        m_worldFramebuffer.BindRead();
        GL.ClearColor(0, 0, 0, 1);
        GL.Clear(ClearBufferMask.ColorBufferBit);
        GL.BlitFramebuffer(
            offsetX, 0, offsetX + sourceWidth, virtualDimension.Height,
            0, 0, screenshotDimension.Width, screenshotDimension.Height,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
    }

    private void DrawVirtualFramebufferToMain()
    {
        if (m_worldFramebuffer == m_mainFramebuffer || m_virtualFramebuffer == null)
            return;

        m_mainFramebuffer.Bind();
        UpdateVirtualTextureFilter(m_virtualFramebuffer);

        ScissorLetterBox(true, null);

        GL.Clear(ClearBufferMask.DepthBufferBit);

        bool hdrExpand = false;
        float boost = 0.0f;
        float maxRatio = 1.0f;
        if (IsHdrPipelineActive && m_renderedWorldThisFrame && Window.PresentationSurface is { } surface)
        {
            boost = (float)m_config.Window.HdrHighlightBoost.Value;
            if (boost > 0.001f)
            {
                var info = surface.DisplayInfo;
                var (paperWhite, peak, allowExpansion) = HdrColorMath.ResolveEffectiveLuminance(
                    info.IsHdrEnabled,
                    m_config.Window.HdrPaperWhite.Value,
                    m_config.Window.HdrPeakBrightness.Value,
                    info.SdrWhiteNits,
                    info.MaxLuminanceNits);
                if (allowExpansion)
                {
                    maxRatio = peak / MathF.Max(1.0f, paperWhite);
                    hdrExpand = maxRatio > 1.01f;
                }
            }
        }

        m_framebufferRenderer.Render(
            m_virtualFramebuffer,
            CalculateVirtualMvp(m_virtualFramebuffer, GetVirtualDimension()),
            hdrExpand: hdrExpand,
            hdrHighlightBoost: boost,
            hdrMaxRatio: maxRatio);
    }

    public void PresentToExternalSurface(int targetFbo, Dimension targetDimension, bool isHdr, float paperWhiteNits, float peakNits)
    {
        if (m_mainFramebuffer.IsMainBackBuffer)
            return;

        m_framebufferRenderer.RenderPresent(m_mainFramebuffer, targetFbo, targetDimension, isHdr, paperWhiteNits, peakNits);
    }

    private bool ScissorLetterBox(bool clearLetterBoxes, Action? action)
    {
        if (GetNativeLetterBoxes(m_config, Window.ClientDimension, out var left, out var right))
        {
            GL.Enable(EnableCap.ScissorTest);

            if (clearLetterBoxes)
            {
                GL.Scissor(left.Min.X, left.Min.Y, left.Width, left.Height);
                GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit);

                GL.Scissor(right.Min.X, right.Min.Y, right.Width, right.Height);
                GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit);
            }

            var box = new Box2I(new Vec2I(left.Max.X, left.Min.Y), new Vec2I(right.Min.X, right.Max.Y));
            GL.Scissor(box.Min.X, box.Min.Y, box.Width, box.Height);

            action?.Invoke();

            GL.Disable(EnableCap.ScissorTest);
            return true;
        }

        action?.Invoke();
        return false;
    }

    protected virtual void Dispose(bool disposing)
    {
        if (m_disposed)
            return;

        UnRegisterWorldEvents();

        m_config.Render.PixelGapCorrection.OnChanged -= PixelGapCorrection_OnChanged;

        m_mainFramebuffer.Dispose();
        m_virtualFramebuffer?.Dispose();
        m_screenshotFramebuffer.Dispose();
        Textures.Dispose();
        m_hudRenderer.Dispose();
        m_worldRenderer.Dispose();
        m_framebufferRenderer.Dispose();
        m_customPostProcessRenderer.Dispose();
        m_automapRenderer.Dispose();
        m_transitionRenderer.Dispose();
        m_sectorLightsBuffer?.Dispose();
        m_sectorColorMapsBuffer?.Dispose();
        m_sectorFogBuffer?.Dispose();
        m_mapDataBuffer?.Dispose();
        m_lineHeightsBuffer?.Dispose();
        m_colorMapBuffer?.Dispose();

        m_disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public ref DrawCounts GetDrawCounts() => ref LastDrawCounts;

    public ref DrawCounts GetVertexCounts() => ref LastVertexCounts;
}
