using System;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Util.Configs.Components;

namespace Helion.Window;

/// <summary>
/// Describes the live HDR / color capabilities of the display and presentation swapchain.
/// </summary>
public readonly record struct HdrDisplayInfo(
    string DeviceName,
    bool IsHdrSupported,
    bool IsHdrEnabled,
    double SdrWhiteNits,
    double MaxLuminanceNits,
    double MaxFullFrameLuminanceNits,
    double MinLuminanceNits,
    int BitsPerColor,
    string DisplayColorSpaceName,
    string SwapchainColorSpaceName,
    string SwapchainFormatName,
    bool AllowTearing,
    string BackendName)
{
    public static HdrDisplayInfo DefaultSdr => new(
        DeviceName: string.Empty,
        IsHdrSupported: false,
        IsHdrEnabled: false,
        SdrWhiteNits: 80.0,
        MaxLuminanceNits: 250.0,
        MaxFullFrameLuminanceNits: 250.0,
        MinLuminanceNits: 0.0,
        BitsPerColor: 8,
        DisplayColorSpaceName: "sRGB (G22 P709)",
        SwapchainColorSpaceName: "sRGB (G22 P709)",
        SwapchainFormatName: "Default WGL Backbuffer",
        AllowTearing: false,
        BackendName: "OpenGL WGL");
}

/// <summary>
/// Optional platform-specific presentation surface (e.g. Windows DXGI 1.6 Flip-Model HDR swapchain
/// bridged via WGL_NV_DX_interop2) that presents Helion's offscreen OpenGL main framebuffer without
/// legacy exclusive-fullscreen display mode switches.
/// </summary>
public interface IPresentationSurface : IDisposable
{
    bool IsActive { get; }
    bool IsHdrActive { get; }
    HdrDisplayInfo DisplayInfo { get; }

    /// <summary>
    /// Ensures the swapchain and shared interop render target match the current client dimensions
    /// and display/config HDR state. Call once per frame before rendering or presenting.
    /// </summary>
    bool PrepareFrame(Dimension clientDimension, RenderHdrMode hdrMode, bool forceDisplayRefresh = false);

    /// <summary>
    /// Locks the shared interop render target and returns the OpenGL framebuffer handle to draw into.
    /// </summary>
    bool BeginPresent(out int glFramebufferName, out Dimension targetDimension);

    /// <summary>
    /// Unlocks the shared interop render target, copies it to the DXGI backbuffer, and presents.
    /// </summary>
    void EndPresent(RenderVsyncMode vsyncMode, double lastFrameMs, int refreshRateHz);

    /// <summary>
    /// Marks cached monitor HDR capabilities stale so they are re-queried on the next frame
    /// (e.g. after monitor move, resize, focus change, or Windows HDR toggle).
    /// </summary>
    void InvalidateDisplayInfo();
}

/// <summary>
/// Pure, deterministic HDR colorimetry and scRGB transfer helpers shared between C# configuration,
/// shader uniform setup, and unit tests.
/// </summary>
public static class HdrColorMath
{
    public const float ScRgbReferenceWhiteNits = 80.0f;
    public const float DefaultFallbackSdrWhiteNits = 200.0f;
    public const float DefaultFallbackPeakNits = 400.0f;
    public const float MinPaperWhiteNits = 80.0f;
    public const float MaxPaperWhiteNits = 500.0f;
    public const float MinPeakNits = 250.0f;
    public const float MaxPeakNits = 4000.0f;

    /// <summary>
    /// Resolves effective SDR paper-white luminance in nits.
    /// When <paramref name="configuredNits"/> is 0 (Auto), uses the OS SDR white level
    /// (e.g. Windows DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL).
    /// </summary>
    public static float ResolvePaperWhiteNits(int configuredNits, double osSdrWhiteNits)
    {
        if (configuredNits > 0)
            return Math.Clamp((float)configuredNits, MinPaperWhiteNits, MaxPaperWhiteNits);

        double effective = osSdrWhiteNits >= MinPaperWhiteNits ? osSdrWhiteNits : DefaultFallbackSdrWhiteNits;
        return Math.Clamp((float)effective, MinPaperWhiteNits, MaxPaperWhiteNits);
    }

    /// <summary>
    /// Resolves effective HDR peak display luminance in nits.
    /// When <paramref name="configuredPeakNits"/> is 0 (Auto), uses the display's EDID/DXGI
    /// MaxLuminance (guaranteed >= paperWhiteNits).
    /// </summary>
    public static float ResolvePeakNits(int configuredPeakNits, double displayMaxLuminanceNits, float paperWhiteNits)
    {
        float floorPeak = Math.Max(MinPeakNits, paperWhiteNits);
        if (configuredPeakNits > 0)
            return Math.Clamp((float)configuredPeakNits, floorPeak, MaxPeakNits);

        double effective = displayMaxLuminanceNits >= MinPeakNits ? displayMaxLuminanceNits : DefaultFallbackPeakNits;
        return Math.Clamp((float)effective, floorPeak, MaxPeakNits);
    }

