using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Layer.Worlds.StatusBar;
using Helion.Render;
using Helion.Render.Common;
using Helion.Render.Common.Context;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Texture.Fonts;
using Helion.Render.OpenGL.Util;
using Helion.Resources;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.StatusBar;
using Helion.Strings;
using Helion.Util;
using Helion.Util.Configs.Components;
using Helion.Util.Configs.Extensions;
using Helion.Util.Consoles;
using Helion.Util.Extensions;
using Helion.Util.Profiling.Timers;
using Helion.Util.Timing;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Sectors;
using Helion.World.StatusBar;
using Helion.ZScript.Runtime;
using Helion.ZScript.UI;
using System;
using System.Collections.Generic;
using static Helion.Render.Common.RenderDimensions;

namespace Helion.Layer.Worlds;

public partial class WorldLayer
{
    readonly record struct WorldMessage(string Message, float Alpha, int MessageCount);

    private const double DoomVerticalScale = (320 / 200.0) / (640 / 480.0);
    private const int MapFontSize = 12;
    private const int DebugFontSize = 8;
    private const int LeftOffset = 1;
    private const int TopOffset = 1;
    private const int MessageSpacing = 1;
    private const int FpsMessageSpacing = 2;
    private const long MessageTransitionSpan = 350L * 1000L * 1000L;
    private const ResourceNamespace SpriteLookupNamespace = ResourceNamespace.Sprites;
    private static readonly Color PickupColor = (255, 255, 128);
    private static readonly Color DamageColor = (255, 0, 0);
    private const string SmallHudFont = Constants.Fonts.Small;
    private const string LargeHudFont = Constants.Fonts.LargeHud;
    private const string FixedNumberFont = Constants.Fonts.SmallGrayFixedWidthNumbers;
    private int m_padding = 4;
    private int m_hudPaddingX;
    private int m_lastCrosshairId = -1;
    private string m_lastCrosshairPatch = string.Empty;
    private float m_scale = 1.0f;
    private float m_hudAlpha = 0.5f;
    private int m_infoFontSize = DebugFontSize;
    private int m_mapHeaderFontSize = MapFontSize;
    private Dimension m_viewport;
    private int m_renderTextCount;
    private int m_renderTextPad;
    private int m_renderFontHeight;
    private double m_renderTimeThreshold;
    private string m_hudMessageFont = SmallHudFont;
    private string m_hudInfoFont = FixedNumberFont;

    private readonly List<WorldMessage> m_messages = [];

    private readonly Dictionary<(int SpriteIndex, int Frame), string> m_weaponSpriteNameCache = [];
    private readonly List<(int Layer, FrameState State)> m_weaponLayerBuffer = [];
    private static readonly int[] s_quadIndices = [0, 1, 2, 0, 2, 3];
    private string m_renderMessageBufferString = StringBuffer.GetString();
    
    private readonly SpanString m_fpsString = new();
    private readonly SpanString m_fpsMinString = new();
    private readonly SpanString m_fpsMaxString = new();
    private readonly SpanString m_timeString = new();
    private readonly SpanString m_renderMessageSpan = new(128);
    private readonly SpanString m_hudMessageSpan = new(128);

    private readonly RenderableString m_renderFpsString;
    private readonly RenderableString m_renderFpsMinString;
    private readonly RenderableString m_renderFpsMaxString;
    private readonly RenderableString m_renderTimeString;

    private readonly RenderStat[] m_renderStats;

    private readonly List<StringSlice> m_lineWrapStrings = [];
    private ZScriptHudScreenDrawer? m_zscriptScreenDrawer;
    private readonly ZScriptVec3 m_zscriptViewPos = new();
    private bool m_lastCompactStatsMode;
    private int m_lastCompactStatsFontSize;

