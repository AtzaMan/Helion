using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Render.OpenGL.Texture.Legacy;
using Helion.Resources;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Configs.Impl;
using Xunit;

namespace Helion.Tests.Unit.Render;

public class XbrzUpscaleTests
{
    [Fact(DisplayName = "xBRZ config options are registered independently in Render section and ConfigEnums for AOT")]
    public void ConfigOptionsAndAotEnumsAreRegistered()
    {
        ConfigEnums.KnownEnumValues.Should().ContainKey(typeof(RenderUpscaleFactor));
        ConfigEnums.KnownEnumLabels.Should().ContainKey(typeof(RenderUpscaleFactor));

        var labels = ConfigEnums.KnownEnumLabels[typeof(RenderUpscaleFactor)];
        labels[RenderUpscaleFactor.Off].Should().Be("Off");
        labels[RenderUpscaleFactor.X2].Should().Be("2x");
        labels[RenderUpscaleFactor.X3].Should().Be("3x");
        labels[RenderUpscaleFactor.X4].Should().Be("4x");
        labels[RenderUpscaleFactor.X5].Should().Be("5x");

        var config = new Config();
        config.TryGetComponent("render.upscale.textures", out var texComp).Should().BeTrue();
        config.TryGetComponent("render.upscale.sprites", out var sprComp).Should().BeTrue();
        config.TryGetComponent("render.upscale.hud", out var hudComp).Should().BeTrue();

        config.Render.Upscale.Textures.Value.Should().Be(RenderUpscaleFactor.Off);
        config.Render.Upscale.Sprites.Value.Should().Be(RenderUpscaleFactor.Off);
        config.Render.Upscale.Hud.Value.Should().Be(RenderUpscaleFactor.Off);

        // Changing one category must not affect the other two
        config.Render.Upscale.Textures.Set(RenderUpscaleFactor.X3);
        config.Render.Upscale.Sprites.Set(RenderUpscaleFactor.X5);
        config.Render.Upscale.Hud.Set(RenderUpscaleFactor.X2);
        texComp!.Value.ObjectValue.Should().Be(RenderUpscaleFactor.X3);
        sprComp!.Value.ObjectValue.Should().Be(RenderUpscaleFactor.X5);
        hudComp!.Value.ObjectValue.Should().Be(RenderUpscaleFactor.X2);
    }

