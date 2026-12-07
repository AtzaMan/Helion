using Helion.Geometry;
using Helion.Util.Configs.Impl;
using Helion.Util.Configs.Options;
using Helion.Util.Configs.Values;
using OpenTK.Windowing.Common;
using System;
using System.ComponentModel;
using static Helion.Util.Configs.Values.ConfigFilters;

namespace Helion.Util.Configs.Components;

public enum RenderWindowState
{
    [Description("Window")]
    Normal,
    [Description("Full Screen (exclusive)")]
    Fullscreen,
    [Description("Full Screen (borderless window)")]
    BorderlessFullscreenWindow
}

public enum VirtualDrawFilter
{
    Auto,
    Nearest,
    Linear
}

public enum RenderHdrMode
{
    [Description("Auto (Match Windows HDR)")]
    Auto,
    [Description("On")]
    On,
    [Description("Off (SDR)")]
    Off
}

[Flags]
public enum ConfigRenderModeFlags
{
    SoftwareClip = 1,
    FasterClip = 2,

    TrueColor = 4,
    Palette = 8,
}

public enum ConfigRenderMode
{
    [Description("True color (Fastest)")]
    TrueColorFast = ConfigRenderModeFlags.TrueColor,
    [Description("True color software (Accurate)")]
    TrueColorClipAccurate = ConfigRenderModeFlags.TrueColor | ConfigRenderModeFlags.SoftwareClip,
    [Description("True color software (Faster)")]
    TrueColorClipFaster = ConfigRenderModeFlags.TrueColor | ConfigRenderModeFlags.SoftwareClip | ConfigRenderModeFlags.FasterClip,

    [Description("Palette (Fastest)")]
    PaletteFast = ConfigRenderModeFlags.Palette,
    [Description("Palette software (Accurate)")]
    PaletteClipAccurate = ConfigRenderModeFlags.Palette | ConfigRenderModeFlags.SoftwareClip,
    [Description("Palette software (Faster)")]
    PaletteClipFaster = ConfigRenderModeFlags.Palette | ConfigRenderModeFlags.SoftwareClip | ConfigRenderModeFlags.FasterClip,
}

public class ConfigWindowVirtual: ConfigElement<ConfigWindowVirtual>
{
    [ConfigInfo("Virtual screen size.")]
    [OptionMenu(OptionSectionType.Video, "Virtual Size", spacer: true)]
    public readonly ConfigValue<Dimension> Dimension = new((800, 600), (_, dim) => dim.Width >= 320 && dim.Height >= 200);

    [ConfigInfo("Use virtual screen size.")]
    [OptionMenu(OptionSectionType.Video, "Use Virtual Size")]
    public readonly ConfigValue<bool> Enable = new(false);

    [ConfigInfo("Stretch the image if widescreen, or render black bars on the sides.")]
    [OptionMenu(OptionSectionType.Video, "Stretch Virtual Size")]
    public readonly ConfigValue<bool> Stretch = new(false);

    [ConfigInfo("Filter algorithm for virtual screens size.")]
    [OptionMenu(OptionSectionType.Video, "Virtual Filter")]
    public readonly ConfigValue<VirtualDrawFilter> Filter = new(VirtualDrawFilter.Auto);
}

public class ConfigWindow: ConfigElement<ConfigWindow>
{
    public static RenderWindowState[] GetRenderWindowStates()
    {
        if (OperatingSystem.IsWindows())
        {
            return Enum.GetValues<RenderWindowState>();
        }

        return [RenderWindowState.Normal, RenderWindowState.Fullscreen];
    }

    [ConfigInfo("Render mode. Selections that combine video mode and software sprite clipping emulation", save: false)]
    [OptionMenu(OptionSectionType.Video, "Render Mode")]
    public readonly ConfigValue<ConfigRenderMode> RenderMode = new(ConfigRenderMode.TrueColorFast);

    [ConfigInfo("Display fullscreen or windowed.")]
    [OptionMenu(OptionSectionType.Video, "Fullscreen/Window", allowReset: false, spacer: true)]
    public readonly ConfigValue<RenderWindowState> State = new(RenderWindowState.Fullscreen, OnlyValidEnums<RenderWindowState>());

    [ConfigInfo("Window border.")]
    [OptionMenu(OptionSectionType.Video, "Border")]
    public readonly ConfigValue<WindowBorder> Border = new(WindowBorder.Resizable, OnlyValidEnums<WindowBorder>());