    private void DrawHud(HudRenderContext hudContext, IHudRenderContext hud, bool automapVisible)
    {
        int autoWidth = hud.WindowDimension.Width;
        int autoHeight = hud.WindowDimension.Height;
        if (m_config.Hud.AutoScale.Value && autoWidth > 0 && autoHeight > 0)
        {
            double autoRatio = HudView.CalculateAutoScale(autoWidth, autoHeight, m_config.Hud.AutoScaleRefWidth, m_config.Hud.AutoScaleRefHeight);
            if (Math.Abs(m_config.Hud.Scale.Value - autoRatio) > 0.01)
                m_config.Hud.Scale.Set(autoRatio);
        }

        m_scale = (float)m_config.Hud.Scale.Value;
        m_hudAlpha = 1f - (float)m_config.Hud.Transparency.Value;
        m_infoFontSize = Math.Max((int)(m_scale * DebugFontSize), 16);
        m_mapHeaderFontSize = Math.Max((int)(m_scale * MapFontSize), 20);
        m_padding = (int)(4 * m_scale);
        m_viewport = hud.Dimension;
        World.AcsExecutor.Hud.SetScreenSize(hud.Dimension.Width, hud.Dimension.Height, m_scale);
        m_hudMessageFont = m_config.Hud.MessageFont.Value == HudFont.Doom ? SmallHudFont : Constants.Fonts.Hud;
        m_hudInfoFont = m_config.Hud.InfoFont.Value == HudFont.Doom ? FixedNumberFont : Constants.Fonts.Hud;

        StatusBarLayoutDef? activeSbarLayout = GetActiveStatusBarLayout();

        StatusBarCoverage sbarCoverage = StatusBarCoverage.None;
        if (activeSbarLayout != null)
        {
            sbarCoverage = StatusBarRenderer.GetCoverage(activeSbarLayout);
        }

        hudContext.DrawColorMap = false;
        hudContext.DrawFuzz = false;
        if ((m_renderHudOptions & RenderHudOptions.Weapon) != 0)
            DrawWeapon(hud, hudContext);

        if ((m_renderHudOptions & RenderHudOptions.Crosshair) != 0 && m_config.Hud.Crosshair)
            DrawCrosshair(hud);

        if ((m_renderHudOptions & RenderHudOptions.Hud) != 0)
        {
            SetHudPadding(hud);

            bool fullAutomap = automapVisible && !m_config.Hud.AutoMap.Overlay;
            bool overlayAutomap = automapVisible && m_config.Hud.AutoMap.Overlay;

            var sbarInfo = World.ArchiveCollection.Definitions.SBarInfo;
            bool isHiddenLayout = activeSbarLayout != null &&
                                  activeSbarLayout.Name.Equals(StatusBarDefinition.HiddenLayoutName, StringComparison.OrdinalIgnoreCase);
            bool isMinimalLayout = activeSbarLayout == null ||
                                   activeSbarLayout.Name.Equals(StatusBarDefinition.MinimalLayoutName, StringComparison.OrdinalIgnoreCase);
            bool isClassicStatusBar = !isHiddenLayout && activeSbarLayout != null && !activeSbarLayout.FullscreenRender;
            bool useNormalSbar = sbarInfo.HasNormal && isClassicStatusBar;
            int statusBarVirtH = useNormalSbar && sbarInfo.ResolutionHeight > 0 ? sbarInfo.ResolutionHeight : 200;
            int statusBarHeight = useNormalSbar
                ? (sbarInfo.Height > 0 ? sbarInfo.Height : 32)
                : (activeSbarLayout != null && activeSbarLayout.Height > 0 ? activeSbarLayout.Height : 32);
            int statusBarTop = isClassicStatusBar
                ? Math.Clamp((int)Math.Floor((statusBarVirtH - statusBarHeight) * (hud.Dimension.Height / (double)statusBarVirtH)), 0, hud.Dimension.Height)
                : hud.Dimension.Height;

            int sbarBottomBarHeight = isHiddenLayout ? 0 : StatusBarRenderer.GetBottomBarHeight(activeSbarLayout);
            int acsStatusBarTop = useNormalSbar
                ? statusBarTop
                : (sbarBottomBarHeight > 0
                    ? Math.Clamp((int)Math.Floor((200 - sbarBottomBarHeight) * (hud.Dimension.Height / 200.0)), 0, hud.Dimension.Height)
                    : hud.Dimension.Height);

            if (World.ZScriptRuntime != null && World.ZScriptRuntime.TryGetCVar("screenblocks", out var sbCVar))
            {
                int desiredBlocks = isHiddenLayout ? 12 : (isClassicStatusBar ? 10 : 11);
                if (sbCVar.IntValue != desiredBlocks)
                    sbCVar.SetInt(desiredBlocks);
            }

            if (World.ZScriptRuntime != null && World.ZScriptRuntime.Events.HasRenderUnderlayHandlers)
            {
                World.ZScriptRuntime.ExternalConsoleCommandHandler ??= cmd => m_console.SubmitInputText(cmd);
                var cam = World.GetCameraPlayer();
                if (m_zscriptScreenDrawer == null)
                    m_zscriptScreenDrawer = new ZScriptHudScreenDrawer(hud, statusBarTop, World.ZScriptRuntime);
                else
                    m_zscriptScreenDrawer.Reset(hud, statusBarTop, World.ZScriptRuntime);
                m_zscriptViewPos.X = cam.Position.X;
                m_zscriptViewPos.Y = cam.Position.Y;
                m_zscriptViewPos.Z = cam.Position.Z;
                World.ZScriptRuntime.RenderUnderlay(
                    m_zscriptScreenDrawer,
                    m_zscriptViewPos,
                    cam.AngleRadians * ZScriptMath.RadToDeg,
                    -cam.PitchRadians * ZScriptMath.RadToDeg,
                    cam.RollRadians * ZScriptMath.RadToDeg,
                    m_lastTickInfo.Fraction,
                    cam);
            }

            bool hasCustomZScriptStatusBar = World.ZScriptRuntime?.HasCustomStatusBar == true;
            bool useFullscreenSbar = !hasCustomZScriptStatusBar && sbarInfo.HasFullscreen && !automapVisible && !isHiddenLayout && isMinimalLayout;
            bool visorOverlayRendered = false;
            HudOccupiedRegions activeRegions;
            if (hasCustomZScriptStatusBar)
            {
                activeRegions = HudOccupiedRegions.Empty(hud.Dimension.Height);
            }
            else if (useFullscreenSbar)
            {
                sbarInfo.RenderFullscreen(hud, World, World.GetCameraPlayer(), m_scale);
                visorOverlayRendered = sbarInfo.LastRenderedVisorOverlay;
                activeRegions = sbarInfo.LastOccupiedRegions;
            }
            else if (useNormalSbar)
            {
                if (sbarInfo.HasFullscreen && !automapVisible)
                {
                    sbarInfo.RenderVisorOnly(hud, World, World.GetCameraPlayer(), m_scale, includeMugShot: false, viewHeight: statusBarTop);
                    visorOverlayRendered = sbarInfo.LastRenderedVisorOverlay;
                }
                sbarInfo.RenderNormal(hud, World, World.GetCameraPlayer());
                activeRegions = HudOccupiedRegions.Empty(hud.Dimension.Height);
                activeRegions.BottomBarTop = statusBarTop;
            }
            else
            {
                if (sbarInfo.HasFullscreen && !automapVisible && !isHiddenLayout)
                {
                    bool layoutHasFace = (sbarCoverage & StatusBarCoverage.Face) != 0;
                    sbarInfo.RenderVisorOnly(hud, World, World.GetCameraPlayer(), m_scale, includeMugShot: !layoutHasFace, viewHeight: acsStatusBarTop);
                    visorOverlayRendered = sbarInfo.LastRenderedVisorOverlay;
                }
                DrawBottomHud(hud, automapVisible, activeSbarLayout);
                if (!isHiddenLayout && activeSbarLayout != null)
                {
                    activeRegions = hud.StatusBarRenderer.LastOccupiedRegions;
                    if (acsStatusBarTop < activeRegions.BottomBarTop)
                        activeRegions.BottomBarTop = acsStatusBarTop;
                }
                else
                {
                    activeRegions = HudOccupiedRegions.Empty(hud.Dimension.Height);
                }
            }

            bool hasTopRightObstacle = HudOccupiedRegions.HasBounds(activeRegions.TopRight);
            int topRightOffsetX = m_padding + m_hudPaddingX;
            if (hasTopRightObstacle)
            {
                int reserve = (hud.Dimension.Width - activeRegions.TopRight.Left) + m_padding;
                topRightOffsetX = Math.Max(topRightOffsetX, Math.Min(reserve, hud.Dimension.Width / 3));
            }
            bool compactStatsMode = hasTopRightObstacle || World.AcsExecutor.Hud.HasUpperRightContent(fullAutomap, overlayAutomap);

            int topRightStartY = m_padding / 2;
            int topRightY = topRightStartY;

            if ((sbarCoverage & StatusBarCoverage.FPS) == 0)
                DrawFPS(hud, ref topRightY, topRightOffsetX);

            DrawPosition(hud, ref topRightY, topRightOffsetX);

            DrawStatInfo(hud, automapVisible, (-topRightOffsetX, topRightY), ref topRightY,
                suppressStats: (sbarCoverage & StatusBarCoverage.Stats) != 0,
                suppressTime: (sbarCoverage & StatusBarCoverage.Time) != 0,
                compactMode: compactStatsMode);

            DrawProfilerStats(hud);

            bool statusBarHandlesStats = (sbarCoverage & StatusBarCoverage.Stats) != 0;
            bool topRightFree = topRightY <= topRightStartY && !hasTopRightObstacle;
            bool topLeftFree = !HudOccupiedRegions.HasBounds(activeRegions.TopLeft);
            activeRegions.CompactTopEdge = !visorOverlayRendered && statusBarHandlesStats && !automapVisible && topRightFree && topLeftFree;

            DrawHudEffects(hud);
            if (World.AcsExecutor.Hud.HasActiveContent)
            {
                World.AcsExecutor.Hud.Render(
                    hud, m_scale, fullAutomap, overlayAutomap,
                    m_config.Hud.AcsOverlayScaleMultiplier, acsStatusBarTop, activeRegions);
            }
            if (World.ZScriptRuntime != null && (World.ZScriptRuntime.Events.HasRenderOverlayHandlers || World.ZScriptRuntime.StatusBarObject != null))
            {
                World.ZScriptRuntime.ExternalConsoleCommandHandler ??= cmd => m_console.SubmitInputText(cmd);
                var cam = World.GetCameraPlayer();
                if (m_zscriptScreenDrawer == null)
                    m_zscriptScreenDrawer = new ZScriptHudScreenDrawer(hud, statusBarTop, World.ZScriptRuntime);
                else
                    m_zscriptScreenDrawer.Reset(hud, statusBarTop, World.ZScriptRuntime);
                m_zscriptViewPos.X = cam.Position.X;
                m_zscriptViewPos.Y = cam.Position.Y;
                m_zscriptViewPos.Z = cam.Position.Z;
                int zscriptHudState = isHiddenLayout ? 2 : (isClassicStatusBar ? 0 : 1);
                World.ZScriptRuntime.RenderOverlay(
                    m_zscriptScreenDrawer,
                    m_zscriptViewPos,
                    cam.AngleRadians * ZScriptMath.RadToDeg,
                    -cam.PitchRadians * ZScriptMath.RadToDeg,
                    cam.RollRadians * ZScriptMath.RadToDeg,
                    m_lastTickInfo.Fraction,
                    cam,
                    zscriptHudState);
            }
            hud.DrawPalette(false);

            bool hasCenteredMessage = false;
            long currentNanos = Ticker.NanoTime();
            lock (m_console.Messages)
            {
                var node = m_console.Messages.First;
                while (node != null)
                {
                    var msg = node.Value;
                    if (currentNanos - msg.TimeNanos > Constants.MaxMessageVisibleTimeNanos)
                        break;
                    if (msg.IsCentered)
                    {
                        hasCenteredMessage = true;
                        break;
                    }
                    node = node.Next;
                }
            }

            if (hasCenteredMessage)
                DrawCenterMessages(hud);

            if ((sbarCoverage & StatusBarCoverage.Messages) == 0)
                DrawRecentConsoleMessages(hud);

            DrawPause(hud);

            if (automapVisible && m_config.Hud.AutoMap.MapTitle && (sbarCoverage & StatusBarCoverage.MapTitle) == 0)
                DrawMapHeader(hud);

            hud.DrawPalette(true);
        }

        if ((m_renderHudOptions & RenderHudOptions.BackDrop) != 0)
        {
            var color = new Color(m_config.Hud.AutoMap.OverlayBackdropColor.Value);
            var alpha = 1 - (float)m_config.Hud.AutoMap.OverlayBackdropTransparency;
            hud.FillBox((0, 0, hud.Width, hud.Height), color, alpha: alpha);
        }
    }

    private void DrawProfilerStats(IHudRenderContext hud)
    {
        m_renderTextCount = 0;
        m_renderTextPad = 0;
        m_renderFontHeight = hud.MeasureText(" ", Constants.Fonts.Hud, m_infoFontSize).Height;
        m_renderTimeThreshold = m_config.Profiler.TimeMarkThreshold.Value;
        var showAll = m_config.Profiler.All;
        DrawRenderProfilerStats(hud, showAll);
        DrawProfileTimes(hud, showAll);
        DrawBspStats(hud);
    }

    private void DrawRenderProfilerStats(IHudRenderContext hud, bool showAll)
    {
        if (showAll || m_config.Profiler.Draw)
        {
            ref var counts = ref hud.GetRenderDrawCounts();
            RenderDrawCountLines(hud, counts, "Draw Count");
        }
        
        if (showAll || m_config.Profiler.Vertex)
        {
            ref var counts = ref hud.GetRenderVertexCounts();
            RenderDrawCountLines(hud, counts, "Vertex Count");
        }
    }

