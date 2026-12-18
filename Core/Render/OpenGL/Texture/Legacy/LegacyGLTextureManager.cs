using Helion.Geometry;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Util;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Util.Configs;
using Helion.Util.Extensions;
using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;
using static Helion.Util.Assertion.Assert;

namespace Helion.Render.OpenGL.Texture.Legacy;

public class LegacyGLTextureManager : GLTextureManager<GLLegacyTexture>
{
    public override IImageDrawInfoProvider ImageDrawInfoProvider { get; }
    public GLLegacyTexture NullHeightmapTexture { get; }
    private bool m_disposed;

    private readonly List<GLLegacyTexture> m_registeredTextures = [];

    public LegacyGLTextureManager(IConfig config, ArchiveCollection archiveCollection) :
        base(config, archiveCollection)
    {
        ImageDrawInfoProvider = new GLLegacyImageDrawInfoProvider(this);
        NullHeightmapTexture = CreateHeightmapTextureArray([null], new Dimension(1, 1), "[NULL HEIGHTMAP]", TextureFlags.ClampX | TextureFlags.ClampY);

        Config.Render.Filter.Texture.OnChanged += HandleFilterChange;
        Config.Render.Anisotropy.OnChanged += HandleAnisotropyChange;
    }

    // Deals with setting parameters for config changes (filter and anistropy)
    public void RegisterTexture(GLLegacyTexture texture)
    {
        m_registeredTextures.Add(texture);
    }

    public void UnRegisterTexture(GLLegacyTexture texture)
    {
        m_registeredTextures.Remove(texture);
    }

    public GLLegacyTexture GetParentArrayTexture(int index, bool repeatY = true)
    {
        var texture = GetTexture(index, repeatY);
        return texture.ParentArrayTexture ?? texture;
    }

    private void HandleFilterChange(object? sender, FilterType e)
    {
        UpdateTextureTrackerFilter(TextureTracker);
        UpdateTextureTrackerFilter(TextureTrackerClamp);

        foreach (GLLegacyTexture texture in m_registeredTextures)
        {
            texture.Bind();
            SetTextureFilter(texture.Target);
            texture.Unbind();
        }
    }

    private void UpdateTextureTrackerFilter(ResourceTracker<GLLegacyTexture> tracker)
    {
        foreach (var key in tracker.GetKeys())
        {
            foreach (var texture in tracker.GetValues(key))
            {
                texture.Bind();
                SetTextureFilter(texture.Target);
                texture.Unbind();
            }
        }
    }

    private void HandleAnisotropyChange(object? sender, int e)
    {
        foreach (GLLegacyTexture texture in TextureTracker.GetValues())
        {
            texture.Bind();
            SetAnisotropicFiltering(texture.Target);
            texture.Unbind();
        }

        foreach (GLLegacyTexture texture in TextureTrackerClamp.GetValues())
        {
            texture.Bind();
            SetAnisotropicFiltering(texture.Target);
            texture.Unbind();
        }

        foreach (GLLegacyTexture texture in m_registeredTextures)
        {
            texture.Bind();
            SetAnisotropicFiltering(texture.Target);
            texture.Unbind();
        }
    }

    ~LegacyGLTextureManager()
    {
        FailedToDispose(this);
        PerformDispose();
    }

    private unsafe void UploadAndSetParameters3D(GLLegacyTexture texture, GetImageFunc getImage, int imageLength, string name, ResourceNamespace resourceNamespace, TextureFlags flags, 
        Dimension dimensions, Action<int, Image, Dimension> onUploadImage)
    {
        GL.BindTexture(texture.Target, texture.TextureId);
        flags = GetFlagsForNamespace(resourceNamespace, flags);

        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, dimensions.Width, dimensions.Height, imageLength, 0,
            PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, texture.TextureId, $"Texture: {name} ({flags})");

