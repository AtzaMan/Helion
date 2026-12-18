using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Zdoom;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Configs.Extensions;
using Helion.Util.Extensions;
using Helion.Util.Timing;
using Helion.Window;
using System;
using System.Diagnostics;

namespace Helion.Layer.IwadSelection;

public class LoadingLayer : IGameLayer
{
    private const string ModStartupTextureName = "HELION_MOD_STARTUP_SCREEN";
    private const string ModStartupNotchTextureName = "HELION_MOD_STARTUP_NOTCH";
    private const int HexenProgressX = 64;
    private const int HexenProgressY = 441;
    private const int HexenNotchWidth = 16;
    private const int HexenNotchCount = 32;
    private const int HexenBarTopOffset = 7;
    private const int HexenBarHeight = 9;

    private static readonly string Font = Constants.Fonts.Loading;
    private static readonly string[] Spinner = ["-", "\\", "|", "/"];

    private readonly ArchiveCollection m_archiveCollection;
    private readonly IConfig m_config;
    private readonly Stopwatch m_stopwatch = new();
    private readonly Stopwatch m_elapsedStopwatch = Stopwatch.StartNew();
    private int m_spinner;
    private volatile StartupScreenInfo? m_startupScreen;
    private StartupScreenInfo? m_uploadedStartupScreen;
    private volatile float m_progress;

    public string LoadingText { get; set; }
    public string LoadingImage { get; set; } = string.Empty;
    public StartupScreenInfo? StartupScreen
    {
        get => m_startupScreen;
        set => m_startupScreen = value;
    }
    public float Progress
    {
        get => m_progress;
        set => m_progress = Math.Clamp(value, 0f, 1f);
    }
    public bool AutoAnimateProgress { get; set; }
    public bool HasImage => LoadingImage.Length > 0 || m_startupScreen?.StartupImage != null;
    public bool ShowSpinner { get; set; } = true;

    public LoadingLayer(ArchiveCollection archiveCollection, IConfig config, string text)
    {
        m_archiveCollection = archiveCollection;
        m_config = config;
        LoadingText = text;
        m_stopwatch.Start();
    }

    private bool EnsureStartupTexturesUploaded(IHudRenderContext hud, StartupScreenInfo screen)
    {
        if (screen.StartupImage == null)
            return false;

        if (!ReferenceEquals(m_uploadedStartupScreen, screen))
        {
            hud.Textures.CreateOrReplaceTexture(ModStartupTextureName, ResourceNamespace.Graphics, screen.StartupImage, repeatY: false);
            if (screen.NotchImage != null)
                hud.Textures.CreateOrReplaceTexture(ModStartupNotchTextureName, ResourceNamespace.Graphics, screen.NotchImage, repeatY: false);
            m_uploadedStartupScreen = screen;
        }

        return true;
    }

    public void RenderImage(IRenderableSurfaceContext ctx, IHudRenderContext hud)
    {
        var startup = m_startupScreen;
        if (startup?.StartupImage != null && EnsureStartupTexturesUploaded(hud, startup))
        {
            hud.FillBox(new(new Vec2I(0, 0), new Vec2I(hud.Dimension.Width, hud.Dimension.Height)), startup.BackgroundColor);
            Dimension imgDim = startup.StartupImage.Dimension;
            float aspect = imgDim.Width / (float)Math.Max(1, imgDim.Height);
            hud.PushVirtualDimension(imgDim, ResolutionScale.Center, aspect);
            hud.Image(ModStartupTextureName, (0, 0, imgDim.Width, imgDim.Height));

            if (!string.IsNullOrWhiteSpace(startup.Title))
            {
                string titleFont = m_archiveCollection.GetFont(Constants.Fonts.VGA) != null
                    ? Constants.Fonts.VGA
                    : Constants.Fonts.Console;
                int titleFontSize = Math.Max(12, (int)Math.Round(imgDim.Height * (16.0 / 480.0)));
                int titleY = Math.Max(2, (int)Math.Round(imgDim.Height * (6.0 / 480.0)));
                hud.Text(startup.Title, titleFont, titleFontSize, (0, titleY), color: startup.ForegroundColor, both: Align.TopMiddle);
            }

            hud.PopVirtualDimension();
            return;
        }

        if (LoadingImage.Length == 0)
            return;
        hud.FillBox(new(new Vec2I(0, 0), new Vec2I(hud.Dimension.Width, hud.Dimension.Height)), Color.Black);
        hud.RenderFullscreenImage(LoadingImage);
    }