    private void DrawProfileTimes(IHudRenderContext hud, bool showAll)
    {
        var drawTotal = false;
        if (showAll || m_config.Profiler.World.Value)
        {
            var world = hud.Profiler.World;
            DrawDebugLine(hud, $"Player:            {world.TickPlayer.DisplayedMilliseconds:N2}", GetTimeColor(world.TickPlayer.DisplayedMilliseconds));
            DrawDebugLine(hud, $"Entity:            {world.TickEntity.DisplayedMilliseconds:N2}", GetTimeColor(world.TickEntity.DisplayedMilliseconds));
            m_renderTextPad++;
            drawTotal = true;
        }

        if (showAll || m_config.Profiler.Misc.Value)
        {
            DrawDebugLine(hud, $"Automap Data:      {hud.Profiler.Automap.DisplayedMilliseconds:N2}", GetTimeColor(hud.Profiler.Automap.DisplayedMilliseconds));
            DrawDebugLine(hud, $"Input:             {hud.Profiler.Input.DisplayedMilliseconds:N2}", GetTimeColor(hud.Profiler.Input.DisplayedMilliseconds));
            DrawDebugLine(hud, $"Logic:             {hud.Profiler.Logic.DisplayedMilliseconds:N2}", GetTimeColor(hud.Profiler.Logic.DisplayedMilliseconds));
            m_renderTextPad++;
            drawTotal = true;
        }

        if (showAll || m_config.Profiler.Render.Value)
        {
            var render = hud.Profiler.Render;
            DrawDebugLine(hud, $"Automap:           {render.Automap.DisplayedMilliseconds:N2}", GetTimeColor(render.Automap.DisplayedMilliseconds));
            DrawDebugLine(hud, $"Misc Layers:       {render.MiscLayers.DisplayedMilliseconds:N2}", GetTimeColor(render.MiscLayers.DisplayedMilliseconds));
            DrawDebugLine(hud, $"World:             {render.World.DisplayedMilliseconds:N2}", GetTimeColor(render.World.DisplayedMilliseconds));
            DrawDebugLine(hud, $"World Flood Fill:  {render.WorldFloodFill.DisplayedMilliseconds:N2}", GetTimeColor(render.WorldFloodFill.DisplayedMilliseconds));
            DrawDebugLine(hud, $"World Geometry:    {render.WorldGeometry.DisplayedMilliseconds:N2}", GetTimeColor(render.WorldGeometry.DisplayedMilliseconds));
            DrawDebugLine(hud, $"World Transparent: {render.WorldTransparent.DisplayedMilliseconds:N2}", GetTimeColor(render.WorldTransparent.DisplayedMilliseconds));
            DrawDebugLine(hud, $"World Traversal:   {render.WorldTraversal.DisplayedMilliseconds:N2}", GetTimeColor(render.WorldTraversal.DisplayedMilliseconds));
            DrawDebugLine(hud, $"Swap Buffers:      {render.SwapBuffers.DisplayedMilliseconds:N2}", GetTimeColor(render.SwapBuffers.DisplayedMilliseconds));
            DrawDebugLine(hud, $"Render Total:      {render.Total.DisplayedMilliseconds:N2}", GetTimeColor(render.Total.DisplayedMilliseconds));
            m_renderTextPad++;
            drawTotal = true;
        }

        if (drawTotal)
            DrawDebugLine(hud, $"Total:             {hud.Profiler.Global.DisplayedMilliseconds:N2}");
    }

    private Color GetTimeColor(double milliseconds)
    {
        if (milliseconds > m_renderTimeThreshold)
            return Color.Red;
        return Color.White;
    }

    private void DrawBspStats(IHudRenderContext hud)
    {
        if (!m_config.Profiler.AdaptiveMode.Value)
            return;

        var bspHeuristics = World.GetBspHeuristics();
        if (bspHeuristics == null)
            return;

        DrawDebugLine(hud, $"Smooth Time (us): {bspHeuristics.Info.SmoothTime}");
        DrawDebugLine(hud, $"Above Threshold: {bspHeuristics.Info.AboveThresholdCount}");
        DrawDebugLine(hud, $"Below Threshold: {bspHeuristics.Info.BelowThresholdCount}");
        DrawDebugLine(hud, $"Segs: {bspHeuristics.Info.SegCount:N0}");
        DrawDebugLine(hud, bspHeuristics.Info.UseBsp ? "BSP" : "Static", bspHeuristics.Info.UseBsp ? Color.Yellow : Color.White);
    }

    private void RenderDrawCountLines(IHudRenderContext hud, DrawCounts counts, string title)
    {
        DrawDebugLine(hud, $"HudElements:       {counts.HudElements:N0}");
        DrawDebugLine(hud, $"Skies:             {counts.Skies:N0}");
        DrawDebugLine(hud, $"FloodFillDynamic:  {counts.FloodFillDynamic:N0}");
        DrawDebugLine(hud, $"FloodFillStatic:   {counts.FloodFillStatic:N0}");
        DrawDebugLine(hud, $"GeometryDynamic:   {counts.GeometryDynamic:N0}");
        DrawDebugLine(hud, $"GeometryStatic:    {counts.GeometryStatic:N0}");
        DrawDebugLine(hud, $"Sprites:           {counts.Sprites:N0}");
        DrawDebugLine(hud, $"SpriteShadows:     {counts.SpriteShadows:N0}");
        DrawDebugLine(hud, $"Voxels:            {counts.Voxels:N0}");
        DrawDebugLine(hud, $"{title}: {counts.Total():N0} (Level: {counts.LevelTotal():N0})");
        m_renderTextPad++;
    }

    private void DrawDebugLine(IHudRenderContext hud, string text) => DrawDebugLine(hud, text, Color.White);

    private void DrawDebugLine(IHudRenderContext hud, string text, Color color)
    {
        var pad = new Vec2I(m_padding, -m_renderFontHeight * m_renderTextCount - m_padding * (m_renderTextPad + 1));
        hud.Text(text, Constants.Fonts.Hud, m_infoFontSize, pad, out _, TextAlign.Center, both: Align.BottomLeft, color: color, alpha: m_hudAlpha);
        m_renderTextCount++;
    }

    public StatusBarLayoutDef? GetActiveStatusBarLayout()
    {
        if (!WorldStatic.World.DrawHud)
            return null;
        
        var sbarDef = World.ArchiveCollection.Definitions.StatusBarDefinition;
        if (sbarDef.StatusBars.Count == 0)
            return null;

        var layoutName = m_config.Hud.StatusBarLayout.Value;
        
        if (!string.IsNullOrEmpty(layoutName))
        {
            for (int i = 0; i < sbarDef.StatusBars.Count; i++)
            {
                if (sbarDef.StatusBars[i].Name.Equals(layoutName, StringComparison.OrdinalIgnoreCase))
                    return sbarDef.StatusBars[i];
            }
        }
        
        int manualIndex = m_config.Hud.SbarHudMode.Value;
        if (manualIndex >= 0 && manualIndex < sbarDef.StatusBars.Count)
            return sbarDef.StatusBars[manualIndex];
        
        for (int i = 0; i < sbarDef.StatusBars.Count; i++)
        {
            if (!sbarDef.StatusBars[i].FullscreenRender) return sbarDef.StatusBars[i];
        }
        
        return sbarDef.StatusBars[0];
    }
    
    private void SetHudPadding(IHudRenderContext hud)
    {
        var box = GetNativeDrawBox();
        if (m_config.Hud.Width == 0)
        {
            m_hudPaddingX = Math.Max(0, box.Left);
            return;
        }

        var scale = GetDoomScale(hud, out _);
        var width = m_config.Hud.Width.Value * 320.0 * scale.X;
        m_hudPaddingX = Math.Max((hud.Dimension.Width - (int)width) / 2, 0);
        m_hudPaddingX = Math.Max(m_hudPaddingX, box.Left);
    }

    private void DrawMapHeader(IHudRenderContext hud)
    {
        float doomScale = hud.Dimension.Height / 200f;
        int padding = (int)(2 * m_scale);
        Vec2I pos = new(padding + m_hudPaddingX, -padding);
        
        var activeLayout = GetActiveStatusBarLayout();
        int barHeight = StatusBarRenderer.GetBottomBarHeight(activeLayout);
        int offsetY = barHeight > 0 ? (int)(barHeight * doomScale) : 0;
        pos.Y -= offsetY;

        string text = World.MapInfo.GetDisplayNameWithPrefix(World.ArchiveCollection.Language);
        hud.Text(text, m_hudMessageFont, m_mapHeaderFontSize, pos, both: Align.BottomLeft);
    }

    private void DrawPause(IHudRenderContext hud)
    {
        if (!WorldStatic.World.DrawPause)
            return;

        hud.DoomVirtualResolution(m_virtualDrawPauseAction, hud);
    }

    private void VirtualDrawPause(IHudRenderContext hud)
    {
        hud.Image("M_PAUSE", (0, 8), both: Align.TopMiddle);
    }

