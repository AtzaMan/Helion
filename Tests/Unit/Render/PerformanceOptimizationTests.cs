using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using FluentAssertions;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL.Texture.Legacy;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Images;
using Helion.Util;
using Helion.Util.Configs.Components;
using Helion.Util.Configs.Impl;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using Image = Helion.Graphics.Image;

namespace Helion.Tests.Unit.Render;

public class PerformanceOptimizationTests
{
    private sealed class CountingSpriteRetriever : IImageRetriever
    {
        public readonly Dictionary<string, int> GetOnlyCalls = new(StringComparer.OrdinalIgnoreCase);
        public int TotalGetOnlyCalls { get; private set; }

        public Image? Get(ReadOnlySpan<char> name, ResourceNamespace priorityNamespace, GetImageOptions options = GetImageOptions.Default) => null;

        public Image? GetOnly(ReadOnlySpan<char> name, ResourceNamespace targetNamespace, GetImageOptions options = GetImageOptions.Default)
        {
            string key = name.ToString();
            TotalGetOnlyCalls++;
            GetOnlyCalls[key] = GetOnlyCalls.GetValueOrDefault(key) + 1;
            return new Image(new uint[16 * 24], new Dimension(16, 24), ImageType.Argb, Vec2I.Zero, targetNamespace);
        }

        public Image? GetOnlyMapped(ReadOnlySpan<char> mappedName, ReadOnlySpan<char> entryName, ResourceNamespace targetNamespace, byte[]? colorTranslation, GetImageOptions options = GetImageOptions.Default) => null;
        public IEnumerable<string> GetNames(ResourceNamespace specificNamespace) => [];
        public void Add(string name, ResourceNamespace resourceNamespace, Image image) { }
        public Image? GetByFullPath(string path, ResourceNamespace targetNamespace) => null;
        public void UpdateToPaletteColor() { }
    }

    [Fact(DisplayName = "Lazy SpriteDefinition defers PNG decoding per frame/rotation and shares mirrored textures")]
    public void LazySpriteDefinitionDecodesOnlyRequestedRotations()
    {
        var config = new Config();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var retriever = new CountingSpriteRetriever();
        var lookup = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);

        var spriteDef = new SpriteDefinition(
            ["TESTA0", "TESTB0", "TESTC1", "TESTC2C8"],
            retriever,
            archives,
            lookup,
            eagerLoadImages: false);

        // Construction must not decode any sprite images eagerly.
        retriever.TotalGetOnlyCalls.Should().Be(0);
        spriteDef.HasRotations.Should().BeTrue();
        var rotA0 = spriteDef.Rotations[0, 0];
        var rotB0 = spriteDef.Rotations[1, 0];
        var rotC1 = spriteDef.Rotations[2, 0];
        var rotC2 = spriteDef.Rotations[2, 1];
        var rotC8 = spriteDef.Rotations[2, 7];

        rotA0.Should().NotBeNull();
        rotB0.Should().NotBeNull();
        rotC1.Should().NotBeNull();
        rotC2.Should().NotBeNull();
        rotC8.Should().NotBeNull();
        rotA0!.Texture.Image.Should().BeNull();
        rotB0!.Texture.Image.Should().BeNull();

        // Requesting TESTA0 via GetSpriteRotation decodes only TESTA0, updates TextureDimension, and leaves sibling frames unloaded.
        spriteDef.GetSpriteRotation(0, 0).Should().BeSameAs(rotA0);
        retriever.TotalGetOnlyCalls.Should().Be(1);
        retriever.GetOnlyCalls.Should().ContainKey("TESTA0").WhoseValue.Should().Be(1);
        rotA0.Texture.Image.Should().NotBeNull();
        rotA0.Texture.ImageLoaded.Should().BeTrue();
        rotA0.TextureDimension.Should().Be(new Dimension(16, 24));
        rotB0.Texture.Image.Should().BeNull();
        rotB0.Texture.ImageLoaded.Should().BeFalse();

        // Re-requesting TESTA0 is a cache hit (no extra decode).
        spriteDef.GetSpriteRotation(0, 0).Should().BeSameAs(rotA0);
        retriever.TotalGetOnlyCalls.Should().Be(1);

