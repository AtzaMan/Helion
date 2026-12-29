using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Shared;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Zdoom;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util;
using Helion.Util.Assertion;
using Helion.Util.Configs;
using Helion.Util.Container;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Font = Helion.Graphics.Fonts.Font;
using Image = Helion.Graphics.Image;

namespace Helion.Render.OpenGL.Texture;

[Flags]
public enum TextureFlags
{
    Default,
    ClampX = 1,
    ClampY = 2,
}

public readonly record struct ArrayTextureImage(Image Image, Dimension OriginalDimension);
public delegate ArrayTextureImage GetImageFunc(int index);

public abstract class GLTextureManager<GLTextureType> : IRendererTextureManager, IArrayTextureLookup
    where GLTextureType : GLTexture
{
    protected readonly IConfig Config;
    protected readonly ArchiveCollection ArchiveCollection;
    protected readonly ResourceTracker<GLTextureType> TextureTracker = new();
    protected readonly ResourceTracker<GLTextureType> TextureTrackerClamp = new();
    private readonly Dictionary<string, GLTextureType>[] m_resolvedTryGetCache;
    private readonly Dictionary<string, GLFontTexture<GLTextureType>> m_fonts = new(StringComparer.OrdinalIgnoreCase);
    internal readonly LookupArray<ArrayTextureData<GLTextureType>?> ArrayTextures = new();
    private bool m_disposed;

    private TextureManager TextureManager => ArchiveCollection.TextureManager;

    public abstract IImageDrawInfoProvider ImageDrawInfoProvider { get; }

    /// <summary>
    /// The null texture, intended to be used when the actual texture
    /// cannot be found.
    /// </summary>
    public GLTextureType NullTexture { get; }
    public GLTextureType TransparentNullTexture { get; }

    /// <summary>
    /// A fully white texture that can be used for drawing shapes of a
    /// solid color.
    /// </summary>
    public GLTextureType WhiteTexture { get; }

    public GLTextureType BlackTexture { get; }

    /// <summary>
    /// The null sprite rotation for when a sprite cannot be found.
    /// </summary>
    public SpriteRotation NullSpriteRotation { get; }

    /// <summary>
    /// The null font, intended to be used when a font cannot be found.
    /// </summary>
    public GLFontTexture<GLTextureType> NullFont { get; }

    protected GLTextureManager(IConfig config, ArchiveCollection archiveCollection)
    {
        Config = config;
        ArchiveCollection = archiveCollection;
        int nsCount = Enum.GetValues<ResourceNamespace>().Length;
        m_resolvedTryGetCache = new Dictionary<string, GLTextureType>[nsCount];
        for (int i = 0; i < nsCount; i++)
            m_resolvedTryGetCache[i] = new Dictionary<string, GLTextureType>(StringComparer.OrdinalIgnoreCase);
        NullTexture = config.Render.NullTexture ? CreateNullTexture() : CreateTransparentNullTexture();
        TransparentNullTexture = config.Render.NullTexture ? CreateTransparentNullTexture() : NullTexture;
        WhiteTexture = CreateWhiteTexture();
        BlackTexture = GenerateTexture(Image.CreateBlackImage(), "NULLBLACK", ResourceNamespace.Global, TextureFlags.Default, TextureUpscaleCategory.None);
        NullSpriteRotation = CreateNullSpriteRotation();
        NullFont = CreateNullFont();
    }

    private SpriteRotation CreateNullSpriteRotation()
    {
        SpriteRotation spriteFrame = new(new Resources.Texture("NULL", ResourceNamespace.Sprites, 0), false);
        spriteFrame.Texture.RenderStore = NullTexture;
        return spriteFrame;
    }

    ~GLTextureManager()
    {
        ReleaseUnmanagedResources(disposing: false);
    }

    public virtual void DestroyTextureArrays(TextureContext textureContext)
    {
        if (!ArrayTextures.TryGetValue((int)textureContext, out var arrayTextureData))
            return;

        arrayTextureData.Destroy();
        ArrayTextures.Set((int)textureContext, null);
        ClearResolvedTryGetCache();
    }

    public virtual void ProcessPendingUpscaleWork() { }

    public bool TryGet(string name, [NotNullWhen(true)] out IRenderableTextureHandle? handle, ResourceNamespace? specificNamespace = null, int upscalingFactor = 1, BrightmapDefinition? brightmap = null)
    {
        if (TryGet(name, specificNamespace ?? ResourceNamespace.Undefined, out GLTextureType texture, upscalingFactor, brightmap))
        {
            handle = texture;
            return true;
        }

        handle = null;
        return false;
    }

    protected void InsertTrackedTexture(ResourceTracker<GLTextureType> tracker, string name, ResourceNamespace resourceNamespace, GLTextureType texture)
    {
        var previous = tracker.GetOnly(name, resourceNamespace);
        tracker.Insert(name, resourceNamespace, texture);
        InvalidateResolvedTryGetCache(name);
        if (previous != null && !ReferenceEquals(previous, texture))
            previous.DeferDispose();
    }

    private void InvalidateResolvedTryGetCache(string name)
    {
        for (int i = 0; i < m_resolvedTryGetCache.Length; i++)
        {
            if (m_resolvedTryGetCache[i].Count > 0)
                m_resolvedTryGetCache[i].Remove(name);
        }
    }

    private void ClearResolvedTryGetCache()
    {
        for (int i = 0; i < m_resolvedTryGetCache.Length; i++)
            m_resolvedTryGetCache[i].Clear();
    }

    public void RegisterTexture(string name, IRenderableTextureHandle handle, ResourceNamespace resourceNamespace)
    {
        if (handle is GLTextureType textureType)
            InsertTrackedTexture(TextureTracker, name, resourceNamespace, textureType);
    }

    public IEnumerable<string> GetNames(ResourceNamespace specificNamespace)
    {
        return ArchiveCollection.ImageRetriever.GetNames(specificNamespace);
    }

    /// <summary>
    /// Checks if the texture manager contains the image.
    /// </summary>
    /// <param name="name">The name of the image.</param>
    /// <returns>True if it does, false if not.</returns>
    public bool Contains(string name)
    {
        return TryGet(name, ResourceNamespace.Global, out _);
    }

    public bool TryGetImage(string name, [NotNullWhen(true)] out Image? image, ResourceNamespace? specificNamespace = null, int upscalingFactor = 1, BrightmapDefinition? brightmap = null)
    {
        if (TryGetImage(name, specificNamespace ?? ResourceNamespace.Undefined, out image, out _, upscalingFactor, brightmap))
        {
            return true;
        }

        image = null;
        return false;
    }

    public bool TryGetImage(string name, ResourceNamespace priorityNamespace, 
        [NotNullWhen(true)] out Image? image, out ResourceNamespace fetchedNamespace, int upscalingFactor = 1, BrightmapDefinition? brightmap = null)
    {
        // The reason we do this check before checking other namespaces is
        // that we can end up missing the texture for the namespace in some
        // pathological scenarios. Suppose we draw some texture that shares
        // a name with some flat. Then suppose we try to draw the flat. If
        // we check the GL texture cache first, we will find the texture
        // and miss the flat and then never know that there is a specific
        // flat that should have been used.
        fetchedNamespace = priorityNamespace;
        if (brightmap != null)
            image = brightmap.GetImage(ArchiveCollection.ImageRetriever);
        else if (priorityNamespace == ResourceNamespace.Undefined)
        {
            image = ArchiveCollection.ImageRetriever.Get(name, priorityNamespace);
            if (image != null)
                fetchedNamespace = image.Namespace;
        }
        else
            image = ArchiveCollection.ImageRetriever.GetOnly(name, priorityNamespace);

        if (image == null)
        {
            // Note that because we are getting any texture, we don't want to
            // use the provided namespace since if we ask for a flat, but get a
            // texture, and then index it as a flat... things probably go bad.
            image = ArchiveCollection.ImageRetriever.Get(name, priorityNamespace);
            if (image == null && name.Contains('/'))
            {
                image = ArchiveCollection.ImageRetriever.GetByFullPath(name, priorityNamespace)
                    ?? ArchiveCollection.ImageRetriever.GetByFullPath(name, ResourceNamespace.Graphics)
                    ?? ArchiveCollection.ImageRetriever.GetByFullPath(name, ResourceNamespace.Global);
            }
            if (image != null)
                fetchedNamespace = image.Namespace;
        }

        if (image != null)
        {
            if (upscalingFactor > 1 && image.LogicalDimension == image.Dimension)
                image = image.GetUpscaled(upscalingFactor);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets the texture, with priority given to the namespace provided. If
    /// it cannot be found, the null texture handle is used instead.
    /// </summary>
    /// <param name="name">The texture name.</param>
    /// <param name="priorityNamespace">The namespace to search first.
    /// </param>
    /// <param name="texture">The populated texture. This will either be
    /// the texture you want, or it will be the null image texture.</param>
    /// <returns>True if the texture was found, false if it was not found
    /// and the out value is the null texture handle.</returns>
    public bool TryGet(string name, ResourceNamespace priorityNamespace, out GLTextureType texture, int upscalingFactor = 1, BrightmapDefinition? brightmap = null)
    {
        texture = NullTexture;
        if (name == Constants.NoTexture)
            return false;

        GLTextureType? textureForNamespace = priorityNamespace is ResourceNamespace.Sprites or ResourceNamespace.Brightmaps
            ? TextureTrackerClamp.GetOnly(name, priorityNamespace) ?? TextureTracker.GetOnly(name, priorityNamespace)
            : TextureTracker.GetOnly(name, priorityNamespace);
        if (textureForNamespace != null)
        {
            texture = textureForNamespace;
            return true;
        }

        bool useResolvedCache = upscalingFactor == 1 && brightmap == null && (uint)priorityNamespace < (uint)m_resolvedTryGetCache.Length;
        if (useResolvedCache &&
            m_resolvedTryGetCache[(int)priorityNamespace].TryGetValue(name, out var cachedTexture) &&
            !cachedTexture.IsDisposed)
        {
            texture = cachedTexture;
            return true;
        }

        if (TryGetImage(name, priorityNamespace, out var image, out var fetchedNameSpace, upscalingFactor, brightmap))
        {
            var upscaleCategory = ResolveTryGetUpscaleCategory(priorityNamespace, fetchedNameSpace, brightmap != null, upscalingFactor);
            texture = CreateTexture(image, name, fetchedNameSpace, repeatY: true, upscaleCategory: upscaleCategory);
            if (useResolvedCache)
                m_resolvedTryGetCache[(int)priorityNamespace][name] = texture;
            return true;
        }

        // Now that nothing in the desired namespace was found, we will
        // accept anything.
        var anyTexture = TextureTracker.Get(name, priorityNamespace) ?? TextureTrackerClamp.Get(name, priorityNamespace);
        if (anyTexture != null)
        {
            texture = anyTexture;
            if (useResolvedCache)
                m_resolvedTryGetCache[(int)priorityNamespace][name] = texture;
            return true;
        }

        return false;
    }

    public GLTextureType GetTexture(int index, bool repeatY = true)
    {
        var texture = TextureManager.GetTexture(index);
        var renderTexture = repeatY ? texture.RenderStore : texture.RenderStoreClamp;

        if (renderTexture == null)
        {
            TextureManager.EnsureTextureImageLoaded(index);
            renderTexture = (texture.Image != null)
                ? CreateTexture(texture.Image, texture.Name, texture.Image.Namespace, repeatY, upscaleCategory: TextureUpscaleCategory.Textures)
                : CreateTexture(texture.Image, repeatY);
            texture.SetGLTexture(renderTexture, repeatY);
            AttachHeightmap((GLTextureType)renderTexture, texture, repeatY ? TextureFlags.Default : TextureFlags.ClampY);
        }

        return (GLTextureType)renderTexture;
    }

    protected virtual void AttachHeightmap(GLTextureType glTexture, Resources.Texture texture, TextureFlags flags) { }
    protected virtual void AttachHeightmapArray(GLTextureType arrayTexture, Span<Resources.Texture> textures, Dimension dimension, TextureFlags flags) { }

    public bool CreateTextureArray(Span<Resources.Texture> textures, TextureContext textureContext, TextureFlags textureFlags, Dimension dimension, bool addToTextureTracker)
    {
        if (textures.Length == 0)
            return false;

        Assert.Precondition(textures.Length <= GLInfo.MaxArrayLayers, $"Texture array overflow {textures.Length} > {GLInfo.MaxArrayLayers}");

        if (textures.Length > GLInfo.MaxArrayLayers)
            return false;

        var images = new Image[textures.Length];
        for (int i = 0; i < textures.Length; i++)
        {
            var texture = textures[i];
            // TextureManager doesn't manage sprite textures. Using the index here will cause it to load the wrong texture index.
            if (texture.Namespace != ResourceNamespace.Sprites)
                TextureManager.EnsureTextureImageLoaded(texture.Index);

            Assert.Precondition(texture.Image != null, "Texture must have an image");

            var image = texture.Image ?? new Image(default, ImageType.Argb);
            images[i] = image;
            textures[i] = texture;
        }

        var arrayNamespace = textureContext switch
        {
            TextureContext.WorldSprites => ResourceNamespace.Sprites,
            TextureContext.Hud => ResourceNamespace.Graphics,
            _ => ResourceNamespace.Textures,
        };

        var arraySubTextures = GenerateTextureArray(images, dimension, arrayNamespace, textureFlags, textureContext, out var arrayTexture);

        for (int i = 0; i < images.Length; i++)
        {
            var glTexture = arraySubTextures[i];
            var texture = textures[i];
            SetDebugName(glTexture, texture);
            texture.SetGLTexture(glTexture, (textureFlags & TextureFlags.ClampY) == 0);

            // TODO make less stupid
            if (addToTextureTracker)
                InsertTrackedTexture(TextureTracker, texture.Name, ResourceNamespace.Undefined, glTexture);
        }

        if (!ArrayTextures.TryGetValue((int)textureContext, out var arrayTextureData))
        {
            arrayTextureData = new(textureContext);
            ArrayTextures.Set((int)textureContext, arrayTextureData);
        }

        if (textureContext == TextureContext.WorldArray)
            AttachHeightmapArray(arrayTexture, textures, dimension, textureFlags);

        arrayTextureData.Add(arrayTexture, arraySubTextures, textures, images, dimension, textureFlags, arrayNamespace);
        return true;
    }

    [Conditional("DEBUG")]
    private static void SetDebugName(GLTextureType glTexture, Resources.Texture texture)
    {
        glTexture.Name = $"{glTexture.Name} {texture.Index}:{texture.Name}";
    }

    public int GetWorldArrayTextureHandle(int textureHandle, bool repeatY)
    {
        if (ArrayTextures.TryGetValue((int)TextureContext.WorldArray, out var arrayTextureData))
            return arrayTextureData.GetArrayTextureHandle(textureHandle, repeatY ? TextureFlags.Default : TextureFlags.ClampY);

        return textureHandle;
    }

    public bool TryGetTexture(int textureIndex, TextureContext textureContext, [NotNullWhen(true)] out Resources.Texture? texture)
    {
        if (!ArrayTextures.TryGetValue((int)textureContext, out var arrayTextureData))
            {
            texture = null;
            return false;
        }

        return arrayTextureData.TryGetTexture(textureIndex, out texture);
    }

    public GLTextureType? GetBrightmapTexture(int index, bool repeatY = true)
    {
        var texture = TextureManager.GetTexture(index);
        var renderTexture = repeatY ? texture.BrightmapRenderStore : texture.BrightmapRenderStoreClamp;

        if (renderTexture == null && texture.BrightmapImage != null)
        {
            renderTexture = CreateBrightMapTexture(texture.BrightmapImage, $"[BRIGHTMAP] {texture.Name}", ResourceNamespace.Brightmaps, repeatY);
            texture.SetBrightmapGLTexture(renderTexture, repeatY);
        }

        return (GLTextureType?)renderTexture;
    }

    /// <summary>
    /// Get a sprite rotation.
    /// </summary>
    /// <param name="spriteDefinition">The sprite definition.</param>
    /// <param name="frame">Sprite frame.</param>
    /// <param name="rotation">Rotation.</param>
    /// <returns>Returns a SpriteRotation if sprite name, frame, and rotation are valid. Otherwise null.</returns>
    public SpriteRotation GetSpriteRotation(SpriteDefinition spriteDefinition, int frame, uint rotation, int colorMapIndex)
    {
        SpriteRotation? spriteRotation = spriteDefinition.GetSpriteRotationRaw(frame, rotation);
        if (spriteRotation == null)
            return NullSpriteRotation;

        if (!ArchiveCollection.PaletteColorMode && colorMapIndex > 0)
        {
            // For true color mode the image needs to be recreated using a different palette
            if (spriteRotation.TryGetTranslationRotation(colorMapIndex, out var translationRotation))
                return translationRotation;

            if (colorMapIndex >= ArchiveCollection.Definitions.Colormaps.Count)
                return NullSpriteRotation;

            string translatedName = spriteRotation.Texture.Name + "-ColorMap-" + colorMapIndex;
            var texture = new Resources.Texture(translatedName, ResourceNamespace.Sprites, 0)
            {
                Image = ArchiveCollection.ImageRetriever.GetOnlyMapped(translatedName, spriteRotation.Texture.Name, ResourceNamespace.Sprites,
                    colorTranslation: ArchiveCollection.Definitions.Colormaps[colorMapIndex].IndexLayer(0)),
            };

            var brightmap = ArchiveCollection.GetBrightmapFor(spriteRotation.Texture.Name, ResourceNamespace.Sprites);
            texture.BrightmapImage = brightmap?.GetImage(ArchiveCollection.ImageRetriever);
            bool brightmapNoFullbright = brightmap?.DisableFullbright ?? false;

            var brightmapTexture = CreateBrightMapTexture(texture.BrightmapImage, spriteRotation.Texture.Name, ResourceNamespace.Brightmaps);

            translationRotation = new SpriteRotation(texture, spriteRotation.Mirror, brightmapNoFullbright)
            {
                RenderStore = CreateOnDemandSpriteTexture(texture.Image, translatedName, texture.BrightmapImage != null, TextureUpscaleCategory.Sprites),
                BrightmapRenderStore = brightmapTexture
            };

            spriteRotation.SetTranslationRotation(colorMapIndex, translationRotation);
            return translationRotation;
        }
        else
        {
            if (spriteRotation.RenderStore == null || spriteRotation.BrightmapRenderStore == null)
                spriteDefinition.EnsureRotationLoaded(spriteRotation);
            spriteRotation.RenderStore ??= CreateOnDemandSpriteTexture(
                spriteRotation.Texture.Image,
                spriteRotation.Texture.Name,
                spriteRotation.Texture.BrightmapImage != null,
                TextureUpscaleCategory.Sprites);
            spriteRotation.BrightmapRenderStore ??= CreateBrightMapTexture(spriteRotation.Texture.BrightmapImage, spriteRotation.Texture.Name, ResourceNamespace.Brightmaps);
        }

        return spriteRotation;
    }

    public SpriteRotation GetSpriteRotationForShadow(SpriteDefinition spriteDefinition, int frame, uint rotation)
    {
        SpriteRotation? spriteRotation = spriteDefinition.GetSpriteRotationRaw(frame, rotation);
        if (spriteRotation == null)
            return NullSpriteRotation;

        if (spriteRotation.RenderStore != null)
            return spriteRotation;

        spriteDefinition.EnsureRotationDiffuseLoaded(spriteRotation);
        bool hasBrightmap = ArchiveCollection.GetBrightmapFor(spriteRotation.Texture.Name, ResourceNamespace.Sprites) != null ||
            (ArchiveCollection.Definitions.RetroBrightmapsDefinition != null &&
             ArchiveCollection.Definitions.RetroBrightmapsDefinition.TryGetTextureFullBright(ResourceNamespace.Sprites, spriteRotation.Texture.Name, out _));
        spriteRotation.RenderStore = CreateOnDemandSpriteTexture(
            spriteRotation.Texture.Image,
            spriteRotation.Texture.Name,
            hasBrightmap,
            TextureUpscaleCategory.Sprites);
        return spriteRotation;
    }

    protected virtual GLTextureType CreateOnDemandSpriteTexture(Image? image, string name, bool hasBrightmap, TextureUpscaleCategory upscaleCategory)
    {
        return CreateTexture(image, name, ResourceNamespace.Sprites, repeatY: false, upscaleCategory: upscaleCategory);
    }

    public SpriteDefinition? GetSpriteDefinition(int spriteIndex)
    {
        SpriteDefinition? spriteDef = TextureManager.GetSpriteDefinition(spriteIndex);
        return spriteDef;
    }

    /// <summary>
    /// Gets the texture, with priority given to the sprite namespace. If
    /// it cannot be found, the null texture handle is returned.
    /// </summary>
    /// <param name="name">The flat texture name.</param>
    /// <param name="texture">The populated texture. This will either be
    /// the texture you want, or it will be the null image texture.</param>
    /// <returns>True if the texture was found, false if it was not found
    /// and the out value is the null texture handle.</returns>
    public bool TryGetSprite(string name, out GLTextureType texture)
    {
        return TryGet(name, ResourceNamespace.Sprites, out texture);
    }

    /// <summary>
    /// Gets the font for the name, or returns a default font that will
    /// contain null images.
    /// </summary>
    /// <param name="name">The name of the font.</param>
    /// <returns>The font for the provided name, otherwise the 'Null
    /// texture' (which isn't null but is made up of textures that are the
    /// missing texture image).</returns>
    public GLFontTexture<GLTextureType> GetFont(string name)
    {
        if (m_fonts.TryGetValue(name, out GLFontTexture<GLTextureType>? existingFontTexture))
            return existingFontTexture;

        Font? font = ArchiveCollection.GetFont(name);
        if (font != null)
            return CreateNewFont(font, name);

        return NullFont;
    }

    public IRenderableTextureHandle CreateOrReplaceTexture(string name, ResourceNamespace resourceNamespace, Image image, bool repeatY = true)
    {
        GLTextureType? existingTexture = TextureTracker.GetOnly(name, resourceNamespace);
        if (existingTexture == null)
        {
            GLTextureType newTexture = CreateTexture(image, null, ResourceNamespace.Global, repeatY, TextureUpscaleCategory.None);
            InsertTrackedTexture(TextureTracker, name, resourceNamespace, newTexture);
            return newTexture;
        }
        else
        {
            ReUpload(existingTexture, image, image.m_pixels);
            return existingTexture;
        }
    }

    public void RemoveTexture(string name, ResourceNamespace resourceNamespace)
    {
        InvalidateResolvedTryGetCache(name);
        var previous = TextureTracker.GetOnly(name, resourceNamespace);
        TextureTracker.Remove(name, resourceNamespace);
        previous?.DeferDispose();

        var previousClamp = TextureTrackerClamp.GetOnly(name, resourceNamespace);
        TextureTrackerClamp.Remove(name, resourceNamespace);
        if (previousClamp != null && !ReferenceEquals(previousClamp, previous))
            previousClamp.DeferDispose();
    }

    public virtual void Dispose()
    {
        ReleaseUnmanagedResources(disposing: true);
        GLTexture.FlushDeferredDeletes();
        GC.SuppressFinalize(this);
    }

    protected static int CalculateMipmapLevels(Dimension dimension)
    {
        int smallerAxis = Math.Min(dimension.Width, dimension.Height);
        return (int)Math.Floor(Math.Log(smallerAxis, 2));
    }

    public GLTextureType CreateBrightMapTexture(Image? image, string? name, ResourceNamespace resourceNamespace, bool repeatY = true)
    {
        var texture = CreateTexture(image, name, resourceNamespace, repeatY, TextureUpscaleCategory.None);
        // Ensure that the brightmap texture is the null transparent texture. The debug option creates red/black checker texture for NullTexture.
        if (texture == NullTexture)
            return TransparentNullTexture;
        return texture;
    }

    public GLTextureType CreateTexture(Image? image, bool repeatY) => CreateTexture(image, null, ResourceNamespace.Global, repeatY, TextureUpscaleCategory.None);

    public GLTextureType CreateTexture(Image? image, string? name, ResourceNamespace resourceNamespace, bool repeatY = true, TextureUpscaleCategory? upscaleCategory = null)
    {
        repeatY = resourceNamespace != ResourceNamespace.Sprites && resourceNamespace != ResourceNamespace.Brightmaps && repeatY;
        var textureTracker = GetTextureTracker(repeatY);
        GLTextureType? texture;
        if (name != null)
        {
            texture = textureTracker.GetOnly(name, resourceNamespace);
            if (texture != null)
                return texture;
        }

        if (image == null)
        {
            texture = NullTexture;
            return texture;
        }

        TextureFlags flags = repeatY ? TextureFlags.Default : TextureFlags.ClampY;
        var resolvedCategory = upscaleCategory ?? ResolveDefaultUpscaleCategory(resourceNamespace);
        texture = GenerateTexture(image, name ?? string.Empty, resourceNamespace, flags, resolvedCategory);
        if (name != null)
            InsertTrackedTexture(textureTracker, name, resourceNamespace, texture);

        return texture;
    }

    protected static TextureUpscaleCategory ResolveDefaultUpscaleCategory(ResourceNamespace ns) => ns switch
    {
        ResourceNamespace.Textures or ResourceNamespace.Flats => TextureUpscaleCategory.Textures,
        ResourceNamespace.Sprites => TextureUpscaleCategory.Sprites,
        ResourceNamespace.Graphics or ResourceNamespace.Global or ResourceNamespace.Undefined => TextureUpscaleCategory.Hud,
        _ => TextureUpscaleCategory.None,
    };

    private static TextureUpscaleCategory ResolveTryGetUpscaleCategory(ResourceNamespace priorityNamespace, ResourceNamespace fetchedNamespace, bool isBrightmap, int explicitUpscalingFactor)
    {
        if (isBrightmap || explicitUpscalingFactor > 1)
            return TextureUpscaleCategory.None;
        if (priorityNamespace == ResourceNamespace.Brightmaps || fetchedNamespace == ResourceNamespace.Brightmaps || fetchedNamespace == ResourceNamespace.Fonts)
            return TextureUpscaleCategory.None;
        if (priorityNamespace == ResourceNamespace.Sprites)
            return TextureUpscaleCategory.Sprites;
        if (priorityNamespace is ResourceNamespace.Textures or ResourceNamespace.Flats)
            return TextureUpscaleCategory.Textures;
        return TextureUpscaleCategory.Hud;
    }

    private ResourceTracker<GLTextureType> GetTextureTracker(bool repeatY) =>
        repeatY ? TextureTracker : TextureTrackerClamp;

    protected void DeleteTexture(GLTextureType texture, string name, ResourceNamespace resourceNamespace)
    {
        InvalidateResolvedTryGetCache(name);
        TextureTracker.Remove(name, resourceNamespace);
        TextureTrackerClamp.Remove(name, resourceNamespace);
        texture.Dispose();
    }

    private void ReleaseUnmanagedResources(bool disposing)
    {
        if (m_disposed)
            return;

        static void DisposeTex(GLTexture? tex, bool direct)
        {
            if (tex == null) return;
            if (direct) tex.Dispose();
            else tex.DeferDispose();
        }

        DisposeTex(NullTexture, disposing);
        DisposeTex(WhiteTexture, disposing);
        DisposeTex(BlackTexture, disposing);
        if (disposing)
            NullFont.Dispose();
        else
            NullFont.Texture.DeferDispose();

        foreach (var texture in TextureTracker.GetValues())
            DisposeTex(texture, disposing);

        foreach (var texture in TextureTrackerClamp.GetValues())
            DisposeTex(texture, disposing);

        if (disposing)
        {
            var arrayTextureData = ArrayTextures.GetData();
            for (int i = 0; i < arrayTextureData.Length; i++)
            {
                var data = arrayTextureData[i];
                data?.Destroy();
            }
        }

        foreach (var pair in m_fonts)
        {
            if (disposing)
                pair.Value.Dispose();
            else
                pair.Value.Texture.DeferDispose();
        }

        ClearResolvedTryGetCache();
        m_disposed = true;
    }

    protected abstract GLTextureType GenerateTexture(Image image, string name, ResourceNamespace resourceNamespace, TextureFlags flags = TextureFlags.Default, TextureUpscaleCategory upscaleCategory = TextureUpscaleCategory.None);
    protected abstract GLTextureType[] GenerateTextureArray(Image[] sourceImages, Dimension dimension, ResourceNamespace resourceNamespace, TextureFlags flags, TextureContext textureContext, out GLTextureType arrayTexture);

    public abstract void ReUpload(GLTextureType texture, Image image, uint[] imagePixels);

    protected abstract GLFontTexture<GLTextureType> GenerateFont(Font font, string name);

    private GLTextureType CreateNullTexture()
    {
        return GenerateTexture(Image.NullImage, "NULL", ResourceNamespace.Global, TextureFlags.Default, TextureUpscaleCategory.None);
    }

    private GLTextureType CreateTransparentNullTexture()
    {
        return GenerateTexture(Image.TransparentImage, "NULL", ResourceNamespace.Global, TextureFlags.Default, TextureUpscaleCategory.None);
    }

    private GLTextureType CreateWhiteTexture()
    {
        Image whiteImage = new(1, 1, ImageType.Argb);
        whiteImage.Fill(Color.White);

        return GenerateTexture(whiteImage, "NULLWHITE", ResourceNamespace.Global, TextureFlags.Default, TextureUpscaleCategory.None);
    }

    private GLFontTexture<GLTextureType> CreateNullFont()
    {
        const string NullFontName = "NULL";

        Dictionary<char, Glyph> glyphs = new()
        {
            ['?'] = new Glyph('?', Box2F.UnitBox, Box2I.UnitBox)
        };

        Font font = new(NullFontName, glyphs, Image.NullImage);
        return GenerateFont(font, NullFontName);
    }

    private GLFontTexture<GLTextureType> CreateNewFont(Font font, string name)
    {
        GLFontTexture<GLTextureType> fontTexture = GenerateFont(font, name);

        DeleteOldFontIfAny(name);
        m_fonts[name] = fontTexture;

        return fontTexture;
    }

    private void DeleteOldFontIfAny(string name)
    {
        if (m_fonts.TryGetValue(name, out GLFontTexture<GLTextureType>? texture))
        {
            texture.Dispose();
            m_fonts.Remove(name);
        }
    }
}