    [Theory(DisplayName = "CreateXbrzUpscaledPixels scales cleanly for 2x through 5x and preserves AlphaFlag fullbright pixels")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void UpscaleFactorsAndAlphaFlagPreservation(int factor)
    {
        const int w = 8;
        const int h = 8;
        uint[] pixels = new uint[w * h];
        // Transparent background, opaque body, and a glowing AlphaFlag (254) pixel in the center
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1)
                    pixels[y * w + x] = 0x00000000u; // transparent
                else if (x == 4 && y == 4)
                    pixels[y * w + x] = ((uint)Image.AlphaFlag << 24) | 0x00FF2020u; // fullbright red eye
                else
                    pixels[y * w + x] = 0xFF304050u; // opaque body
            }
        }

        var img = new Image(pixels, new Dimension(w, h), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Sprites);
        img.CanXbrzUpscale(factor).Should().BeTrue();

        uint[] scaled = img.CreateXbrzUpscaledPixels(factor, seamlessX: false, seamlessY: false);
        scaled.Length.Should().Be(w * factor * h * factor);

        int outW = w * factor;
        // Center of the fullbright source pixel (4, 4) must retain AlphaFlag (254)
        int centerX = 4 * factor + factor / 2;
        int centerY = 4 * factor + factor / 2;
        (scaled[centerY * outW + centerX] >> 24).Should().Be(Image.AlphaFlag);

        // Non-fullbright pixels (including transparent border transitions) must never accidentally hit AlphaFlag (254)
        for (int y = 0; y < h * factor; y++)
        {
            for (int x = 0; x < outW; x++)
            {
                bool isSourceFullbright = (x / factor) == 4 && (y / factor) == 4;
                if (!isSourceFullbright)
                    (scaled[y * outW + x] >> 24).Should().NotBe(Image.AlphaFlag);
            }
        }
    }

    [Fact(DisplayName = "Seamless xBRZ wrap padding makes tiled diagonal patterns periodic across texture boundaries")]
    public void SeamlessWrapPaddingMatchesTiledInterior()
    {
        // Build an 8x8 periodic diagonal stripe tile
        const int size = 8;
        uint[] tilePixels = new uint[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                tilePixels[y * size + x] = ((x + y) % 4 < 2) ? 0xFFE0E0E0u : 0xFF202020u;

        // Also build a 3x3 tiled mosaic (24x24) whose center 8x8 tile is the exact ground truth for seamless tiling
        const int mosaicSize = size * 3;
        uint[] mosaicPixels = new uint[mosaicSize * mosaicSize];
        for (int y = 0; y < mosaicSize; y++)
            for (int x = 0; x < mosaicSize; x++)
                mosaicPixels[y * mosaicSize + x] = tilePixels[(y % size) * size + (x % size)];

        var tileImg = new Image(tilePixels, new Dimension(size, size), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Textures);
        var mosaicImg = new Image(mosaicPixels, new Dimension(mosaicSize, mosaicSize), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Textures);

        const int factor = 3;
        uint[] seamlessScaled = tileImg.CreateXbrzUpscaledPixels(factor, seamlessX: true, seamlessY: true);
        uint[] mosaicScaled = mosaicImg.CreateXbrzUpscaledPixels(factor, seamlessX: false, seamlessY: false);

        int tileOut = size * factor;
        int mosaicOut = mosaicSize * factor;
        int offset = size * factor;

        // Every single pixel (including outer border rows/columns) of seamlessScaled must match the tiled interior
        for (int y = 0; y < tileOut; y++)
        {
            for (int x = 0; x < tileOut; x++)
            {
                uint expected = mosaicScaled[(offset + y) * mosaicOut + (offset + x)];
                seamlessScaled[y * tileOut + x].Should().Be(expected, $"seamless tile mismatch at ({x}, {y})");
            }
        }
    }

    [Fact(DisplayName = "Resolution, high-res LogicalDimension, Palette mode, and array VRAM budget guards behave safely")]
    public void UpscaleGuardsPreventHiresBlowupAndArrayOom()
    {
        // 1. High-res visor / HD texture (>512px) is skipped
        var hdVisor = new Image(new uint[1024 * 64], new Dimension(1024, 64), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Graphics);
        LegacyGLTextureManager.ResolveEffectiveUpscaleFactor(hdVisor, 4, paletteColorMode: false, maxTextureSize: 8192).Should().Be(1);

        // 2. TEXTURES-scaled hi-res asset (LogicalDimension != Dimension) is skipped
        var scaledAsset = new Image(new uint[128 * 128], new Dimension(128, 128), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Sprites)
            .WithLogicalDimension(new Dimension(64, 64), Vec2I.Zero);
        LegacyGLTextureManager.ResolveEffectiveUpscaleFactor(scaledAsset, 4, paletteColorMode: false, maxTextureSize: 8192).Should().Be(1);

        // 3. Palette color mode always returns 1
        var normalFlat = new Image(new uint[64 * 64], new Dimension(64, 64), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Flats);
        LegacyGLTextureManager.ResolveEffectiveUpscaleFactor(normalFlat, 5, paletteColorMode: true, maxTextureSize: 8192).Should().Be(1);
        LegacyGLTextureManager.ResolveEffectiveUpscaleFactor(normalFlat, 5, paletteColorMode: false, maxTextureSize: 8192).Should().Be(5);

        // 4. Giant Texture2DArray automatically steps down factor to stay within VRAM budget
        var layers = Enumerable.Repeat(new Image(new uint[128 * 128], new Dimension(128, 128), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Textures), 200).ToArray();
        // 200 layers * 128*5 * 128*5 * 4 = 327.68 MB:
        // Under a 128 MB cap, 5x (327 MB) and 4x (209 MB) exceed budget, 3x (118 MB) fits cleanly!
        LegacyGLTextureManager.ResolveEffectiveArrayUpscaleFactor(
            new Dimension(128, 128), layers, requestedFactor: 5, paletteColorMode: false, maxTextureSize: 8192, maxArrayBytes: 128L * 1024 * 1024)
            .Should().Be(3);

        // 5. Concurrent parallel xBRZ upscaling across worker threads produces deterministic identical pixels
        uint[] reference = normalFlat.CreateXbrzUpscaledPixels(3, seamlessX: true, seamlessY: true);
        uint[][] concurrent = new uint[8][];
        Parallel.For(0, concurrent.Length, i =>
        {
            concurrent[i] = normalFlat.CreateXbrzUpscaledPixels(3, seamlessX: true, seamlessY: true);
        });
        for (int i = 0; i < concurrent.Length; i++)
            concurrent[i].Should().Equal(reference);
    }

    [Theory(DisplayName = "Translucent HUD/visor gradients and faint red effects never spike to opaque alpha")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void TranslucentAlphaStaysSmoothWithoutOpaqueSpikes(int factor)
    {
        // Diagonal translucent cyan visor glow + faint red blood mist against transparent background
        uint[] visor =
        [
            0x00000000, 0x00000000, 0x2080C0FF, 0x4080C0FF, 0x6080C0FF, 0x8080C0FF,
            0x00000000, 0x2080C0FF, 0x4080C0FF, 0x6080C0FF, 0x8080C0FF, 0x8080C0FF,
            0x2080C0FF, 0x4080C0FF, 0x6080C0FF, 0x8080C0FF, 0x8080C0FF, 0x6080C0FF,
            0x4080C0FF, 0x6080C0FF, 0x8080C0FF, 0x8080C0FF, 0x6080C0FF, 0x4080C0FF,
            0x6080C0FF, 0x8080C0FF, 0x8080C0FF, 0x6080C0FF, 0x4080C0FF, 0x2080C0FF,
            0x8080C0FF, 0x8080C0FF, 0x6080C0FF, 0x4080C0FF, 0x2080C0FF, 0x00000000,
        ];
        var visorImg = new Image(visor, new Dimension(6, 6), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Graphics);
        uint[] scaledVisor = visorImg.CreateXbrzUpscaledPixels(factor);
        bool sawSmoothBlend = false;
        foreach (uint p in scaledVisor)
        {
            uint a = p >> 24;
            a.Should().BeLessThanOrEqualTo(0x80u, "translucent visor alpha must never spike above source max alpha (0x80)");
            if (a > 0)
            {
                // RGB must stay pure cyan (0x80, 0xC0, 0xFF) with zero dark RGB bleed from transparent pixels
                ((p >> 16) & 0xFFu).Should().Be(0x80u);
                ((p >> 8) & 0xFFu).Should().Be(0xC0u);
                (p & 0xFFu).Should().Be(0xFFu);
                if (a != 0x20u && a != 0x40u && a != 0x60u && a != 0x80u)
                    sawSmoothBlend = true;
            }
        }
        sawSmoothBlend.Should().BeTrue("xBRZ should smoothly anti-alias diagonal translucent gradients");

        // Faint red mist (max alpha 0x20) against transparent background must never produce opaque red flashes
        uint[] redMist =
        [
            0x00000000, 0x00000000, 0x10FF0000, 0x20FF0000,
            0x00000000, 0x10FF0000, 0x20FF0000, 0x20FF0000,
            0x10FF0000, 0x20FF0000, 0x20FF0000, 0x20FF0000,
            0x20FF0000, 0x20FF0000, 0x20FF0000, 0x20FF0000,
        ];
        var redImg = new Image(redMist, new Dimension(4, 4), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Sprites);
        uint[] scaledRed = redImg.CreateXbrzUpscaledPixels(factor);
        foreach (uint p in scaledRed)
        {
            uint a = p >> 24;
            a.Should().BeLessThanOrEqualTo(0x20u, "faint red mist must never flash opaque");
            if (a > 0)
                (p & 0x00FFFFFFu).Should().Be(0x00FF0000u, "blended red mist edge must not bleed black RGB");
        }
    }

    [Theory(DisplayName = "Opaque sprite edges against transparent pixels produce halo-free anti-aliased edges")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void OpaqueSpriteAgainstTransparentHasZeroBlackHalo(int factor)
    {
        // Diagonal opaque orange sprite against transparent background containing garbage hidden RGB
        const uint sprite = 0xFFFF8020u;
        const uint transA = 0x00000000u;
        const uint transB = 0x0010FF99u;
        uint[] src =
        [
            transA, transB, transA, sprite,
            transB, transA, sprite, sprite,
            transA, sprite, sprite, sprite,
            sprite, sprite, sprite, sprite,
        ];
        var img = new Image(src, new Dimension(4, 4), ImageType.Argb, Vec2I.Zero, ResourceNamespace.Sprites);
        uint[] scaled = img.CreateXbrzUpscaledPixels(factor);

        foreach (uint p in scaled)
        {
            uint a = p >> 24;
            if (a > 0)
            {
                // Every visible pixel (opaque or semi-transparent anti-aliased edge) must keep pure sprite RGB
                (p & 0x00FFFFFFu).Should().Be(sprite & 0x00FFFFFFu);
            }
        }
    }

    [Theory(DisplayName = "XbrzArgbScaler is strictly invariant under 90-degree rotations for all factors 2x-5x")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void RotationalInvarianceAcrossAllFactors(int factor)
    {
        const int n = 8;
        // Asymmetric pattern exercising shallow lines, steep lines, 45-degree diagonals, corners, and partial alpha
        uint[] src = new uint[n * n];
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                if (x + 2 * y < 7)
                    src[y * n + x] = 0x00000000u;
                else if (2 * x + y < 10)
                    src[y * n + x] = 0x8040C0FFu;
                else if (x == y || x == y + 1)
                    src[y * n + x] = 0xFFE03030u;
                else
                    src[y * n + x] = 0xFF305070u;
            }
        }

        static uint[] Rotate90Cw(uint[] pixels, int size)
        {
            uint[] rotated = new uint[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    rotated[x * size + (size - 1 - y)] = pixels[y * size + x];
            return rotated;
        }

        int outN = n * factor;
        uint[] scaled0 = new uint[outN * outN];
        XbrzArgbScaler.Scale(factor, src, scaled0, n, n);

        uint[] curSrc = src;
        uint[] expectedScaled = scaled0;
        for (int rot = 1; rot <= 3; rot++)
        {
            curSrc = Rotate90Cw(curSrc, n);
            expectedScaled = Rotate90Cw(expectedScaled, outN);

            uint[] actualScaled = new uint[outN * outN];
            XbrzArgbScaler.Scale(factor, curSrc, actualScaled, n, n);
            actualScaled.Should().Equal(expectedScaled, $"rotation {rot * 90}° mismatch for {factor}x");
        }
    }
}