    private void DrawStatInfo(IHudRenderContext hud, bool automapVisible, Vec2I start, ref int topRightY,
        bool suppressStats = false, bool suppressTime = false, bool compactMode = false)
    {
        if (!m_config.Hud.ShowStats && (!automapVisible || !m_config.Hud.AutoMap.ShowStats))
            return;

        int rightOffsetX = start.X < 0 ? -start.X : m_padding + m_hudPaddingX;
        start.X = -rightOffsetX;
        int fontSize = compactMode ? Math.Max(10, (int)Math.Round(m_infoFontSize * 0.72)) : m_infoFontSize;
        bool forceUpdate = m_lastCompactStatsMode != compactMode || m_lastCompactStatsFontSize != fontSize;
        m_lastCompactStatsMode = compactMode;
        m_lastCompactStatsFontSize = fontSize;

        Vec2I labelPos = start;

        if (!suppressStats)
        {
            var align = Align.TopRight;

            if (HasTicks || forceUpdate)
            {
                for (int i = 0; i < m_renderStats.Length; i++)
                {
                    var renderStat = m_renderStats[i];
                    renderStat.String.Clear();
                    (int current, int max) = renderStat.GetValues(World);
                    renderStat.String = AppendStatString(renderStat.String, current, max, compact: compactMode);
                    string label = compactMode ? renderStat.ShortLabel : renderStat.Label;
                    renderStat.RenderLabel = SetRenderableString(label, renderStat.RenderLabel, m_hudInfoFont, fontSize, useDoomScale: false, forceUpdate: forceUpdate);
                    renderStat.RenderValue = SetRenderableString(renderStat.String.AsSpan(), renderStat.RenderValue, m_hudInfoFont, fontSize,
                        GetStatColor(current, max), useDoomScale: false, forceUpdate: forceUpdate);
                }
            }

            if (compactMode)
            {
                int curX = start.X;
                int lineHeight = 0;
                int itemGap = Math.Max(8, (fontSize * 3) / 4);
                for (int i = m_renderStats.Length - 1; i >= 0; i--)
                {
                    var renderStat = m_renderStats[i];
                    if (!renderStat.ShouldRender(World))
                        continue;

                    hud.Text(renderStat.RenderValue, (curX, labelPos.Y), both: align, alpha: m_hudAlpha);
                    curX -= renderStat.RenderValue.DrawArea.Width;
                    hud.Text(renderStat.RenderLabel, (curX, labelPos.Y), both: align, alpha: m_hudAlpha);
                    curX -= renderStat.RenderLabel.DrawArea.Width + itemGap;
                    lineHeight = Math.Max(lineHeight, Math.Max(renderStat.RenderLabel.DrawArea.Height, renderStat.RenderValue.DrawArea.Height));
                }

                if (lineHeight > 0)
                    labelPos.Y += lineHeight + Math.Max(2, m_padding / 3);
            }
            else
            {
                int maxValueWidth = 0;
                for (int i = 0; i < m_renderStats.Length; i++)
                    maxValueWidth = Math.Max(m_renderStats[i].RenderValue.DrawArea.Width, maxValueWidth);

                labelPos.X = -(maxValueWidth + rightOffsetX);
                for (int i = 0; i < m_renderStats.Length; i++)
                {
                    var renderStat = m_renderStats[i];
                    if (!renderStat.ShouldRender(World))
                        continue;
                    hud.Text(renderStat.RenderLabel, labelPos, both: align, alpha: m_hudAlpha);
                    labelPos.Y += renderStat.RenderLabel.DrawArea.Height;
                }

                labelPos = start;

                for (int i = 0; i < m_renderStats.Length; i++)
                {
                    var renderStat = m_renderStats[i];
                    if (!renderStat.ShouldRender(World))
                        continue;
                    hud.Text(renderStat.RenderValue, labelPos, both: align, alpha: m_hudAlpha);
                    labelPos.Y += renderStat.RenderValue.DrawArea.Height;
                }
                labelPos.Y += m_padding;
            }
        }

        if (!suppressTime)
        {
            if (HasTicks || forceUpdate)
            {
                TimeSpan ts = TimeSpan.FromSeconds(World.LevelTime / 35);
                m_timeString.Clear();
                m_timeString.Append(ts.Hours, 2);
                m_timeString.Append(':');
                m_timeString.Append(ts.Minutes, 2);
                m_timeString.Append(':');
                m_timeString.Append(ts.Seconds, 2);

                SetRenderableString(m_timeString.AsSpan(), m_renderTimeString, m_hudInfoFont, fontSize, useDoomScale: false, forceUpdate: forceUpdate);
            }

            hud.Text(m_renderTimeString, (start.X, labelPos.Y), both: Align.TopRight, alpha: m_hudAlpha);
            labelPos.Y += m_renderTimeString.DrawArea.Height;
        }

        topRightY = labelPos.Y;
    }

    private static SpanString AppendStatString(SpanString str, int current, int max, bool compact = false)
    {
        str.Append(current);
        if (max == int.MinValue)
            return str;
        str.Append(compact ? "/" : " / ");
        str.Append(max);
        return str;
    }

    private Box2I GetNativeDrawBox()
    {
        if (Renderer.GetNativeLetterBoxes(m_config, m_viewport, out var left, out var right))
            return new Box2I(new Vec2I(left.Max.X, left.Min.Y), new Vec2I(right.Min.X, right.Max.Y));

        return new Box2I(new Vec2I(0, 0), new Vec2I(m_viewport.Width, m_viewport.Height));
    }

    private void DrawHudEffects(IHudRenderContext hud)
    {
        if (!WorldStatic.World.DrawHud)
            return;

        bool paletteHandlesVanilla = ShaderVars.PaletteColorMode && !m_config.Window.PaletteTrueColorOverlay;
        var box = GetNativeDrawBox();

        if (Player.Inventory.TryGetBlendedPowerupColor(
                (float)m_config.Game.BerserkIntensity.Value,
                (float)m_config.Game.RadSuitIntensity.Value,
                out Color blendedColor,
                out float blendedAlpha,
                excludeVanillaPaletteTypes: paletteHandlesVanilla))
        {
            hud.Clear(box, blendedColor, blendedAlpha);
        }

        if (m_config.Render.AlternativeInvulnerabilityOverlay)
        {
            var invuln = Player.Inventory.GetPowerup(PowerupType.Invulnerable);
            if (invuln is { EffectType: PowerupEffectType.ColorMap, IsInverseColorMap: true, DrawEffectActive: true, DrawPowerupEffect: true })
            {
                var customColor = m_config.Render.AlternativeInvulnerabilityColor.Value;
                hud.Clear(box, new Color((byte)customColor.X, (byte)customColor.Y, (byte)customColor.Z), 0.15f);
            }
        }

        if (paletteHandlesVanilla)
            return;

        if (Player.BonusCount > 0)
        {
            const float PickupScaleAmount = 3f;
            var pickupScale = (Player.BonusCount + 7) / PickupScaleAmount;
            pickupScale *= 1 / PickupScaleAmount;
            hud.Clear(box, PickupColor, Math.Min(pickupScale, 0.2f));
        }

        if (Player.DamageCount > 0)
        {
            const float DamageScaleAmount = 8f;
            var damageScale = Math.Min(Player.DamageCount + 7, 100) / DamageScaleAmount;
            damageScale *= 1 / DamageScaleAmount;
            hud.Clear(box, DamageColor, Math.Min(damageScale, 0.89f) * (float)m_config.Game.PainIntensity);
        }
    }

    private void DrawFPS(IHudRenderContext hud, ref int topRightY, int rightOffsetX)
    {
        if (!m_config.Hud.ShowFPS && !m_config.Hud.ShowMinMaxFPS)
            return;

        if (m_config.Hud.ShowFPS)
            DrawFpsValue(hud, "", m_fpsTracker.AverageFramesPerSecond, ref topRightY, rightOffsetX, m_fpsString, m_renderFpsString);

        if (m_config.Hud.ShowMinMaxFPS)
        {
            DrawFpsValue(hud, "Max ", m_fpsTracker.MaxFramesPerSecond, ref topRightY, rightOffsetX, m_fpsMaxString, m_renderFpsMaxString);
            DrawFpsValue(hud, "Min ", m_fpsTracker.MinFramesPerSecond, ref topRightY, rightOffsetX, m_fpsMinString, m_renderFpsMinString);
        }

        topRightY += m_padding;
    }

    void DrawFpsValue(IHudRenderContext hud, string prefix, double fps, ref int y, int rightOffsetX, SpanString str, RenderableString renderableString)
    {
        str.Clear();
        str.Append(prefix);
        str.Append("FPS: ");
        str.Append($"{Math.Min((int)Math.Round(fps), 9999),4:####}");

        SetRenderableString(str.AsSpan(), renderableString, m_hudInfoFont, m_infoFontSize, useDoomScale: false);
        hud.Text(renderableString, (-rightOffsetX, y), both: Align.TopRight, alpha: m_hudAlpha);

        y += renderableString.DrawArea.Height + FpsMessageSpacing;
    }