        for (int i = 0; i < imageLength; i++)
        {
            var (image, actualDimension) = getImage(i);
            Precondition(image.Dimension == dimensions, $"Incorrect array texture sub image dimension. {dimensions} vs {image.Dimension}");
            fixed (uint* pixelPtr = image.GetGlTexturePixels(ShaderVars.PaletteColorMode))
            {
                IntPtr ptr = new(pixelPtr);
                GL.TexSubImage3D(texture.Target, 0, 0, 0, zoffset: i, image.Width, image.Height,
                    depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
            onUploadImage(i, image, actualDimension);
        }

        GL.GenerateMipmap(GenerateMipmapTarget.Texture2DArray);
        SetTextureParameters(texture.Target, flags);

        GL.BindTexture(texture.Target, 0);
        texture.Flags = flags;
    }

    private static TextureFlags GetFlagsForNamespace(ResourceNamespace resourceNamespace, TextureFlags flags)
    {
        if (resourceNamespace == ResourceNamespace.Sprites ||
            resourceNamespace == ResourceNamespace.Brightmaps ||
            resourceNamespace == ResourceNamespace.Graphics ||
            resourceNamespace == ResourceNamespace.Undefined)
            flags = TextureFlags.ClampX | TextureFlags.ClampY;
        return flags;
    }

    public unsafe void UploadAndSetParameters(GLLegacyTexture texture, Image image, string name, ResourceNamespace resourceNamespace, TextureFlags flags)
    {
        GL.BindTexture(texture.Target, texture.TextureId);
        flags = GetFlagsForNamespace(resourceNamespace, flags);

        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, texture.TextureId, $"Texture: {name} ({flags})");

        fixed (uint* pixelPtr = image.GetGlTexturePixels(ShaderVars.PaletteColorMode))
        {
            IntPtr ptr = new(pixelPtr);
            if (texture.Target == TextureTarget.Texture2DArray)
            {
                GL.TexImage3D(texture.Target, 0, PixelInternalFormat.Rgba8, image.Width, image.Height, 1, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

                GL.TexSubImage3D(texture.Target, 0, 0, 0, 0, image.Width, image.Height, depth: 1, 
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
            else
            {
                // Because the C# image format is 'ARGB', we can get it into the
                // RGBA format by doing a BGRA format and then reversing it.
                GL.TexImage2D(texture.Target, 0, PixelInternalFormat.Rgba8, image.Width, image.Height, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
        }

        GL.GenerateMipmap(texture.Target == TextureTarget.Texture2DArray ? GenerateMipmapTarget.Texture2DArray : GenerateMipmapTarget.Texture2D);
        SetTextureParameters(texture.Target, flags);

        GL.BindTexture(texture.Target, 0);
        texture.Flags = flags;
    }

    public unsafe override void ReUpload(GLLegacyTexture texture, Image image, uint[] imagePixels)
    {
        GL.BindTexture(texture.Target, texture.TextureId);

        fixed (uint* pixelPtr = imagePixels)
        {
            IntPtr ptr = new(pixelPtr);
            if (texture.Target == TextureTarget.Texture2DArray)
            {
                GL.TexSubImage3D(texture.Target, 0, 0, 0, 0, image.Width, image.Height, depth: 1,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
            else
            {
                GL.TexSubImage2D(texture.Target, 0, 0, 0, image.Width, image.Height,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
        }

        GL.BindTexture(texture.Target, 0);
    }

    /// <summary>
    /// Creates a new texture. The caller is responsible for disposing it.
    /// </summary>
    /// <param name="image">The image that makes up this texture.</param>
    /// <param name="name">The name of the texture.</param>
    /// <param name="resourceNamespace">What namespace the texture is from.
    /// </param>
    /// <returns>A new texture.</returns>
    protected override void AttachHeightmap(GLLegacyTexture glTexture, Resources.Texture texture, TextureFlags flags)
    {
        if (glTexture == NullTexture || glTexture == TransparentNullTexture || glTexture.HeightmapArrayTexture != null)
            return;

        var gldefs = ArchiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasParallaxMaterials)
            return;

        var mat = gldefs.FindParallaxMaterial(texture.Name, texture.Namespace);
        if (mat == null)
            return;

        var img = ArchiveCollection.ImageRetriever.GetByFullPath(mat.HeightmapPath, ResourceNamespace.Undefined);
        if (img == null || img.Width <= 0 || img.Height <= 0)
            return;

        glTexture.HeightmapArrayTexture = CreateHeightmapTextureArray([img], new Dimension(img.Width, img.Height), $"[HEIGHTMAP] {texture.Name}", flags);
    }

    protected override void AttachHeightmapArray(GLLegacyTexture arrayTexture, Span<Resources.Texture> textures, Dimension dimension, TextureFlags flags)
    {
        var gldefs = ArchiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasParallaxMaterials || textures.Length == 0)
            return;

        Image?[]? heightImages = null;
        int maxW = 0;
        int maxH = 0;

        for (int i = 0; i < textures.Length; i++)
        {
            var tex = textures[i];
            var mat = gldefs.FindParallaxMaterial(tex.Name, tex.Namespace);
            if (mat == null)
                continue;

            var img = ArchiveCollection.ImageRetriever.GetByFullPath(mat.HeightmapPath, ResourceNamespace.Undefined);
            if (img == null || img.Width <= 0 || img.Height <= 0)
                continue;

            heightImages ??= new Image?[textures.Length];
            heightImages[i] = img;
            if (img.Width > maxW) maxW = img.Width;
            if (img.Height > maxH) maxH = img.Height;
        }

        if (heightImages == null || maxW <= 0 || maxH <= 0)
            return;

        // Cap array layer dimensions to keep VRAM modest while preserving crisp detail
        int targetW = Math.Min(maxW, 256);
        int targetH = Math.Min(maxH, 256);
        arrayTexture.HeightmapArrayTexture = CreateHeightmapTextureArray(heightImages, new Dimension(targetW, targetH), $"[HEIGHTMAP ARRAY] {arrayTexture.Name}", flags);
        int populatedCount = 0;
        for (int i = 0; i < heightImages.Length; i++)
            if (heightImages[i] != null) populatedCount++;
        NLog.LogManager.GetCurrentClassLogger().Debug($"Uploaded parallax heightmap array ({populatedCount}/{heightImages.Length} layers, {targetW}x{targetH}) for {arrayTexture.Name}");
    }

    private unsafe GLLegacyTexture CreateHeightmapTextureArray(Image?[] heightImages, Dimension dim, string name, TextureFlags flags)
    {
        int textureId = GL.GenTexture();
        var heightTex = new GLLegacyTexture(textureId, name, dim, default, ResourceNamespace.Textures, TextureTarget.Texture2DArray, 0, 0, 0)
        {
            Flags = flags,
            IsParentArray = true
        };

        GL.ActiveTexture(BindTextures.HeightmapTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, textureId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, textureId, name);

        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, dim.Width, dim.Height, heightImages.Length, 0,
            PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

        var layerPixels = new uint[dim.Width * dim.Height];
        for (int i = 0; i < heightImages.Length; i++)
        {
            var src = heightImages[i];
            if (src == null)
            {
                Array.Clear(layerPixels); // Alpha = 0 signals "no parallax on this layer"
            }
            else if (src.Width == dim.Width && src.Height == dim.Height)
            {
                var srcPixels = src.m_pixels;
                for (int p = 0; p < layerPixels.Length; p++)
                    layerPixels[p] = (srcPixels[p] & 0x00FFFFFFu) | 0xFF000000u; // Alpha = 255
            }
            else
            {
                var srcPixels = src.m_pixels;
                int sw = src.Width;
                int sh = src.Height;
                for (int y = 0; y < dim.Height; y++)
                {
                    int sy = (int)((long)y * sh / dim.Height);
                    int dstRow = y * dim.Width;
                    int srcRow = sy * sw;
                    for (int x = 0; x < dim.Width; x++)
                    {
                        int sx = (int)((long)x * sw / dim.Width);
                        layerPixels[dstRow + x] = (srcPixels[srcRow + sx] & 0x00FFFFFFu) | 0xFF000000u;
                    }
                }
            }

            fixed (uint* ptr = layerPixels)
            {
                GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, zoffset: i, dim.Width, dim.Height,
                    depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(ptr));
            }
        }

        TextureWrapMode wrapS = (flags & TextureFlags.ClampX) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        TextureWrapMode wrapT = (flags & TextureFlags.ClampY) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)wrapS);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)wrapT);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
        GL.ActiveTexture(BindTextures.BoundTexture);

        return heightTex;
    }

    protected override GLLegacyTexture GenerateTexture(Image image, string name,
        ResourceNamespace resourceNamespace, TextureFlags flags = TextureFlags.Default)
    {
        int textureId = GL.GenTexture();
        GLLegacyTexture texture = new(textureId, name, image.Dimension, image.Offset, image.Namespace, TextureTarget.Texture2D, 
            image.TransparentPixelCount(), image.BlankRowsFromTop, image.BlankRowsFromBottom, hasPartialAlpha: image.HasPartialAlpha())
        {
            LogicalDimension = image.LogicalDimension,
            TextureScale = image.TextureScale
        };
        UploadAndSetParameters(texture, image, name, resourceNamespace, flags);

        return texture;
    }

    protected override GLLegacyTexture[] GenerateTextureArray(GetImageFunc getImage, int imageLength, Dimension dimension, ResourceNamespace resourceNamespace, TextureFlags flags,
        TextureContext textureContext, out GLLegacyTexture arrayTexture)
    {
        var textures = new GLLegacyTexture[imageLength];
        int textureId = GL.GenTexture();
        arrayTexture = new GLLegacyTexture(textureId, $"Texture Array {textureContext} {dimension} Length={imageLength}", dimension, default, resourceNamespace, TextureTarget.Texture2DArray, 0, 0, 0,
            textureContext: textureContext);
        var parentArrayTexture = arrayTexture;
        UploadAndSetParameters3D(arrayTexture, getImage, imageLength, arrayTexture.Name, resourceNamespace, flags, dimension, (imageIndex, image, imageDimension) =>
        {
            var texture = new GLLegacyTexture(textureId, $"Sub Image {imageIndex}", imageDimension, image.Offset, resourceNamespace, TextureTarget.Texture2DArray,
                image.TransparentPixelCount(), image.BlankRowsFromTop, image.BlankRowsFromBottom, ownsTexture: false, hasPartialAlpha: image.HasPartialAlpha())
            {
                ArrayIndex = imageIndex,
                ParentArrayTexture = parentArrayTexture,
                LogicalDimension = image.LogicalDimension,
                TextureScale = image.TextureScale
            };

            textures[imageIndex] = texture;
        });

        arrayTexture.IsParentArray = true;
        return textures;
    }

    /// <summary>
    /// Creates a new font. The caller is responsible for disposing it.
    /// </summary>
    /// <param name="font">The font to make this from.</param>
    /// <param name="name">The name of the font.</param>
    /// <returns>A newly allocated font texture.</returns>
    protected override GLFontTexture<GLLegacyTexture> GenerateFont(Font font, string name)
    {
        GLLegacyTexture texture = GenerateTexture(font.Image, $"[FONT] {name}", ResourceNamespace.Fonts, TextureFlags.ClampX | TextureFlags.ClampY);
        GLFontTexture<GLLegacyTexture> fontTexture = new(texture, font);
        InsertTrackedTexture(TextureTrackerClamp, name, ResourceNamespace.Fonts, texture);
        return fontTexture;
    }

    private void SetTextureParameters(TextureTarget targetType, TextureFlags flags)
    {
        TextureWrapMode textureWrapS = (flags & TextureFlags.ClampX) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        TextureWrapMode textureWrapT = (flags & TextureFlags.ClampY) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        GL.TexParameter(targetType, TextureParameterName.TextureWrapS, (int)textureWrapS);
        GL.TexParameter(targetType, TextureParameterName.TextureWrapT, (int)textureWrapT);

        SetTextureFilter(targetType);
        SetAnisotropicFiltering(targetType);
    }

    public void SetTextureFilter(TextureTarget targetType)
    {
        (var magFilter, var minFilter) = FindFilterValues(Config.Render.Filter.Texture.Value);
        GL.TexParameter(targetType, TextureParameterName.TextureMagFilter, (int)magFilter);
        GL.TexParameter(targetType, TextureParameterName.TextureMinFilter, (int)minFilter);
    }

    private static (TextureMagFilter magFilter, TextureMinFilter minFilter) FindFilterValues(FilterType filterType)
    {
        // Filtering must be nearest for colormap support
        if (ShaderVars.PaletteColorMode)
            return (TextureMagFilter.Nearest, TextureMinFilter.Nearest);

        return filterType switch
        {
            FilterType.Bilinear => (TextureMagFilter.Linear, TextureMinFilter.Linear),
            FilterType.Trilinear => (TextureMagFilter.Linear, TextureMinFilter.LinearMipmapLinear),
            FilterType.NeareastBilinear => (TextureMagFilter.Nearest, TextureMinFilter.Linear),
            FilterType.NearestTrilinear => (TextureMagFilter.Nearest, TextureMinFilter.LinearMipmapLinear),
            _ => (TextureMagFilter.Nearest, TextureMinFilter.Nearest),
        };
    }

    public void SetAnisotropicFiltering(TextureTarget targetType)
    {
        // Anisotropy must be 1 for colormap support
        if (ShaderVars.PaletteColorMode)
        {
            GL.TexParameter(targetType, (TextureParameterName)All.TextureMaxAnisotropy, 1);
            return;
        }

        if (Config.Render.Anisotropy <= 1)
            return;

        float value = Config.Render.Anisotropy.Value.Clamp(1, (int)GLLimits.MaxAnisotropy);
        GL.TexParameter(targetType, (TextureParameterName)All.TextureMaxAnisotropy, value);
    }

    private void PerformDispose()
    {
        if (m_disposed)
            return;

        Config.Render.Filter.Texture.OnChanged -= HandleFilterChange;
        Config.Render.Anisotropy.OnChanged -= HandleAnisotropyChange;
        NullHeightmapTexture.Dispose();

        m_disposed = true;
    }

    public override void Dispose()
    {
        base.Dispose();
        PerformDispose();
    }
}
