using FluentAssertions;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Texture;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Definitions.Zdoom;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Configs.Impl;
using OpenTK.Graphics.OpenGL;
using Xunit;
using Font = Helion.Graphics.Fonts.Font;
using Image = Helion.Graphics.Image;

namespace Helion.Tests.Unit.Render;

public class GLTextureManagerCacheTests
{
    private sealed class StubGLTexture : GLTexture
    {
        public StubGLTexture(int textureId, string name, Dimension dimension, Vec2I offset, ResourceNamespace ns)
            : base(textureId, name, dimension, offset, ns, TextureTarget.Texture2DArray, 0, 0, 0, ownsTexture: false)
        {
        }
    }

    private sealed class StubImageDrawInfoProvider : IImageDrawInfoProvider
    {
        public bool ImageExists(string image) => false;
        public Dimension GetImageDimension(string image, ResourceNamespace resourceNamespace = ResourceNamespace.Global) => default;
        public Vec2I GetImageOffset(string image, ResourceNamespace resourceNamespace = ResourceNamespace.Global) => default;
        public int GetFontHeight(string font) => 0;
    }

    private sealed class StubGLTextureManager : GLTextureManager<StubGLTexture>
    {
        private int m_nextId = 1;
        public int GeneratedCount { get; private set; }
        public override IImageDrawInfoProvider ImageDrawInfoProvider { get; } = new StubImageDrawInfoProvider();

        public StubGLTextureManager(IConfig config, ArchiveCollection archiveCollection)
            : base(config, archiveCollection)
        {
        }

        protected override StubGLTexture GenerateTexture(Image image, string name, ResourceNamespace resourceNamespace, TextureFlags flags = TextureFlags.Default, TextureUpscaleCategory upscaleCategory = TextureUpscaleCategory.None)
        {
            GeneratedCount++;
            return new StubGLTexture(m_nextId++, name, image.Dimension, image.Offset, resourceNamespace);
        }

        protected override StubGLTexture[] GenerateTextureArray(Image[] sourceImages, Dimension dimension, ResourceNamespace resourceNamespace, TextureFlags flags, TextureContext textureContext, out StubGLTexture arrayTexture)
        {
            arrayTexture = new StubGLTexture(m_nextId++, "ARRAY", dimension, default, resourceNamespace);
            return [];
        }

        public override void ReUpload(StubGLTexture texture, Image image, uint[] imagePixels)
        {
        }

        protected override GLFontTexture<StubGLTexture> GenerateFont(Font font, string name)
        {
            var tex = new StubGLTexture(m_nextId++, name, font.Image.Dimension, default, ResourceNamespace.Fonts);
            return new GLFontTexture<StubGLTexture>(tex, font);
        }
    }