    private void DrawPosition(IHudRenderContext hud, ref int topRightY, int rightOffsetX)
    {
        if (!Player.Cheats.IsCheatActive(Helion.World.Cheats.CheatType.ShowPosition))
            return;

        var player = Player.World.GetCameraPlayer();
        var velocity = player.CalcLastVelocity();
        DrawCoordinate(hud, "X", player.Position.X, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "Y", player.Position.Y, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "Z", player.Position.Z, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "A", player.AngleRadians % Math.PI * 180 / MathHelper.Pi, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "P", player.PitchRadians % Math.PI * 180 / MathHelper.Pi, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "VX", velocity.X, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "VY", velocity.Y, ref topRightY, rightOffsetX);
        DrawCoordinate(hud, "VZ", velocity.Z, ref topRightY, rightOffsetX);
        topRightY += m_padding;
    }

    void DrawCoordinate(IHudRenderContext hud, string axis, double position, ref int y, int rightOffsetX)
    {
        hud.Text($"{axis}: {Math.Floor(position * 10000) / 10000,9:#####.000}", FixedNumberFont, m_infoFontSize,
            (-rightOffsetX, y), out Dimension area, TextAlign.Right, both: Align.TopRight,
            color: Color.White, alpha: m_hudAlpha);
        y += area.Height + FpsMessageSpacing;
    }

        
    private void DrawBottomHud(IHudRenderContext hud, bool automapVisible, StatusBarLayoutDef? activeLayout)
    {
        if (!WorldStatic.World.DrawHud)
            return;

        if (activeLayout == null) 
            return;

        bool isWidescreen = hud.WindowDimension.AspectRatio > 4.0f / 3.0f;
        bool isCompact = hud.WindowDimension.AspectRatio < 4.0f / 3.0f;
        int fps = (int)Math.Round(m_fpsTracker.AverageFramesPerSecond);

        SpanString? consoleMsg = null;
        var msg = m_console.GetFirstMessageNotCentered();
        if (msg != null && Ticker.NanoTime() - msg.TimeNanos < Constants.MaxMessageVisibleTimeNanos)
        {
            if (msg.StackCount > 1)
            {
                var worldMsg = new WorldMessage(msg.Message, 1.0f, msg.StackCount);
                consoleMsg = GetRenderMessageWithCount(worldMsg, m_hudMessageSpan);
            }
            else
            {
                m_hudMessageSpan.Clear();
                m_hudMessageSpan.Append(msg.Message);
                consoleMsg = m_hudMessageSpan;
            }
        }

        var context = new StatusBarContext(World, Player, World.MapInfo, activeLayout, automapVisible, isWidescreen, isCompact, fps,
            consoleMsg, Player.Inventory.HasItemOfClass(Inventory.BackPackBaseClassName), HasTicks);
        hud.StatusBarRenderer.Draw(hud, activeLayout, context, m_hudPaddingX);
    }
    
    private void DrawWeapon(IHudRenderContext hud, HudRenderContext hudContext)
    {
        if (!WorldStatic.World.DrawHud || Player.ScriptHideWeapon)
            return;

        if (Player.AnimationWeapon != null)
        {
            // When using palette mode disable boom colormaps for weapons
            if (ShaderVars.PaletteColorMode)
                hudContext.DrawColorMap = true;
            else
                hudContext.DrawColorMap = Player.DrawInvulnerableColorMap() || Player.HasActivePowerupColorMap();
                
            IPowerup? powerup = Player.Inventory.GetPowerup(PowerupType.Invisibility);
            if (powerup is { DrawPowerupEffect: true })
                hudContext.DrawFuzz = true;

            // Push the gun sprite up based on the status bar height
            int yOffset = HudView.GetWeaponOffset(GetActiveStatusBarLayout());
            var animWeapon = Player.AnimationWeapon;
            m_weaponLayerBuffer.Clear();
            m_weaponLayerBuffer.Add((1, animWeapon.FrameState));
            if (!animWeapon.FlashState.Frame.IsNullFrame && animWeapon.FlashState.Frame.BranchType != ActorStateBranch.Stop)
                m_weaponLayerBuffer.Add((1000, animWeapon.FlashState));

            if (animWeapon.Overlays != null && animWeapon.Overlays.Count > 0)
            {
                foreach (var (layerId, ov) in animWeapon.Overlays)
                {
                    if (layerId == 1 || layerId == 1000)
                        continue;
                    if (!ov.Frame.IsNullFrame)
                        m_weaponLayerBuffer.Add((layerId, ov));
                }
            }

            if (m_weaponLayerBuffer.Count > 1)
                m_weaponLayerBuffer.Sort(static (a, b) => a.Layer.CompareTo(b.Layer));

            for (int i = 0; i < m_weaponLayerBuffer.Count; i++)
            {
                var (layerId, fs) = m_weaponLayerBuffer[i];
                Weapon.OverlayMetadata meta = animWeapon.OverlayMeta != null && animWeapon.OverlayMeta.TryGetValue(layerId, out var existingMeta)
                    ? existingMeta
                    : (layerId == 1 ? Weapon.OverlayMetadata.DefaultWeapon : Weapon.OverlayMetadata.DefaultOverlay);
                DrawHudWeapon(hud, fs, yOffset, layerId, meta);
            }

            hudContext.DrawColorMap = false;
            hudContext.DrawFuzz = false;
        }
    }

    private static short GetLightLevel(Player player)
    {
        if (Sector3D.TryGetValidViewLightSector3D(player, out var lightSector3D))
            return lightSector3D.LightLevel;

        var sector = player.Sector.GetRenderSector(player.Sector, player.Position.Z + player.ViewHeight);
        return (short)((sector.SetTransferFloorLightSector.LightLevel + sector.SetTransferCeilingLightSector.LightLevel) / 2);
    }

    private void DrawHudWeapon(IHudRenderContext hud, in FrameState frameState, int yOffset, int layerId, in Weapon.OverlayMetadata meta)
    {
        if (Player.IsChaseCamera())
            return;

        if (meta.RenderStyle == RenderStyle.None || meta.Alpha <= 0.001f)
            return;

        int spriteIndex = meta.SpriteIndexOverride >= 0 ? meta.SpriteIndexOverride : frameState.Frame.SpriteIndex;
        int frameNum = meta.FrameOverride >= 0 ? meta.FrameOverride : frameState.Frame.Frame;

        if (spriteIndex == World.ArchiveCollection.EntityFrameTable.InvisibleSpriteIndex)
            return;
        if (meta.SpriteIndexOverride < 0 && frameState.Frame.IsInvisible)
            return;

        // Skip 2D weapon sprite when rendered as a 3D HUD voxel model in the world perspective pass
        if (layerId == 1 && m_config.Render.Voxels &&
            World.ArchiveCollection.Voxels.GetVoxel(spriteIndex, frameNum) != null)
            return;

        string sprite = GetHudWeaponSpriteString(frameState, spriteIndex, frameNum);
        if (string.IsNullOrEmpty(sprite))
            return;

        if (!hud.Textures.TryGet(sprite, out var handle, SpriteLookupNamespace))
            return;

        if (!hud.ArchiveCollection.TryGetWeaponFullBrightLookup(frameState.Frame, sprite, out var brightmap))
            brightmap = hud.ArchiveCollection.GetBrightmapFor(sprite, ResourceNamespace.Sprites);
        
        int lightLevel;
        int colorMapIndex;
        bool disableFullbright = brightmap?.DisableFullbright == true;
        if ((frameState.Frame.Properties.Bright && !disableFullbright) || Player.DrawFullBright())
        {
            lightLevel = 255;
            colorMapIndex = 0;
        }
        else
        {
            int extraLight = Player.GetExtraLightRender();
            lightLevel = GetLightLevel(Player);
            colorMapIndex = GLHelper.ColorMapIndex(lightLevel, extraLight);
            lightLevel = GLHelper.DoomLightLevelToColor(lightLevel, extraLight);
        }

        if (Player.HasLightAmp())
            colorMapIndex = Constants.ColorMapIndex.LightAmp;

        var camera = World.GetCameraPlayer().GetCamera(m_lastTickInfo.Fraction);
        var colorMixUniforms = Renderer.GetColorMix(Player, camera);
        var colorMix = colorMixUniforms.Global;

        if (colorMixUniforms.Sector != Vec3F.One)
            colorMix = colorMixUniforms.Sector;

        Color lightLevelColor =
            ((byte)Math.Min(lightLevel * colorMix.X, 255),
            (byte)Math.Min(lightLevel * colorMix.Y, 255),
            (byte)Math.Min(lightLevel * colorMix.Z, 255));

        Vec2D texScale = handle.TextureScale;
        var offset = (Math.Abs(texScale.X - 1.0) > 1e-6 || Math.Abs(texScale.Y - 1.0) > 1e-6)
            ? new Vec2I((int)Math.Round(handle.Offset.X * texScale.X), (int)Math.Round(handle.Offset.Y * texScale.Y))
            : handle.Offset;
        offset.Y += yOffset;
        offset = TranslateDoomOffset(offset);
        var hudBox = GetInterpolatePlayerWeaponBox(hud, handle, offset, layerId, meta);

        bool flagFlip = (meta.Flags & (Weapon.PsprFlagFlip | Weapon.PsprFlagMirror)) != 0;
        bool flipX = layerId == 1 ? (Player.WeaponFlipX ^ flagFlip) : flagFlip;
        float alpha = ((meta.Flags & (Weapon.PsprFlagAlpha | Weapon.PsprFlagForceAlpha)) != 0 || meta.Alpha < 0.999f)
            ? Math.Clamp(meta.Alpha, 0f, 1f)
            : 1f;

        if (Math.Abs(meta.Rotation) > 0.01)
        {
            DrawRotatedHudWeapon(hud, sprite, hudBox, meta.Pivot, meta.Rotation, lightLevelColor, alpha, flipX);
            return;
        }

        hud.Image(sprite, hudBox, color: lightLevelColor, alpha: alpha, colorMapIndex: colorMapIndex, resourceNamespace: SpriteLookupNamespace, brightmap: brightmap, flipX: flipX);
    }