    public void RenderProgress(IRenderableSurfaceContext ctx, IHudRenderContext hud)
    {
        var startup = m_startupScreen;
        if (startup?.StartupImage != null && EnsureStartupTexturesUploaded(hud, startup))
        {
            Dimension imgDim = startup.StartupImage.Dimension;
            float aspect = imgDim.Width / (float)Math.Max(1, imgDim.Height);
            hud.PushVirtualDimension(imgDim, ResolutionScale.Center, aspect);

            float p = m_progress;
            if (AutoAnimateProgress)
            {
                double secs = m_elapsedStopwatch.Elapsed.TotalSeconds;
                float animated = (float)(0.12 + 0.84 * (1.0 - Math.Exp(-secs * 1.6)));
                if (animated > p)
                    p = animated;
            }
            else if (p > 0f && p < 0.96f)
            {
                // Smoothly creep between discrete loading milestones so the bar feels responsive during heavy stages
                double secs = m_elapsedStopwatch.Elapsed.TotalSeconds;
                float gentle = (float)Math.Min(0.95, p + 0.04 * (1.0 - Math.Exp(-secs * 0.5)));
                p = Math.Max(p, gentle);
            }

            int filledNotches = Math.Clamp((int)Math.Round(Math.Clamp(p, 0.04f, 1.0f) * HexenNotchCount), 1, HexenNotchCount);
            double scaleX = imgDim.Width / 640.0;
            double scaleY = imgDim.Height / 480.0;

            int barTop = (int)Math.Round((HexenProgressY + HexenBarTopOffset) * scaleY);
            int barBottom = (int)Math.Round((HexenProgressY + HexenBarTopOffset + HexenBarHeight) * scaleY);

            // Draw unfilled gray remainder slots matching Hexen / UZDoom startup bar
            if (filledNotches < HexenNotchCount)
            {
                int unfilledLeft = (int)Math.Round((HexenProgressX + filledNotches * HexenNotchWidth) * scaleX);
                int unfilledRight = (int)Math.Round((HexenProgressX + HexenNotchCount * HexenNotchWidth) * scaleX);
                hud.FillBox((unfilledLeft, barTop, unfilledRight, barBottom), new Color(92, 96, 104));
            }

            for (int i = 0; i < filledNotches; i++)
            {
                int nx = (int)Math.Round((HexenProgressX + i * HexenNotchWidth) * scaleX);
                int nx2 = (int)Math.Round((HexenProgressX + (i + 1) * HexenNotchWidth) * scaleX);
                if (startup.NotchImage != null)
                {
                    int ny = (int)Math.Round(HexenProgressY * scaleY);
                    int nh = (int)Math.Round(startup.NotchImage.Height * scaleY);
                    hud.Image(ModStartupNotchTextureName, (nx, ny, nx2, ny + nh));
                }
                else
                {
                    hud.FillBox((nx, barTop, nx2, barBottom), startup.ForegroundColor);
                }
            }

            hud.PopVirtualDimension();
            return;
        }

        int fontSize = m_config.Window.GetMenuLargeFontSize();
        int yOffset = -m_config.Window.GetMenuScaled(8);
        var dim = hud.MeasureText(LoadingText, Font, fontSize);
        if (dim.Width == 0 && dim.Height == 0)
            return;

        hud.FillBox(new(new Vec2I(0, hud.Dimension.Height - dim.Height + (yOffset * 2)), new Vec2I(hud.Dimension.Width, hud.Dimension.Height)), Color.Black, alpha: 0.7f);
        hud.Text(LoadingText, Font, fontSize, (0, yOffset), both: Align.BottomMiddle);

        if (m_stopwatch.ElapsedMilliseconds >= 80)
        {
            m_spinner = ++m_spinner % Spinner.Length;
            m_stopwatch.Restart();
        }

        if (ShowSpinner)
            hud.Text(Spinner[m_spinner], Font, fontSize, (-dim.Width / 2 - m_config.Hud.GetHudScaled(16), yOffset), both: Align.BottomMiddle);
    }

    public void HandleInput(IConsumableInput input)
    {

    }

    public void RunLogic(TickerInfo tickerInfo)
    {

    }

    public void Dispose()
    {

    }
}