    [Fact(DisplayName = "GLTextureManager.TryGet hits TextureTrackerClamp cache for sprites and brightmaps without re-fetching image")]
    public void TryGet_HitsClampedCacheForSpritesAndBrightmaps()
    {
        var config = new Config();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        using var manager = new StubGLTextureManager(config, archives);

        // 1. Seed a sprite image in ImageRetriever and fetch via TryGet(Sprites)
        var spriteImg = new Image(16, 16, ImageType.Argb, (4, 8), ResourceNamespace.Sprites);
        spriteImg.Fill(Color.Red);
        archives.ImageRetriever.Add("TESTA0", ResourceNamespace.Sprites, spriteImg);

        int beforeSprite = manager.GeneratedCount;
        manager.TryGet("TESTA0", ResourceNamespace.Sprites, out StubGLTexture firstSprite).Should().BeTrue();
        manager.GeneratedCount.Should().Be(beforeSprite + 1);

        // Repeat lookup must hit TextureTrackerClamp directly without generating another texture
        manager.TryGet("TESTA0", ResourceNamespace.Sprites, out StubGLTexture secondSprite).Should().BeTrue();
        secondSprite.Should().BeSameAs(firstSprite);
        manager.GeneratedCount.Should().Be(beforeSprite + 1);

        // 2. Seed a brightmap image and fetch via TryGet(Brightmaps, brightmap: def)
        var bmImg = new Image(16, 16, ImageType.Argb, default, ResourceNamespace.Brightmaps);
        bmImg.Fill(Color.White);
        archives.ImageRetriever.Add("BM_TESTA0", ResourceNamespace.Brightmaps, bmImg);

        var bmDef = new BrightmapDefinition
        {
            TargetTexture = "TESTA0",
            BrightmapName = "BM_TESTA0",
            IsFullPath = false
        };

        int beforeBm = manager.GeneratedCount;
        manager.TryGet("BM_TESTA0", ResourceNamespace.Brightmaps, out StubGLTexture firstBm, brightmap: bmDef).Should().BeTrue();
        manager.GeneratedCount.Should().Be(beforeBm + 1);

        // Lookup by a full-path brightmap key (like "sprites/brightmaps/CRBLc0.png") stored in TextureTrackerClamp
        // must hit the cache on subsequent frames WITHOUT needing brightmap.GetImage() to re-decode from archive.
        var fullPathBm = new BrightmapDefinition
        {
            TargetTexture = "CRBLC0",
            BrightmapName = "BM_TESTA0",
            IsFullPath = false
        };
        const string cachedKey = "sprites/brightmaps/CRBLc0.png";
        manager.TryGet(cachedKey, ResourceNamespace.Brightmaps, out StubGLTexture firstFullPathBm, brightmap: fullPathBm).Should().BeTrue();
        int afterFirstFullPath = manager.GeneratedCount;

        // Passing brightmap: null ensures TryGetImage cannot resolve cachedKey — only TextureTrackerClamp can hit!
        manager.TryGet(cachedKey, ResourceNamespace.Brightmaps, out StubGLTexture secondFullPathBm, brightmap: null).Should().BeTrue();
        secondFullPathBm.Should().BeSameAs(firstFullPathBm);
        manager.GeneratedCount.Should().Be(afterFirstFullPath);
    }

    [Fact(DisplayName = "GLTextureManager.TryGet caches cross-namespace Undefined/Global lookups and invalidates on replacement")]
    public void TryGet_CachesCrossNamespaceFallbackAndInvalidatesOnReplace()
    {
        var config = new Config();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        using var manager = new StubGLTextureManager(config, archives);

        // Seed a graphic asset stored under Graphics (not Undefined or Global)
        var hudImg = new Image(32, 32, ImageType.Argb, default, ResourceNamespace.Graphics);
        hudImg.Fill(Color.Blue);
        archives.ImageRetriever.Add("HUDVISOR", ResourceNamespace.Graphics, hudImg);

        int before = manager.GeneratedCount;
        manager.TryGet("HUDVISOR", ResourceNamespace.Undefined, out StubGLTexture firstUndef).Should().BeTrue();
        manager.GeneratedCount.Should().Be(before + 1);

        // Repeat lookup with Undefined and Global must hit the resolved cache without regenerating textures
        manager.TryGet("HUDVISOR", ResourceNamespace.Undefined, out StubGLTexture secondUndef).Should().BeTrue();
        secondUndef.Should().BeSameAs(firstUndef);
        manager.TryGet("HUDVISOR", ResourceNamespace.Global, out StubGLTexture firstGlobal).Should().BeTrue();
        firstGlobal.Should().BeSameAs(firstUndef);
        manager.GeneratedCount.Should().Be(before + 1);

        // Replacing under Global must invalidate the resolved cache so Global returns the new texture
        var replacementImg = new Image(16, 16, ImageType.Argb, default, ResourceNamespace.Global);
        replacementImg.Fill(Color.Green);
        var replacement = manager.CreateOrReplaceTexture("HUDVISOR", ResourceNamespace.Global, replacementImg);
        manager.TryGet("HUDVISOR", ResourceNamespace.Global, out StubGLTexture updatedGlobal).Should().BeTrue();
        updatedGlobal.Should().BeSameAs(replacement);
    }
}
