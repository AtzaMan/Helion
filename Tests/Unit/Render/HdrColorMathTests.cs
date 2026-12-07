using System;
using System.Linq;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Window;
using Xunit;

namespace Helion.Tests.Unit.Render;

public class HdrColorMathTests
{
    [Fact]
    public void ResolvePaperWhiteNits_AutoUsesOsSliderAndClamps()
    {
        HdrColorMath.ResolvePaperWhiteNits(0, 240.0).Should().BeApproximately(240.0f, 1e-4f);
        HdrColorMath.ResolvePaperWhiteNits(0, 80.0).Should().BeApproximately(80.0f, 1e-4f);
        HdrColorMath.ResolvePaperWhiteNits(0, 0.0).Should().BeApproximately(HdrColorMath.DefaultFallbackSdrWhiteNits, 1e-4f);
        HdrColorMath.ResolvePaperWhiteNits(0, 40.0).Should().BeApproximately(HdrColorMath.DefaultFallbackSdrWhiteNits, 1e-4f);
        HdrColorMath.ResolvePaperWhiteNits(0, 800.0).Should().BeApproximately(HdrColorMath.MaxPaperWhiteNits, 1e-4f);
    }

    [Fact]
    public void ResolvePaperWhiteNits_ManualOverridesOsAndClamps()
    {
        HdrColorMath.ResolvePaperWhiteNits(180, 240.0).Should().BeApproximately(180.0f, 1e-4f);
        HdrColorMath.ResolvePaperWhiteNits(50, 240.0).Should().BeApproximately(HdrColorMath.MinPaperWhiteNits, 1e-4f);
        HdrColorMath.ResolvePaperWhiteNits(999, 240.0).Should().BeApproximately(HdrColorMath.MaxPaperWhiteNits, 1e-4f);
    }

    [Fact]
    public void ResolvePeakNits_AutoUsesDisplayEdidAndRespectsPaperWhiteFloor()
    {
        HdrColorMath.ResolvePeakNits(0, 630.0, 200.0f).Should().BeApproximately(630.0f, 1e-4f);
        HdrColorMath.ResolvePeakNits(0, 100.0, 200.0f).Should().BeApproximately(HdrColorMath.DefaultFallbackPeakNits, 1e-4f);
        HdrColorMath.ResolvePeakNits(0, 300.0, 450.0f).Should().BeApproximately(450.0f, 1e-4f);
        HdrColorMath.ResolvePeakNits(1000, 630.0, 200.0f).Should().BeApproximately(1000.0f, 1e-4f);
        HdrColorMath.ResolvePeakNits(150, 630.0, 200.0f).Should().BeApproximately(HdrColorMath.MinPeakNits, 1e-4f);
        HdrColorMath.ResolvePeakNits(9000, 630.0, 200.0f).Should().BeApproximately(HdrColorMath.MaxPeakNits, 1e-4f);
    }

    [Fact]
    public void ResolveEffectiveLuminance_MatchesWindowsHdrState()
    {
        // When Windows HDR is OFF (e.g. FP16 forced On on an SDR desktop), DWM maps scRGB 1.0 to SDR white (80 nits)
        // so paper white and peak must remain 80 nits and highlight expansion must be disabled to prevent clipping.
        var sdrResult = HdrColorMath.ResolveEffectiveLuminance(
            windowsHdrEnabled: false,
            configuredPaperWhiteNits: 240,
            configuredPeakNits: 1000,
            osSdrWhiteNits: 200.0,
            displayMaxLuminanceNits: 630.0);

        sdrResult.PaperWhiteNits.Should().BeApproximately(HdrColorMath.ScRgbReferenceWhiteNits, 1e-4f);
        sdrResult.PeakNits.Should().BeApproximately(HdrColorMath.ScRgbReferenceWhiteNits, 1e-4f);
        sdrResult.AllowHighlightExpansion.Should().BeFalse();

        // When Windows HDR is ON, uses full OS SDR white + display EDID peak + enables highlight headroom.
        var hdrResult = HdrColorMath.ResolveEffectiveLuminance(
            windowsHdrEnabled: true,
            configuredPaperWhiteNits: 0,
            configuredPeakNits: 0,
            osSdrWhiteNits: 200.0,
            displayMaxLuminanceNits: 630.0);

        hdrResult.PaperWhiteNits.Should().BeApproximately(200.0f, 1e-4f);
        hdrResult.PeakNits.Should().BeApproximately(630.0f, 1e-4f);
        hdrResult.AllowHighlightExpansion.Should().BeTrue();

        // Zero headroom (peak == paperWhite) disables highlight expansion cleanly.
        var flatHdr = HdrColorMath.ResolveEffectiveLuminance(
            windowsHdrEnabled: true,
            configuredPaperWhiteNits: 400,
            configuredPeakNits: 400,
            osSdrWhiteNits: 200.0,
            displayMaxLuminanceNits: 400.0);

        flatHdr.PaperWhiteNits.Should().BeApproximately(400.0f, 1e-4f);
        flatHdr.PeakNits.Should().BeApproximately(400.0f, 1e-4f);
        flatHdr.AllowHighlightExpansion.Should().BeFalse();
    }