    /// <summary>
    /// Resolves effective scRGB paper-white, peak luminance, and whether world highlight expansion
    /// should run. When an FP16 scRGB swapchain is forced On while Windows HDR is disabled on the
    /// target monitor, DWM maps scRGB 1.0 directly to SDR display white (80 nits reference), so
    /// paper-white stays at 80 nits and highlight expansion is disabled to prevent clipping.
    /// </summary>
    public static (float PaperWhiteNits, float PeakNits, bool AllowHighlightExpansion) ResolveEffectiveLuminance(
        bool windowsHdrEnabled,
        int configuredPaperWhiteNits,
        int configuredPeakNits,
        double osSdrWhiteNits,
        double displayMaxLuminanceNits)
    {
        if (!windowsHdrEnabled)
            return (ScRgbReferenceWhiteNits, ScRgbReferenceWhiteNits, false);

        float paperWhite = ResolvePaperWhiteNits(configuredPaperWhiteNits, osSdrWhiteNits);
        float peak = ResolvePeakNits(configuredPeakNits, displayMaxLuminanceNits, paperWhite);
        return (paperWhite, peak, peak > paperWhite * 1.01f);
    }

    /// <summary>
    /// Decodes extended sRGB to linear Rec.709, smoothly preserving values > 1.0 (HDR headroom)
    /// while clamping negatives to 0 to prevent NaNs.
    /// Matches the exact GLSL transfer function in <c>FramebufferRenderer</c>.
    /// </summary>
    public static float ExtendedSrgbToLinear(float c)
    {
        if (c <= 0.0f)
            return 0.0f;
        if (c <= 0.04045f)
            return c / 12.92f;
        return MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>
    /// Encodes linear Rec.709 (including HDR values > 1.0) into extended sRGB so standard sRGB HUD
    /// alpha blending on an FP16 framebuffer remains exact in [0, 1] while preserving > 1.0 highlights.
    /// </summary>
    public static float LinearToExtendedSrgb(float c)
    {
        if (c <= 0.0f)
            return 0.0f;
        if (c <= 0.0031308f)
            return c * 12.92f;
        return 1.055f * MathF.Pow(c, 1.0f / 2.4f) - 0.055f;
    }

    /// <summary>
    /// Computes the smooth world HDR highlight expansion multiplier for a linear RGB pixel,
    /// leaving shadows and midtones (luminance &lt;= 0.65) completely untouched (1.0x) and
    /// smoothly expanding bright lights, fireballs, plasma, explosions, and brightmaps up to
    /// <paramref name="maxRatio"/> = peakNits / paperWhiteNits.
    /// </summary>
    public static float ComputeWorldHighlightScale(Vec3F linearRgb, float highlightBoost, float maxRatio)
    {
        float boost = Math.Clamp(highlightBoost, 0.0f, 1.0f);
        if (boost <= 0.001f || maxRatio <= 1.01f)
            return 1.0f;

        float peak = MathF.Max(linearRgb.X, MathF.Max(linearRgb.Y, linearRgb.Z));
        float luma = 0.2126f * linearRgb.X + 0.7152f * linearRgb.Y + 0.0722f * linearRgb.Z;
        float metric = 0.65f * peak + 0.35f * luma;

        const float knee = 0.65f;
        if (metric <= knee)
            return 1.0f;

        float t = Math.Clamp((metric - knee) / (1.0f - knee), 0.0f, 1.0f);
        // Smooth cubic ramp (t^2 * (3 - 2t))^1.5 keeps midtones pure and lets pure whites / emissives bloom cleanly.
        float smooth = t * t * (3.0f - 2.0f * t);
        float curve = smooth * MathF.Sqrt(smooth);
        float maxScale = 1.0f + (maxRatio - 1.0f) * boost;
        return 1.0f + (maxScale - 1.0f) * curve;
    }

    /// <summary>
    /// Converts an extended-sRGB framebuffer pixel to linear Windows scRGB (where 1.0 = 80 nits)
    /// with a smooth highlight shoulder approaching <paramref name="peakNits"/> / 80.
    /// </summary>
    public static Vec3F ExtendedSrgbToScRgb(Vec3F extendedSrgb, float paperWhiteNits, float peakNits)
    {
        float paperScale = paperWhiteNits / ScRgbReferenceWhiteNits;
        float peakLinear = MathF.Max(paperScale, peakNits / ScRgbReferenceWhiteNits);

        Vec3F lin = new(
            ExtendedSrgbToLinear(extendedSrgb.X) * paperScale,
            ExtendedSrgbToLinear(extendedSrgb.Y) * paperScale,
            ExtendedSrgbToLinear(extendedSrgb.Z) * paperScale);

        float maxCh = MathF.Max(lin.X, MathF.Max(lin.Y, lin.Z));
        float shoulderStart = MathF.Max(paperScale, peakLinear * 0.85f);
        if (maxCh > shoulderStart && maxCh > 1e-5f)
        {
            float headroom = peakLinear - shoulderStart;
            float compressed = headroom > 1e-4f
                ? shoulderStart + headroom * ((maxCh - shoulderStart) / ((maxCh - shoulderStart) + headroom))
                : peakLinear;
            float scale = compressed / maxCh;
            lin = new Vec3F(lin.X * scale, lin.Y * scale, lin.Z * scale);
        }

        return lin;
    }
}