    [ConfigInfo("Window width and height.")]
    [OptionMenu(OptionSectionType.Video, "Window Size")]
    public readonly ConfigValue<Dimension> Dimension = new((1024, 768), (_, dim) => dim.Width >= 320 && dim.Height >= 200);

    [ConfigInfo("Amount to scale menu text.")]
    [OptionMenu(OptionSectionType.Video, "Menu Scale", allowReset: false, sliderMin: 0, sliderMax: 10, sliderStep: 1)]
    public readonly ConfigValue<double> MenuScale = new(2.0, Greater(0.0));

    public readonly ConfigWindowVirtual Virtual = new();

    [ConfigInfo("Display number for the window. Use command ListDisplays for display numbers.")]
    [OptionMenu(OptionSectionType.Video, "Display Number", spacer: true, allowReset: false, sliderMin: 0, sliderMax: 10, sliderStep: 1)]
    public readonly ConfigValue<int> Display = new(0, GreaterOrEqual(0));

    [ConfigInfo("Color rendering mode: Palette uses Doom's colormaps and disables texture filtering, producing output that resembles software rendering. True Color interpolates color values.")]
    [OptionMenu(OptionSectionType.Video, "Color Mode", allowReset: false)]
    public readonly ConfigValue<RenderColorMode> ColorMode = new(RenderColorMode.TrueColor);

    [ConfigInfo("Use true color overlays instead of Doom's PLAYPAL palettes for damage, item pickups, berserk and radsuit.")]
    [OptionMenu(OptionSectionType.Video, "True Color Overlay")]
    public readonly ConfigValue<bool> PaletteTrueColorOverlay = new(true);

    [ConfigInfo("Clear screen buffer before drawing. Off emulates Doom's hall of mirrors effect.")]
    [OptionMenu(OptionSectionType.Video, "Clear Screen")]
    public readonly ConfigValue<bool> ClearScreen = new(false);

    [ConfigInfo("Changes which laptop GPU is used. Application restart required.", restartRequired: true)]
    [OptionMenu(OptionSectionType.Video, "Laptop GPU", spacer: true, allowReset: false, windowsPlatform: true)]
    public readonly ConfigValue<LaptopGpuMode> LaptopGpu = new(LaptopGpuMode.HighPerformance);

    [ConfigInfo("Present OpenGL through a Windows DXGI Flip-Model swapchain for zero-flash fullscreen, Independent Flip, and native HDR. Restart required.", restartRequired: true)]
    [OptionMenu(OptionSectionType.Video, "DXGI Flip-Model Presentation", spacer: true, allowReset: false, windowsPlatform: true)]
    public readonly ConfigValue<bool> DxgiPresentation = new(true);

    [ConfigInfo("High Dynamic Range (HDR) output mode on Windows HDR displays (Auto matches Windows HDR on the active monitor).")]
    [OptionMenu(OptionSectionType.Video, "HDR Output", allowReset: false, windowsPlatform: true)]
    public readonly ConfigValue<RenderHdrMode> Hdr = new(RenderHdrMode.Auto, OnlyValidEnums<RenderHdrMode>());

    [ConfigInfo("HDR SDR paper-white luminance in nits (0 = Auto from Windows SDR Content Brightness slider, 80-500 manual).")]
    [OptionMenu(OptionSectionType.Video, "HDR Paper White (Nits, 0=Auto)", allowReset: true, sliderMin: 0, sliderMax: 500, sliderStep: 10, windowsPlatform: true)]
    public readonly ConfigValue<int> HdrPaperWhite = new(0, nits => nits <= 0 ? 0 : Math.Clamp(nits, 80, 500));

    [ConfigInfo("HDR peak display brightness in nits (0 = Auto from monitor EDID/DXGI MaxLuminance, 250-2000 manual).")]
    [OptionMenu(OptionSectionType.Video, "HDR Peak Brightness (Nits, 0=Auto)", allowReset: true, sliderMin: 0, sliderMax: 2000, sliderStep: 50, windowsPlatform: true)]
    public readonly ConfigValue<int> HdrPeakBrightness = new(0, nits => nits <= 0 ? 0 : Math.Clamp(nits, 250, 2000));

    [ConfigInfo("HDR highlight expansion for bright lights, explosions, plasma, and skies (0 = reference SDR brightness in HDR container).")]
    [OptionMenu(OptionSectionType.Video, "HDR Highlight Boost", allowReset: true, sliderMin: 0.0, sliderMax: 1.0, sliderStep: 0.1, windowsPlatform: true)]
    public readonly ConfigValue<double> HdrHighlightBoost = new(0.5, Clamp(0.0, 1.0));
}