    [Fact]
    public void ExtendedSrgbTransfer_RoundTripsSdrAndHdrHeadroomWithoutNaN()
    {
        HdrColorMath.ExtendedSrgbToLinear(-0.5f).Should().Be(0.0f);
        HdrColorMath.LinearToExtendedSrgb(-0.5f).Should().Be(0.0f);
        HdrColorMath.ExtendedSrgbToLinear(0.0f).Should().Be(0.0f);
        HdrColorMath.ExtendedSrgbToLinear(1.0f).Should().BeApproximately(1.0f, 1e-5f);
        HdrColorMath.LinearToExtendedSrgb(1.0f).Should().BeApproximately(1.0f, 1e-5f);

        float[] samples = [0.0f, 0.01f, 0.04045f, 0.1f, 0.5f, 0.85f, 1.0f, 1.5f, 2.5f, 4.0f];
        foreach (float s in samples)
        {
            float lin = HdrColorMath.ExtendedSrgbToLinear(s);
            float roundTrip = HdrColorMath.LinearToExtendedSrgb(lin);
            float.IsFinite(lin).Should().BeTrue();
            roundTrip.Should().BeApproximately(s, 1e-4f);
        }
    }

    [Fact]
    public void ComputeWorldHighlightScale_PreservesShadowsMidtonesAndExpandsBrightHighlights()
    {
        // Shadows and midtones stay 100% untouched (1.0x)
        HdrColorMath.ComputeWorldHighlightScale(new Vec3F(0.0f, 0.0f, 0.0f), 1.0f, 3.15f).Should().Be(1.0f);
        HdrColorMath.ComputeWorldHighlightScale(new Vec3F(0.2f, 0.3f, 0.5f), 1.0f, 3.15f).Should().Be(1.0f);
        HdrColorMath.ComputeWorldHighlightScale(new Vec3F(0.65f, 0.65f, 0.65f), 1.0f, 3.15f).Should().Be(1.0f);

        // Zero boost or no headroom disables expansion
        HdrColorMath.ComputeWorldHighlightScale(new Vec3F(1.0f, 1.0f, 1.0f), 0.0f, 3.15f).Should().Be(1.0f);
        HdrColorMath.ComputeWorldHighlightScale(new Vec3F(1.0f, 1.0f, 1.0f), 1.0f, 1.0f).Should().Be(1.0f);

        // Smooth monotonic increase into emissive highlights
        float s75 = HdrColorMath.ComputeWorldHighlightScale(new Vec3F(0.75f, 0.75f, 0.75f), 0.5f, 3.15f);
        float s90 = HdrColorMath.ComputeWorldHighlightScale(new Vec3F(0.90f, 0.90f, 0.90f), 0.5f, 3.15f);
        float s100 = HdrColorMath.ComputeWorldHighlightScale(new Vec3F(1.0f, 1.0f, 1.0f), 0.5f, 3.15f);

        s75.Should().BeGreaterThan(1.0f);
        s90.Should().BeGreaterThan(s75);
        s100.Should().BeGreaterThan(s90);
        s100.Should().BeApproximately(1.0f + (3.15f - 1.0f) * 0.5f, 1e-4f);
    }