    private static void DrawRotatedHudWeapon(IHudRenderContext hud, string sprite, HudBox hudBox, Vec2D pivot,
        double rotationDegrees, Color color, float alpha, bool flipX)
    {
        float x0 = hudBox.Min.X;
        float y0 = hudBox.Min.Y;
        float x1 = hudBox.Max.X;
        float y1 = hudBox.Max.Y;
        float px = x0 + (x1 - x0) * (float)Math.Clamp(pivot.X, 0.0, 1.0);
        float py = y0 + (y1 - y0) * (float)Math.Clamp(pivot.Y, 0.0, 1.0);

        double rad = -rotationDegrees * (Math.PI / 180.0);
        float cos = (float)Math.Cos(rad);
        float sin = (float)Math.Sin(rad);

        static Vec2F Rotate(float x, float y, float cx, float cy, float c, float s)
        {
            float dx = x - cx;
            float dy = y - cy;
            return new Vec2F(cx + dx * c - dy * s, cy + dx * s + dy * c);
        }

        Vec2F[] positions =
        [
            Rotate(x0, y0, px, py, cos, sin),
            Rotate(x1, y0, px, py, cos, sin),
            Rotate(x1, y1, px, py, cos, sin),
            Rotate(x0, y1, px, py, cos, sin)
        ];

        float u0 = flipX ? 1f : 0f;
        float u1 = flipX ? 0f : 1f;
        Vec2F[] uvs =
        [
            new Vec2F(u0, 0f),
            new Vec2F(u1, 0f),
            new Vec2F(u1, 1f),
            new Vec2F(u0, 1f)
        ];

        hud.TexturedTriangles(sprite, positions, uvs, s_quadIndices, SpriteLookupNamespace, color: color, alpha: alpha);
    }

    private HudBox GetInterpolatePlayerWeaponBox(IHudRenderContext hud, IRenderableTextureHandle handle, Vec2I offset,
        int layerId, in Weapon.OverlayMetadata meta)
    {
        bool addBob = (meta.Flags & Weapon.PsprFlagAddBob) != 0 && !Player.WeaponNoBob;
        Vec2D prevWeaponOffset;
        Vec2D weaponOffset;

        if (layerId == 1)
        {
            prevWeaponOffset = Player.PrevWeaponOffset;
            weaponOffset = Player.WeaponOffset;
        }
        else
        {
            prevWeaponOffset = meta.PrevOffset;
            weaponOffset = meta.Offset;
            if ((meta.Flags & Weapon.PsprFlagAddWeapon) != 0)
            {
                prevWeaponOffset += Player.PrevWeaponOffset;
                weaponOffset += Player.WeaponOffset;
            }
        }

        if (addBob)
        {
            prevWeaponOffset += Player.PrevWeaponBobOffset;
            weaponOffset += Player.WeaponBobOffset;
        }

        double w = handle.Dimension.Width * handle.TextureScale.X;
        double h = handle.Dimension.Height * handle.TextureScale.Y;
        double sx = meta.Scale.X;
        double sy = meta.Scale.Y;
        double scaledW = w;
        double scaledH = h;
        double scaleShiftX = 0.0;
        double scaleShiftY = 0.0;
        if (Math.Abs(sx - 1.0) > 0.0001 || Math.Abs(sy - 1.0) > 0.0001)
        {
            double pivotLocalX = (meta.Pivot.X >= 0.0 && meta.Pivot.X <= 1.0) ? w * meta.Pivot.X : meta.Pivot.X;
            double pivotLocalY = (meta.Pivot.Y >= 0.0 && meta.Pivot.Y <= 1.0) ? h * meta.Pivot.Y : meta.Pivot.Y;
            scaleShiftX = pivotLocalX * (1.0 - sx);
            scaleShiftY = pivotLocalY * (1.0 - sy);
            scaledW = w * sx;
            scaledH = h * sy;
        }

        double frac = m_lastTickInfo.Fraction;
        double interpX = offset.X + prevWeaponOffset.X + (weaponOffset.X - prevWeaponOffset.X) * frac + scaleShiftX;
        double interpY = offset.Y + prevWeaponOffset.Y + (weaponOffset.Y - prevWeaponOffset.Y) * frac + scaleShiftY;
        return ComputeWeaponHudBox(hud.Dimension, interpX, interpY, scaledW, scaledH);
    }

    public static HudBox ComputeWeaponHudBox(Dimension viewport, double x, double y, double width, double height)
    {
        Vec2D scale = GetDoomScale(viewport, out double centeredOffsetX);
        int minX = (int)Math.Round(x * scale.X + centeredOffsetX, MidpointRounding.AwayFromZero);
        int minY = (int)Math.Round(y * scale.Y, MidpointRounding.AwayFromZero);
        int maxX = (int)Math.Round((x + width) * scale.X + centeredOffsetX, MidpointRounding.AwayFromZero);
        int maxY = (int)Math.Round((y + height) * scale.Y, MidpointRounding.AwayFromZero);
        return new HudBox((minX, minY), (maxX, maxY));
    }

    private static Vec2D GetDoomScale(Dimension dimension, out double centeredOffsetX)
    {
        var virtualDimensions = new Dimension(320, 200);
        if (dimension == virtualDimensions)
        {
            centeredOffsetX = 0;
            return new Vec2D(1, 1);
        }

        double viewWidth = dimension.Height * Constants.DoomVirtualAspectRatio;
        double scaleWidth = viewWidth / virtualDimensions.Width;
        double scaleHeight = dimension.Height / (double)virtualDimensions.Height;
        var scale = new Vec2D(scaleWidth, scaleHeight);
        centeredOffsetX = (dimension.Width - virtualDimensions.Width * scale.X) * 0.5;
        return scale;
    }

    private static Vec2D GetDoomScale(IHudRenderContext ctx, out int centeredOffsetX)
    {
        var scale = GetDoomScale(ctx.Dimension, out double offsetX);
        centeredOffsetX = (int)offsetX;
        return scale;
    }

    private string GetHudWeaponSpriteString(in FrameState frameState, int spriteIndex, int frameNum)
    {
        var key = (spriteIndex, frameNum);
        if (m_weaponSpriteNameCache.TryGetValue(key, out string? cached))
            return cached;

        string? spriteName = spriteIndex == frameState.Frame.SpriteIndex
            ? frameState.Frame.Sprite
            : World.ArchiveCollection.EntityFrameTable.GetSpriteName(spriteIndex);
        if (string.IsNullOrEmpty(spriteName))
            return string.Empty;

        string sprite = $"{spriteName}{(char)(frameNum + 'A')}0";
        m_weaponSpriteNameCache[key] = sprite;
        return sprite;
    }
    