        // Mirrored rotation pair TESTC2C8 shares a single Texture and decodes only once across both angles.
        spriteDef.GetSpriteRotation(2, 1).Should().BeSameAs(rotC2);
        retriever.TotalGetOnlyCalls.Should().Be(2);
        rotC2!.Texture.Image.Should().NotBeNull();
        ReferenceEquals(rotC2.Texture, rotC8!.Texture).Should().BeTrue();
        spriteDef.GetSpriteRotation(2, 7).Should().BeSameAs(rotC8);
        retriever.TotalGetOnlyCalls.Should().Be(2);
        rotC8.TextureDimension.Should().Be(new Dimension(16, 24));
    }

    [Fact(DisplayName = "ArchiveImageRetriever.GetByFullPath caches decoded full-path PNGs across repeated case-insensitive lookups")]
    public void GetByFullPathCachesDecodedPngImages()
    {
        string tempZip = Path.Combine(Path.GetTempPath(), $"helion-fullpath-cache-{Guid.NewGuid():N}.pk3");
        try
        {
            byte[] pngBytes;
            using (var pngImg = new SixLabors.ImageSharp.Image<Rgba32>(8, 8, new Rgba32(200, 40, 20, 255)))
            using (var ms = new MemoryStream())
            {
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(pngImg, ms);
                pngBytes = ms.ToArray();
            }

            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("graphics/hud/screenfx/blood_test.png");
                using var stream = entry.Open();
                stream.Write(pngBytes, 0, pngBytes.Length);
            }

            var config = new Config();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            archives.Load([tempZip], iwad: null, checkGameConfArchives: false).Should().BeTrue();

            var first = archives.ImageRetriever.GetByFullPath("graphics/hud/screenfx/blood_test.png", ResourceNamespace.Undefined);
            var second = archives.ImageRetriever.GetByFullPath("GRAPHICS/HUD/SCREENFX/BLOOD_TEST.PNG", ResourceNamespace.Undefined);

            first.Should().NotBeNull();
            first!.Dimension.Should().Be(new Dimension(8, 8));
            ReferenceEquals(first, second).Should().BeTrue("full-path HUD overlays must hit the cache instead of re-decoding PNGs every frame");
        }
        finally
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
        }
    }

    [Fact(DisplayName = "EnsureRotationDiffuseLoaded decodes diffuse without marking brightmap loaded, and EnsureRotationLoaded finishes brightmap once")]
    public void EnsureRotationDiffuseLoadedSplitsDiffuseAndBrightmapLoading()
    {
        var config = new Config();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var retriever = new CountingSpriteRetriever();
        var lookup = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);

        var spriteDef = new SpriteDefinition(["SHADA0"], retriever, archives, lookup, eagerLoadImages: false);
        var rot = spriteDef.Rotations[0, 0]!;
        rot.Texture.ImageLoaded.Should().BeFalse();
        rot.Texture.BrightmapLoaded.Should().BeFalse();

        spriteDef.EnsureRotationDiffuseLoaded(rot);
        rot.Texture.ImageLoaded.Should().BeTrue();
        rot.Texture.Image.Should().NotBeNull();
        rot.Texture.BrightmapLoaded.Should().BeFalse("shadow-only diffuse load must skip brightmap resolution");
        retriever.TotalGetOnlyCalls.Should().Be(1);

        spriteDef.EnsureRotationLoaded(rot);
        rot.Texture.ImageLoaded.Should().BeTrue();
        rot.Texture.BrightmapLoaded.Should().BeTrue();
        retriever.TotalGetOnlyCalls.Should().Be(1, "already-loaded diffuse image must not be decoded a second time");
    }

    [Fact(DisplayName = "Dynamic sprite atlas bucket sizing, upscale clamping, and mipmap filter detection behave accurately")]
    public void DynamicSpriteAtlasBucketSizingAndMipmapFilterChecks()
    {
        LegacyGLTextureManager.GetDynamicSpriteBucketIndex(new Dimension(0, 16)).Should().Be(-1);
        LegacyGLTextureManager.GetDynamicSpriteBucketIndex(new Dimension(16, 32)).Should().Be(0);
        LegacyGLTextureManager.GetDynamicSpriteBucketSize(0).Should().Be(32);
        LegacyGLTextureManager.GetDynamicSpriteBucketIndex(new Dimension(33, 64)).Should().Be(1);
        LegacyGLTextureManager.GetDynamicSpriteBucketSize(1).Should().Be(64);
        LegacyGLTextureManager.GetDynamicSpriteBucketIndex(new Dimension(128, 90)).Should().Be(2);
        LegacyGLTextureManager.GetDynamicSpriteBucketSize(2).Should().Be(128);
        LegacyGLTextureManager.GetDynamicSpriteBucketIndex(new Dimension(256, 200)).Should().Be(3);
        LegacyGLTextureManager.GetDynamicSpriteBucketSize(3).Should().Be(256);
        LegacyGLTextureManager.GetDynamicSpriteBucketIndex(new Dimension(257, 64)).Should().Be(-1);

        LegacyGLTextureManager.GetDynamicSpriteBucketCapacity(0, maxArrayLayers: 2048).Should().Be(256);
        LegacyGLTextureManager.GetDynamicSpriteBucketCapacity(0, maxArrayLayers: 64).Should().Be(64);

        LegacyGLTextureManager.ResolveDynamicSlabUpscaleFactor(64, 256, requestedFactor: 2, paletteColorMode: false, maxTextureSize: 4096).Should().Be(2);
        LegacyGLTextureManager.ResolveDynamicSlabUpscaleFactor(64, 256, requestedFactor: 2, paletteColorMode: true, maxTextureSize: 4096).Should().Be(1);
        LegacyGLTextureManager.ResolveDynamicSlabUpscaleFactor(256, 32, requestedFactor: 5, paletteColorMode: false, maxTextureSize: 2048).Should().Be(5);
        LegacyGLTextureManager.ResolveDynamicSlabUpscaleFactor(256, 32, requestedFactor: 5, paletteColorMode: false, maxTextureSize: 512).Should().Be(2);

        LegacyGLTextureManager.FilterUsesMipmaps(FilterType.Nearest, paletteColorMode: false).Should().BeFalse();
        LegacyGLTextureManager.FilterUsesMipmaps(FilterType.Bilinear, paletteColorMode: false).Should().BeFalse();
        LegacyGLTextureManager.FilterUsesMipmaps(FilterType.NeareastBilinear, paletteColorMode: false).Should().BeFalse();
        LegacyGLTextureManager.FilterUsesMipmaps(FilterType.Trilinear, paletteColorMode: false).Should().BeTrue();
        LegacyGLTextureManager.FilterUsesMipmaps(FilterType.NearestTrilinear, paletteColorMode: false).Should().BeTrue();
        LegacyGLTextureManager.FilterUsesMipmaps(FilterType.Trilinear, paletteColorMode: true).Should().BeFalse("palette color mode always forces Nearest filtering");
    }
}