    [Fact]
    public void ExtendedSrgbToScRgb_NeverDimsPaperWhiteAndSoftCompressesExtremeHighlights()
    {
        // Standard HDR: 200-nit paper white, 630-nit peak -> diffuse white (1,1,1) stays exact 200/80 = 2.5
        Vec3F whiteHdr = HdrColorMath.ExtendedSrgbToScRgb(new Vec3F(1.0f, 1.0f, 1.0f), 200.0f, 630.0f);
        whiteHdr.X.Should().BeApproximately(2.5f, 1e-4f);
        whiteHdr.Y.Should().BeApproximately(2.5f, 1e-4f);
        whiteHdr.Z.Should().BeApproximately(2.5f, 1e-4f);

        // Low-headroom HDR (240-nit paper white, 250-nit peak): HUD white must still stay exact 240/80 = 3.0
        Vec3F whiteLowHeadroom = HdrColorMath.ExtendedSrgbToScRgb(new Vec3F(1.0f, 1.0f, 1.0f), 240.0f, 250.0f);
        whiteLowHeadroom.X.Should().BeApproximately(3.0f, 1e-4f);
        whiteLowHeadroom.Y.Should().BeApproximately(3.0f, 1e-4f);
        whiteLowHeadroom.Z.Should().BeApproximately(3.0f, 1e-4f);

        // Forced FP16 on SDR desktop (80/80): white stays exact 1.0, mid-gray stays exact linear sRGB
        Vec3F whiteSdrFp16 = HdrColorMath.ExtendedSrgbToScRgb(new Vec3F(1.0f, 1.0f, 1.0f), 80.0f, 80.0f);
        whiteSdrFp16.X.Should().BeApproximately(1.0f, 1e-5f);
        Vec3F graySdrFp16 = HdrColorMath.ExtendedSrgbToScRgb(new Vec3F(0.5f, 0.5f, 0.5f), 80.0f, 80.0f);
        graySdrFp16.X.Should().BeApproximately(HdrColorMath.ExtendedSrgbToLinear(0.5f), 1e-5f);

        // Extreme bright orange highlight compresses below peakLinear (630/80 = 7.875) while preserving hue ratio
        Vec3F bright = HdrColorMath.ExtendedSrgbToScRgb(new Vec3F(2.5f, 1.5f, 0.5f), 200.0f, 630.0f);
        float peakLinear = 630.0f / 80.0f;
        bright.X.Should().BeLessThan(peakLinear);
        bright.X.Should().BeGreaterThan(bright.Y);
        bright.Y.Should().BeGreaterThan(bright.Z);
        float expectedRatio = HdrColorMath.ExtendedSrgbToLinear(1.5f) / HdrColorMath.ExtendedSrgbToLinear(2.5f);
        (bright.Y / bright.X).Should().BeApproximately(expectedRatio, 1e-4f);
    }

    [Fact]
    public void ConfigWindowAndEnums_ExposeExpectedHdrDefaultsAndAotMetadata()
    {
        var window = new ConfigWindow();
        window.DxgiPresentation.Value.Should().BeTrue();
        window.Hdr.Value.Should().Be(RenderHdrMode.Auto);
        window.HdrPaperWhite.Value.Should().Be(0);
        window.HdrPeakBrightness.Value.Should().Be(0);
        window.HdrHighlightBoost.Value.Should().BeApproximately(0.5, 1e-6);

        // Verify clamping filters
        window.HdrHighlightBoost.Set(2.5);
        window.HdrHighlightBoost.Value.Should().BeApproximately(1.0, 1e-6);
        window.HdrHighlightBoost.Set(-1.0);
        window.HdrHighlightBoost.Value.Should().BeApproximately(0.0, 1e-6);
        window.HdrPaperWhite.Set(999);
        window.HdrPaperWhite.Value.Should().Be(500);
        window.HdrPeakBrightness.Set(5000);
        window.HdrPeakBrightness.Value.Should().Be(2000);

        // Verify AOT-safe ConfigEnums registration for Options UI
        ConfigEnums.KnownEnumValues.Should().ContainKey(typeof(RenderHdrMode));
        var values = ConfigEnums.KnownEnumValues[typeof(RenderHdrMode)].Cast<RenderHdrMode>().ToArray();
        values.Should().Contain([RenderHdrMode.Auto, RenderHdrMode.On, RenderHdrMode.Off]);

        ConfigEnums.KnownEnumLabels.Should().ContainKey(typeof(RenderHdrMode));
        ConfigEnums.KnownEnumLabels[typeof(RenderHdrMode)][RenderHdrMode.Auto].Should().NotBeNullOrWhiteSpace();
        ConfigEnums.KnownEnumLabels[typeof(RenderHdrMode)][RenderHdrMode.On].Should().NotBeNullOrWhiteSpace();
        ConfigEnums.KnownEnumLabels[typeof(RenderHdrMode)][RenderHdrMode.Off].Should().NotBeNullOrWhiteSpace();

        // Verify HdrDisplayInfo default SDR snapshot
        var def = HdrDisplayInfo.DefaultSdr;
        def.IsHdrSupported.Should().BeFalse();
        def.IsHdrEnabled.Should().BeFalse();
        def.BitsPerColor.Should().Be(8);
        def.SdrWhiteNits.Should().BeApproximately(80.0, 1e-6);
    }

    [Fact]
    public void FragColorFunction_AddAlphaClampsAlphaForFp16Blending()
    {
        // Floating-point HDR framebuffers (GL_RGBA16F) do not auto-clamp fragment alpha to [0, 1] before
        // SrcAlpha/OneMinusSrcAlpha blending, so AddAlpha must clamp fragColor.w to prevent 2*src - dst blowups.
        string shader = Helion.Render.OpenGL.Renderers.Legacy.World.Shader.FragFunction.FragColorFunction(
            Helion.Render.OpenGL.Renderers.Legacy.World.Shader.FragColorFunctionOptions.AddAlpha);

        shader.Should().Contain("fragColor.w = clamp(fragColor.w * alphaFrag + addAlphaFrag, 0.0, 1.0);");
    }
}