    private void DrawCrosshair(IHudRenderContext hud)
    {
        if (Player.IsChaseCamera())
            return;

        int Width = Math.Max((int)(1 * m_scale), 1);
        int HalfWidth = Math.Max(Width / 2, 1);
        int Length = (int)(5 * m_scale * m_config.Hud.CrosshairScale.Value);

        var target = Player.CrosshairTarget.Get();
        bool hasTarget = target != null;
        bool shouldShrink = m_config.Hud.CrosshairTargetShrink.Value && hasTarget;
        int crosshairLength = shouldShrink ? (int)(Length * 0.8f) : Length;
        bool scriptHealthGradient = World.ZScriptRuntime != null &&
            World.ZScriptRuntime.TryGetCVar("crosshairhealth", out var chHealthCvar) &&
            chHealthCvar.IntValue > 0;
        Color color = ComputeCrosshairColor(m_config.Hud, Player, target, scriptHealthGradient);

        int totalCrosshairLength = crosshairLength * 2;
        if (Width == 1)
            totalCrosshairLength += 1;

        Vec2I center = m_viewport.Vector / 2;
        center -= HudView.GetViewPortOffset(GetActiveStatusBarLayout(), m_viewport);

        // General-purpose ZDoom custom weapon crosshairs (A_SetCrosshair / Weapon.Crosshair -> XHAIRB<n> / XHAIRS<n>).
        // GZDoom 4.12+ uses negative values (e.g. A_SetCrosshair(-1)) to hide the crosshair during scopes, reloads, or melee.
        if (Player.ScriptCrosshair < 0)
            return;

        int customCrosshairId = Player.ScriptCrosshair > 0
            ? Player.ScriptCrosshair
            : (Player.Weapon?.Definition.Properties.Weapons.Crosshair ?? 0);
        if (customCrosshairId < 0)
            return;
        if (customCrosshairId > 0 && TryDrawCustomCrosshair(hud, customCrosshairId, center, shouldShrink, color))
            return;

        Vec2I horizontal = center - new Vec2I(crosshairLength, HalfWidth);
        Vec2I vertical = center - new Vec2I(HalfWidth, crosshairLength);

        if (Width == 1)
        {
            vertical.X += 1;
            horizontal.Y += 1;
        }
        else
        {
            HalfWidth *= 2;
        }

        float alpha = 1f - (float)m_config.Hud.CrosshairTransparency;
        var lengthFraction = totalCrosshairLength;
        switch (m_config.Hud.CrosshairType.Value)
        {
            case CrosshairStyle.Cross1:
                lengthFraction /= 3;
                hud.FillBox((horizontal.X, horizontal.Y, horizontal.X + lengthFraction, horizontal.Y + HalfWidth), color, alpha: alpha);
                hud.FillBox((horizontal.X + totalCrosshairLength - lengthFraction, horizontal.Y, horizontal.X + totalCrosshairLength, horizontal.Y + HalfWidth), color, alpha: alpha);
                hud.FillBox((vertical.X, vertical.Y, vertical.X + HalfWidth, vertical.Y + lengthFraction), color, alpha: alpha);
                hud.FillBox((vertical.X, vertical.Y + totalCrosshairLength - lengthFraction, vertical.X + HalfWidth, vertical.Y + totalCrosshairLength), color, alpha: alpha);
                break;
            case CrosshairStyle.Cross2:
                lengthFraction = lengthFraction / 2 - 2;
                hud.FillBox((horizontal.X, horizontal.Y, horizontal.X + lengthFraction, horizontal.Y + HalfWidth), color, alpha: alpha);
                hud.FillBox((horizontal.X + totalCrosshairLength - lengthFraction, horizontal.Y, horizontal.X + totalCrosshairLength, horizontal.Y + HalfWidth), color, alpha: alpha);
                hud.FillBox((vertical.X, vertical.Y, vertical.X + HalfWidth, vertical.Y + lengthFraction), color, alpha: alpha);
                hud.FillBox((vertical.X, vertical.Y + totalCrosshairLength - lengthFraction, vertical.X + HalfWidth, vertical.Y + totalCrosshairLength), color, alpha: alpha);
                break;
            case CrosshairStyle.Cross3:
                hud.FillBox((horizontal.X, horizontal.Y, horizontal.X + totalCrosshairLength, horizontal.Y + HalfWidth), color, alpha: alpha);
                hud.FillBox((vertical.X, vertical.Y, vertical.X + HalfWidth, vertical.Y + totalCrosshairLength), color, alpha: alpha);
                break;
            case CrosshairStyle.Dot:
                var size = shouldShrink ? 1 : 1.5;
                totalCrosshairLength = Math.Max((int)(size * m_scale * m_config.Hud.CrosshairScale.Value), 1);
                hud.FillBox((center.X, center.Y, center.X + totalCrosshairLength, center.Y + totalCrosshairLength), color, alpha: alpha);
                break;
        }
    }

    private bool TryDrawCustomCrosshair(IHudRenderContext hud, int crosshairId, Vec2I center, bool shouldShrink, Color color)
    {
        if (crosshairId != m_lastCrosshairId)
        {
            m_lastCrosshairId = crosshairId;
            string bigName = $"XHAIRB{crosshairId}";
            if (hud.Textures.TryGet(bigName, out _, ResourceNamespace.Undefined))
            {
                m_lastCrosshairPatch = bigName;
            }
            else
            {
                string smallName = $"XHAIRS{crosshairId}";
                m_lastCrosshairPatch = hud.Textures.TryGet(smallName, out _, ResourceNamespace.Undefined)
                    ? smallName
                    : string.Empty;
            }
        }

        if (string.IsNullOrEmpty(m_lastCrosshairPatch) ||
            !hud.Textures.TryGet(m_lastCrosshairPatch, out var handle, ResourceNamespace.Undefined))
            return false;

        double scaleFactor = Math.Max(0.25, m_config.Hud.CrosshairScale.Value) * Math.Max(1.0, m_scale * 0.5);
        if (shouldShrink)
            scaleFactor *= 0.85;

        int drawW = Math.Max(4, (int)Math.Round(handle.Dimension.Width * scaleFactor));
        int drawH = Math.Max(4, (int)Math.Round(handle.Dimension.Height * scaleFactor));
        int x0 = center.X - drawW / 2;
        int y0 = center.Y - drawH / 2;
        float alpha = 1f - (float)m_config.Hud.CrosshairTransparency;
        hud.Image(m_lastCrosshairPatch, new HudBox((x0, y0), (x0 + drawW, y0 + drawH)),
            resourceNamespace: ResourceNamespace.Undefined, color: color, alpha: alpha);
        return true;
    }

    public static Color ComputeCrosshairColor(ConfigHud hudConfig, Player player, Entity? target, bool scriptHealthGradient = false)
    {
        bool hasTarget = target != null;
        Color color;
        if (hudConfig.CrosshairHealthIndicator.Value || scriptHealthGradient)
        {
            // If the crosshair color and crosshair target color are not the same, then the player clearly wants it to change color
            // if we've detected a target.  Else, render a health indicator using hue angle (240 is blue, 120 green, 0 red).
            color = hasTarget && hudConfig.CrosshairColor != hudConfig.CrosshairTargetColor
                ? ToColor(hudConfig.CrosshairTargetColor.Value)
                : GetPlayerHealthColor(player);
        }
        else
        {
            color = hasTarget ? ToColor(hudConfig.CrosshairTargetColor.Value) : ToColor(hudConfig.CrosshairColor);
        }

        if (hudConfig.CrosshairTargetHealthIndicator.Value && target != null)
            color = GetEnemyTargetColor(target);

        return color;
    }

    private static Color GetPlayerHealthColor(Player player)
    {
        int baseMaxHealth = Math.Max(100, player.Properties.Health);
        float normalized = Math.Clamp(player.Health / (float)(baseMaxHealth * 2), 0f, 1f);
        return Color.FromHSV((int)(normalized * 240f), 100, 100);
    }

    private static Color GetEnemyTargetColor(Entity entity)
    {
        int maxHealth = entity.ScriptSpawnHealthOverride > 0
            ? entity.ScriptSpawnHealthOverride
            : entity.Properties.Health;
        var normalizedHealth = Math.Clamp(entity.Health / (float)Math.Max(1, maxHealth), 0f, 1f);
        // Scale health so that lower health enemies can show red
        var scale = MathF.Pow(normalizedHealth, 0.4f);
        return Color.FromHSV((int)(normalizedHealth * 120f * scale), 100, 100);
    }

    private static Color ToColor(CrossColor c) => c switch
    {
        CrossColor.Green => Color.LawnGreen,
        CrossColor.Blue => Color.Blue,
        CrossColor.Red => Color.Red,
        CrossColor.Yellow => Color.Yellow,
        _ => Color.White
    };

    private static Color GetStatColor(int current, int total)
    {
        if (current >= total && total != int.MinValue)
            return Color.LightGreen;
        return Color.White;
    }

    private RenderableString SetRenderableString(ReadOnlySpan<char> charSpan, RenderableString renderableString, string font, int fontSize, Color? drawColor = null,
        bool useDoomScale = true, bool forceUpdate = false)
    {
        if (!HasTicks && !forceUpdate)
            return renderableString;

        renderableString.Set(charSpan, GetFontOrDefault(font),
            fontSize, drawColor: drawColor);
        if (useDoomScale)
            renderableString.DrawArea = new(renderableString.DrawArea.Width, (int)(renderableString.DrawArea.Height * DoomVerticalScale));
        return renderableString;
    }

    private bool HasTicks => m_lastTickInfo.Ticks > 0;

    private void DrawRecentConsoleMessages(IHudRenderContext hud)
    {
        int maxHudMessages = m_config.Hud.MaxMessages.Value;

        long currentNanos = Ticker.NanoTime();
        int messagesDrawn = 0;
        int dockedTopLeftBottom = World.AcsExecutor.Hud.LastDockedTopLeftBottomY;
        int offsetY = dockedTopLeftBottom > 0 ? Math.Max(TopOffset, dockedTopLeftBottom + m_padding / 2) : TopOffset;

        // We want to draw the ones that are less recent at the top first,
        // so when we iterate and see most recent to least recent, pushing
        // most recent onto the stack means when we iterate over this we
        // will draw the later ones at the top. Otherwise if we were to do
        // forward iteration without the stack, then they get drawn in the
        // reverse order and fading begins at the wrong end.

        long lastMessageTime = 0;
        lock (m_console.Messages)
        {
            LinkedListNode<ConsoleMessage>? node = m_console.Messages.First;
            while (node != null)
            {
                ConsoleMessage msg = node.Value;
                node = node.Next;
                
                if (msg.IsCentered)
                    continue;

                if (messagesDrawn >= maxHudMessages || MessageTooOldToDraw(msg, World, m_console, m_parent.OptionsLastClosedNanos))
                    break;

                long timeSinceMessage = currentNanos - msg.TimeNanos;
                if (timeSinceMessage > Constants.MaxMessageVisibleTimeNanos || m_parent.ConsoleLayer != null)
                    break;
                                
                m_messages.Add(new(msg.Message, CalculateFade(timeSinceMessage), msg.StackCount));
                messagesDrawn++;
                lastMessageTime = timeSinceMessage;
            }

            int fontSize = (int)(1.25 * hud.GetFontMaxHeight(m_hudMessageFont));
            int slideOffsetY = m_messages.Count <= 1 ? 0 : CalculateSlide(hud, lastMessageTime);
            var scale = GetDoomScale(hud, out _);
            var width = m_config.Hud.Width.Value * 320.0 * scale.X / m_scale;

            if (m_config.Hud.Width.Value == 0)
                width = hud.Dimension.Width / m_scale;

            for (int i = m_messages.Count - 1; i >= 0; i--)
            {
                var msg = m_messages[i];
                var renderMessageString = msg.Message;
                var renderMessageLength = msg.Message.Length;
                if (msg.MessageCount > 1)
                {
                    var renderMessage = GetRenderMessageWithCount(msg, m_renderMessageSpan);
                    StringBuffer.Clear(m_renderMessageBufferString);
                    m_renderMessageBufferString = StringBuffer.Append(m_renderMessageBufferString, renderMessage.AsSpan());
                    renderMessageString = m_renderMessageBufferString;
                    renderMessageLength = StringBuffer.StringLength(m_renderMessageBufferString);
                }

                ReadOnlySpan<char> renderSpan = renderMessageString.AsSpan(0, renderMessageLength);
                if (Helion.ACS.AcsHudState.HasZDoomFormatting(renderSpan))
                {
                    var coloredLines = Helion.ACS.AcsHudState.ParseColoredLines(renderSpan, Color.Red);
                    int scaledFontSize = (int)(fontSize * m_scale);
                    for (int li = 0; li < coloredLines.Count; li++)
                    {
                        var runs = coloredLines[li];
                        int curX = LeftOffset + m_hudPaddingX;
                        int lineH = scaledFontSize;
                        for (int ri = 0; ri < runs.Count; ri++)
                        {
                            string seg = runs[ri].Text;
                            if (seg.Length == 0)
                                continue;
                            hud.Text(seg, Constants.Fonts.SmallGray, fontSize, (curX, offsetY + slideOffsetY),
                                out Dimension drawArea, window: Align.TopLeft, color: runs[ri].Color, scale: m_scale, alpha: msg.Alpha * m_hudAlpha);
                            curX += drawArea.Width;
                            if (drawArea.Height > lineH)
                                lineH = drawArea.Height;
                        }
                        offsetY += lineH + MessageSpacing;
                    }
                    continue;
                }

                hud.LineWrap(renderMessageString, m_hudMessageFont, fontSize, (int)width, m_lineWrapStrings, out int _, length: renderMessageLength);

                foreach (var line in m_lineWrapStrings)
                {
                    hud.Text(line.Source.AsSpan(line.Start, line.Length), m_hudMessageFont, fontSize, (LeftOffset + m_hudPaddingX, offsetY + slideOffsetY),
                        out Dimension drawArea, window: Align.TopLeft, scale: m_scale, alpha: msg.Alpha * m_hudAlpha);
                    offsetY += drawArea.Height + MessageSpacing;
                }               
            }

            m_messages.Clear();
        }
    }

    private static SpanString GetRenderMessageWithCount(WorldMessage msg, SpanString spanString)
    {
        spanString.Clear();
        spanString.Append(msg.Message);
        spanString.Append(" (x");
        spanString.Append(msg.MessageCount);
        spanString.Append(')');
        return spanString;
    }

    private void DrawCenterMessages(IHudRenderContext hud)
    {
        ConsoleMessage? centerMsg = null;
        long currentNanos = Ticker.NanoTime();
        
        lock (m_console.Messages)
        {
            var node = m_console.Messages.First;
            while (node != null)
            {
                var msg = node.Value;

                if (currentNanos - msg.TimeNanos > Constants.MaxMessageVisibleTimeNanos)
                    break;

                if (msg.IsCentered)
                {
                    centerMsg = msg;
                    break;
                }
                node = node.Next;
            }
        }

        if (centerMsg == null)
            return;

        long timeSinceMessage = currentNanos - centerMsg.TimeNanos;
        float alpha = CalculateFade(timeSinceMessage);
        
        int yPos = m_viewport.Height / 3;

        if (Helion.ACS.AcsHudState.HasZDoomFormatting(centerMsg.Message))
        {
            var coloredLines = Helion.ACS.AcsHudState.ParseColoredLines(centerMsg.Message, Color.White);
            for (int li = 0; li < coloredLines.Count; li++)
            {
                var runs = coloredLines[li];
                int totalW = 0;
                int lineH = m_infoFontSize;
                for (int ri = 0; ri < runs.Count; ri++)
                {
                    if (runs[ri].Text.Length > 0)
                    {
                        var dim = hud.MeasureText(runs[ri].Text, Constants.Fonts.SmallGray, m_infoFontSize);
                        totalW += dim.Width;
                        if (dim.Height > lineH)
                            lineH = dim.Height;
                    }
                }
                int curX = Math.Max(2, (m_viewport.Width - totalW) / 2);
                for (int ri = 0; ri < runs.Count; ri++)
                {
                    string seg = runs[ri].Text;
                    if (seg.Length == 0)
                        continue;
                    int segW = hud.MeasureText(seg, Constants.Fonts.SmallGray, m_infoFontSize).Width;
                    if (!string.IsNullOrWhiteSpace(seg))
                        hud.Text(seg, Constants.Fonts.SmallGray, m_infoFontSize, (curX, yPos), color: runs[ri].Color, alpha: alpha * m_hudAlpha);
                    curX += segW;
                }
                yPos += lineH + MessageSpacing;
            }
            return;
        }

        hud.LineWrap(centerMsg.Message, m_hudMessageFont, m_infoFontSize, m_viewport.Width, m_lineWrapStrings, out _);

        foreach (var line in m_lineWrapStrings)
        {
            hud.Text(line.Source.AsSpan(line.Start, line.Length), m_hudMessageFont, m_infoFontSize, (0, yPos),
                out Dimension drawArea, both: Align.TopMiddle, alpha: alpha * m_hudAlpha);
            yPos += drawArea.Height + MessageSpacing;
        }
    }

    private static bool MessageTooOldToDraw(ConsoleMessage msg, WorldBase world, HelionConsole console, long optionsLastClosedNanos)
    {
        if (optionsLastClosedNanos > msg.TimeNanos)
            return true;

        return msg.TimeNanos < world.CreationTimeNanos || msg.TimeNanos < console.LastClosedNanos;
    }

    private int CalculateSlide(IHudRenderContext hud, long timeSinceMessage)
    {
        const long SlideNanoRange = Constants.MaxMessageVisibleTimeNanos - MessageTransitionSpan;
        if (timeSinceMessage < SlideNanoRange)
            return 0;

        var dim = hud.MeasureText("I", m_hudMessageFont, 8);
        double frac = 1.0 - (double)(Constants.MaxMessageVisibleTimeNanos - timeSinceMessage) / MessageTransitionSpan;
        return (int)(-(dim.Height + MessageSpacing) * frac * m_config.Hud.GetHudScaled(1));
    }

    private static float CalculateFade(long timeSinceMessage)
    {
        const long OpaqueNanoRange = Constants.MaxMessageVisibleTimeNanos - MessageTransitionSpan;
        if (timeSinceMessage < OpaqueNanoRange)
            return 1.0f;

        double fractionIntoFadeRange = (double)(timeSinceMessage - OpaqueNanoRange) / MessageTransitionSpan;
        return 1.0f - (float)fractionIntoFadeRange;
    }
}
