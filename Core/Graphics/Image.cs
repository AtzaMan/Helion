using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics.Palettes;
using Helion.Resources;
using Helion.Util.Assertion;
using Helion.Util.Container;
using Helion.Util.Extensions;
using SixLabors.ImageSharp.PixelFormats;
using System;
using static Helion.Util.Assertion.Assert;

namespace Helion.Graphics;


/// <summary>
/// An image, that can either contain ARGB data or palette indices.
/// </summary>
/// <remarks>
/// The bitmap, if of ImageType Palette, will have only the alpha and red
/// channels set. The alpha channel will be either 255, or 0.
/// </remarks>
public class Image
{
    public const byte AlphaFlag = 254;
    public const ushort TransparentIndex = 0xFF00;
    public static readonly Image NullImage = CreateNullImage();
    public static readonly Image WhiteImage = CreateWhiteImage();
    public static readonly Image TransparentImage = CreateTransparentImage();

    public static Image CreateBlackImage() => new([Color.Black.Uint], (1, 1), ImageType.PaletteWithArgb, (0, 0), ResourceNamespace.Global, indices: [0]);

    public Dimension Dimension;
    public Dimension LogicalDimension;
    public Vec2D TextureScale = Vec2D.One;
    public ImageType ImageType;
    public ImageType UploadType;
    public Vec2I Offset;
    public readonly ResourceNamespace Namespace;
    public uint[] m_pixels; // Stored as argb with a = high byte, b = low byte
    public byte[] m_indices;
    public readonly int UpscaleFactor;
    public bool AlwaysTrueColor;

    public int Width => Dimension.Width;
    public int Height => Dimension.Height;
    public Span<uint> Pixels => m_pixels;
    public Span<byte> Indices => m_indices;

    public int BlankRowsFromBottom;
    public int BlankRowsFromTop;

    private int m_transparentPixelCount = -1;
    private int m_hasPartialAlpha = -1;

    public Image(Dimension dimension, ImageType imageType, Vec2I offset = default, ResourceNamespace ns = ResourceNamespace.Global) :
        this(new uint[dimension.Area], dimension, imageType, offset, ns)
    {
    }

    public Image(int w, int h, ImageType imageType, Vec2I offset = default, ResourceNamespace ns = ResourceNamespace.Global) :
        this((w, h), imageType, offset, ns)
    {
        Precondition(w >= 0, "Tried providing a negative width for an image");
        Precondition(h >= 0, "Tried providing a negative height for an image");
    }

    public Image(uint[] pixels, Dimension dimension, ImageType imageType, Vec2I offset, ResourceNamespace ns, ushort[]? indices = null, int upscaleFactor = 1, bool alwaysTrueColor = false)
    {
        Precondition(pixels.Length >= dimension.Area, "Image size mismatch");

        UpscaleFactor = upscaleFactor;
        AlwaysTrueColor = alwaysTrueColor;
        Dimension = dimension;
        LogicalDimension = dimension;
        ImageType = imageType;
        Offset = offset;
        Namespace = ns;
        m_pixels = pixels;

        if ((ImageType == ImageType.PaletteWithArgb || ImageType == ImageType.Palette) && indices == null)
            m_indices = new byte[m_pixels.Length];

        if (indices != null)
        {
            ImageType = ImageType.PaletteWithArgb;
            m_indices = new byte[indices.Length];
            for (int i = 0; i < m_indices.Length; i++)
                m_indices[i] = (byte)indices[i];
        }

        UploadType = ImageType;
        m_indices ??= [];
    }

    private Image(uint[] pixels, byte[] indices, Dimension dimension, Dimension logicalDimension, ImageType imageType, Vec2I offset, ResourceNamespace ns, ImageType uploadType)
    {
        m_pixels = pixels;
        m_indices = indices;
        Dimension = dimension;
        LogicalDimension = logicalDimension;
        ImageType = imageType;
        Offset = offset;
        Namespace = ns;
        UploadType = uploadType;
    }

    public Image Copy()
    {
        return new Image([.. m_pixels], [.. m_indices], Dimension, LogicalDimension, ImageType, Offset, Namespace, UploadType)
        {
            TextureScale = TextureScale,
            AlwaysTrueColor = AlwaysTrueColor,
            BlankRowsFromBottom = BlankRowsFromBottom,
            BlankRowsFromTop = BlankRowsFromTop
        };
    }

    public Image WithLogicalDimension(Dimension logicalDimension, Vec2I offset)
    {
        Vec2D texScale = (Dimension.Width > 0 && Dimension.Height > 0 && logicalDimension.Width > 0 && logicalDimension.Height > 0)
            ? new Vec2D(logicalDimension.Width / (double)Dimension.Width, logicalDimension.Height / (double)Dimension.Height)
            : TextureScale;
        return new Image(m_pixels, m_indices, Dimension, logicalDimension, ImageType, offset, Namespace, UploadType)
        {
            TextureScale = texScale,
            AlwaysTrueColor = AlwaysTrueColor,
            BlankRowsFromBottom = BlankRowsFromBottom,
            BlankRowsFromTop = BlankRowsFromTop
        };
    }

    public Image Transform(bool flipX, bool flipY, int rotateDegrees)
    {
        int rot = ((rotateDegrees % 360) + 360) % 360;
        if (!flipX && !flipY && rot == 0)
            return this;

        int srcW = Width;
        int srcH = Height;
        int dstW = (rot == 90 || rot == 270) ? srcH : srcW;
        int dstH = (rot == 90 || rot == 270) ? srcW : srcH;
        uint[] dstPixels = new uint[dstW * dstH];
        bool hasIndices = m_indices.Length == m_pixels.Length && m_indices.Length > 0;
        byte[] dstIndices = hasIndices ? new byte[dstW * dstH] : [];

        for (int sy = 0; sy < srcH; sy++)
        {
            int fy = flipY ? (srcH - 1 - sy) : sy;
            for (int sx = 0; sx < srcW; sx++)
            {
                int fx = flipX ? (srcW - 1 - sx) : sx;
                int dx, dy;
                switch (rot)
                {
                    case 90:
                        dx = srcH - 1 - fy;
                        dy = fx;
                        break;
                    case 180:
                        dx = srcW - 1 - fx;
                        dy = srcH - 1 - fy;
                        break;
                    case 270:
                        dx = fy;
                        dy = srcW - 1 - fx;
                        break;
                    default:
                        dx = fx;
                        dy = fy;
                        break;
                }

                int srcIdx = sy * srcW + sx;
                int dstIdx = dy * dstW + dx;
                dstPixels[dstIdx] = m_pixels[srcIdx];
                if (hasIndices)
                    dstIndices[dstIdx] = m_indices[srcIdx];
            }
        }

        return new Image(dstPixels, dstIndices, (dstW, dstH), (dstW, dstH), ImageType, Offset, Namespace, UploadType)
        {
            TextureScale = TextureScale,
            AlwaysTrueColor = AlwaysTrueColor
        };
    }

    public void SetPixels(uint[] pixels, Dimension dimension)
    {
        Precondition(pixels.Length >= dimension.Area, "Image size mismatch");
        Dimension = dimension;
        LogicalDimension = dimension;
        m_pixels = pixels;
        m_transparentPixelCount = -1;
        m_hasPartialAlpha = -1;
    }

    public void DisableIndexedUpload()
    {
        if (UploadType == ImageType.PaletteWithArgb)
        {
            UploadType = ImageType.Argb;
            AlwaysTrueColor = true;
        }
    }

    public void UpdateToPaletteColor(PaletteColorLookup paletteTranslationColorLookup)
    {
        if (ImageType == ImageType.PaletteWithArgb || AlwaysTrueColor)
            return;

        UploadType = ImageType.PaletteWithArgb;
        ImageType = ImageType.PaletteWithArgb;

        if (m_indices.Length != m_pixels.Length)
            m_indices = new byte[m_pixels.Length];

        for (int i = 0; i < m_pixels.Length; i++)
        {
            var pixel = new Color(m_pixels[i]);
            if (pixel.A == 0)
                continue;

            m_indices[i] = paletteTranslationColorLookup.GetIndex(pixel);
        }
    }

    public static Image? FromImageSharp<TPixel>(SixLabors.ImageSharp.Image<TPixel> data, Vec2I imageOffset = default, ResourceNamespace ns = ResourceNamespace.Global,
        Palette? paletteTranslation = null, PaletteColorLookup? paletteTranslationColorLookup = null, byte[]? colorTranslation = null, bool alwaysTrueColor = false)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        var indices = paletteTranslation == null ? null : new ushort[data.Height * data.Width];
        var argbData = new byte[data.Height * data.Width * 4];
        int offset = 0;
        Rgba32 tempPixel = new();
        int index = 0;
        for (int y = 0; y < data.Height; y++)
        {
            Span<TPixel> pixelRow = SixLabors.ImageSharp.Advanced.AdvancedImageExtensions.DangerousGetPixelRowMemory(data, y).Span;
            foreach (ref TPixel pixel in pixelRow)
            {
                pixel.ToRgba32(ref tempPixel);
                if (tempPixel.A != 0)
                {
                    argbData[offset] = tempPixel.A;
                    argbData[offset + 1] = tempPixel.R;
                    argbData[offset + 2] = tempPixel.G;
                    argbData[offset + 3] = tempPixel.B;

                    if (indices != null && paletteTranslation != null && paletteTranslationColorLookup != null && tempPixel.A != 0)
                    {
                        var nearestIndex = paletteTranslationColorLookup.GetIndex(tempPixel.R, tempPixel.G, tempPixel.B);
                        indices[index] = nearestIndex;

                        if (colorTranslation != null)
                        {
                            var color = paletteTranslation.DefaultLayer[colorTranslation[nearestIndex]];
                            argbData[offset + 1] = color.R;
                            argbData[offset + 2] = color.G;
                            argbData[offset + 3] = color.B;
                        }
                    }
                }

                index++;
                offset += 4;
            }
        }

        return FromArgbBytes((data.Width, data.Height), argbData, imageOffset, ns, indices, alwaysTrueColor);
    }

    public static Image? FromArgbBytes(Dimension dimension, byte[] argbData, Vec2I offset = default, ResourceNamespace ns = ResourceNamespace.Global, ushort[]? indices = null, bool alwaysTrueColor = false)
    {
        if (dimension.Area * 4 != argbData.Length)
            return null;

        int numPixels = argbData.Length / 4;
        uint[] pixels = new uint[numPixels];

        int argbByteOffset = 0;
        for (int i = 0; i < numPixels; i++)
        {
            uint a = argbData[argbByteOffset];
            uint r = argbData[argbByteOffset + 1];
            uint g = argbData[argbByteOffset + 2];
            uint b = argbData[argbByteOffset + 3];
            if (a == AlphaFlag)
                a++;
            pixels[i] = (a << 24) | (r << 16) | (g << 8) | b;
            argbByteOffset += 4;
        }

        var imageType = indices == null ? ImageType.Rgba : ImageType.PaletteWithArgb;
        return new(pixels, dimension, imageType, offset, ns, indices, alwaysTrueColor: alwaysTrueColor);
    }

    public const int MaxXbrzSourceDimension = 512;

    public bool CanXbrzUpscale(int upscalingFactor, int maxOutputDimension = 4096)
    {
        if (upscalingFactor < 2 || upscalingFactor > 5)
            return false;
        if (ImageType == ImageType.Palette || UpscaleFactor > 1)
            return false;
        if (Width <= 0 || Height <= 0 || (Width <= 1 && Height <= 1))
            return false;
        if (LogicalDimension != Dimension)
            return false;
        if (Math.Abs(TextureScale.X - 1.0) > 0.01 || Math.Abs(TextureScale.Y - 1.0) > 0.01)
            return false;
        if (Width > MaxXbrzSourceDimension || Height > MaxXbrzSourceDimension)
            return false;
        if ((long)Width * upscalingFactor > maxOutputDimension || (long)Height * upscalingFactor > maxOutputDimension)
            return false;
        return m_pixels.Length >= Width * Height;
    }

    public uint[] CreateXbrzUpscaledPixels(int upscalingFactor, bool seamlessX = false, bool seamlessY = false)
    {
        if (ImageType == ImageType.Palette)
            throw new ArgumentException("Can only upscale ARGB images.");
        if (upscalingFactor < 2 || upscalingFactor > 5)
            throw new ArgumentException("Invalid scale factor", nameof(upscalingFactor));

        int srcW = Width;
        int srcH = Height;
        int pixelCount = srcW * srcH;

        // Track Doom palette fullbright AlphaFlag (254) pixels and neutralize them to 255 before xBRZ so the
        // filter does not treat a 1-unit alpha difference as an edge, then restore fullbright flags accurately
        // and prevent semi-transparent alpha blends from accidentally landing on AlphaFlag (254).
        bool[]? fullBrightMask = null;
        for (int i = 0; i < pixelCount; i++)
        {
            if ((m_pixels[i] >> 24) == AlphaFlag)
            {
                fullBrightMask ??= new bool[pixelCount];
                fullBrightMask[i] = true;
            }
        }

        int padX = seamlessX && srcW >= 2 ? 2 : 0;
        int padY = seamlessY && srcH >= 2 ? 2 : 0;

        uint[] inputPixels;
        int inW = srcW + (padX * 2);
        int inH = srcH + (padY * 2);
        if (padX > 0 || padY > 0 || fullBrightMask != null)
        {
            inputPixels = new uint[inW * inH];
            for (int y = 0; y < inH; y++)
            {
                int sy = padY > 0 ? ((y - padY) % srcH + srcH) % srcH : y;
                int dstRow = y * inW;
                int srcRow = sy * srcW;
                for (int x = 0; x < inW; x++)
                {
                    int sx = padX > 0 ? ((x - padX) % srcW + srcW) % srcW : x;
                    uint p = m_pixels[srcRow + sx];
                    if ((p >> 24) == AlphaFlag)
                        p = (p & 0x00FFFFFFu) | 0xFF000000u;
                    inputPixels[dstRow + x] = p;
                }
            }
        }
        else
        {
            inputPixels = m_pixels;
        }

        int scaledInW = inW * upscalingFactor;
        int scaledInH = inH * upscalingFactor;
        uint[] scaledBuffer = new uint[scaledInW * scaledInH];

        XbrzArgbScaler.Scale(upscalingFactor, inputPixels, scaledBuffer, inW, inH);

        int outW = srcW * upscalingFactor;
        int outH = srcH * upscalingFactor;
        uint[] outPixels;
        if (padX > 0 || padY > 0)
        {
            outPixels = new uint[outW * outH];
            int cropX = padX * upscalingFactor;
            int cropY = padY * upscalingFactor;
            for (int y = 0; y < outH; y++)
            {
                Array.Copy(scaledBuffer, (cropY + y) * scaledInW + cropX, outPixels, y * outW, outW);
            }
        }
        else
        {
            outPixels = scaledBuffer;
        }

        // Prevent accidental AlphaFlag (254) on alpha-blended edges, and re-apply fullbright flags on source
        // fullbright pixels so glowing Doom eyes/lights keep their fullbright rendering in True Color mode.
        if (fullBrightMask == null)
        {
            for (int i = 0; i < outPixels.Length; i++)
            {
                if ((outPixels[i] >> 24) == AlphaFlag)
                    outPixels[i] = (outPixels[i] & 0x00FFFFFFu) | 0xFF000000u;
            }
        }
        else
        {
            for (int y = 0; y < outH; y++)
            {
                int srcRow = (y / upscalingFactor) * srcW;
                int dstRow = y * outW;
                for (int x = 0; x < outW; x++)
                {
                    uint p = outPixels[dstRow + x];
                    uint a = p >> 24;
                    if (fullBrightMask[srcRow + (x / upscalingFactor)] && a >= 250)
                        outPixels[dstRow + x] = (p & 0x00FFFFFFu) | ((uint)AlphaFlag << 24);
                    else if (a == AlphaFlag)
                        outPixels[dstRow + x] = (p & 0x00FFFFFFu) | 0xFF000000u;
                }
            }
        }

        return outPixels;
    }

    public Image GetUpscaled(int upscalingFactor)
    {
        uint[] scaledPixels = CreateXbrzUpscaledPixels(upscalingFactor, seamlessX: false, seamlessY: false);
        int scaledWidth = Width * upscalingFactor;
        int scaledHeight = Height * upscalingFactor;

        return new Image(
            scaledPixels,
            new Dimension(scaledWidth, scaledHeight),
            ImageType.Argb,
            this.Offset * upscalingFactor,
            this.Namespace,
            upscaleFactor: upscalingFactor);
    }
    
    public static Image PaletteToArgb(PaletteImage image, Palette palette, bool[] fullBright, bool storeIndices, bool clearBlackPixels, byte[]? colorTranslation = null)
    {
        uint[] pixels = new uint[image.Indices.Length];
        Color[] layer = palette.DefaultLayer;

        for (int i = 0; i < image.Indices.Length; i++)
        {
            uint argb = image.Indices[i];
            if (colorTranslation != null && argb != TransparentIndex && argb < colorTranslation.Length)
                argb = colorTranslation[argb];

            if (argb == 0 && clearBlackPixels)
                argb = TransparentIndex;
            uint pixel = argb == TransparentIndex ? Color.Transparent.Uint : layer[argb].Uint;
            if (argb != TransparentIndex && argb < fullBright.Length && fullBright[argb])
            {
                var color = layer[argb];
                if (color.R != 0 || color.G != 0 || color.B != 0)
                {
                    uint newPixel = (pixel & 0x00FFFFFF) | ((uint)AlphaFlag << 24);
                    pixel = newPixel;
                }
            }
            pixels[i] = pixel;
        }

        return new(pixels, image.Dimension, ImageType.Argb, image.Offset, image.Namespace, storeIndices ? image.Indices : null);
    }

    private static uint BlendPixels(uint back, uint front)
    {
        uint frontA = (front >> 24) & 0xFF;
        if (frontA == 0)
            return back;

        float alpha = frontA / 255.0f;
        uint frontR = (front >> 16) & 0xFF;
        uint frontG = (front >> 8) & 0xFF;
        uint frontB = front & 0xFF;
        uint backA = (back >> 24) & 0xFF;
        uint backR = (back >> 16) & 0xFF;
        uint backG = (back >> 8) & 0xFF;
        uint backB = back & 0xFF;

        float oneMinusAlpha = 1.0f - alpha;
        float newA = (alpha * frontA) + (oneMinusAlpha * backA);
        float newR = (alpha * frontR) + (oneMinusAlpha * backR);
        float newG = (alpha * frontG) + (oneMinusAlpha * backG);
        float newB = (alpha * frontB) + (oneMinusAlpha * backB);

        uint a = (uint)newA;
        uint r = (uint)newR;
        uint g = (uint)newG;
        uint b = (uint)newB;

        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    public void DrawOnTopOf(Image image, Vec2I offset)
    {
        var height = Height;
        var width = Width;

        var imageHeight = image.Height;
        var imageWidth = image.Width;

        for (int thisY = 0; thisY < height; thisY++)
        {
            int targetY = thisY + offset.Y;

            if (targetY < 0)
                continue;
            if (targetY >= imageHeight)
                break;

            for (int thisX = 0; thisX < Width; thisX++)
            {
                int targetX = thisX + offset.X;
                if (targetX < 0)
                    continue;
                if (targetX >= imageWidth)
                    break;

                int thisOffset = (thisY * width) + thisX;
                int targetOffset = (targetY * imageWidth) + targetX;

                uint pixel = m_pixels[thisOffset];
                uint alpha = (pixel >> 24) & 0xFF;

                if (alpha == 0)
                    continue;

                if (ImageType == ImageType.PaletteWithArgb && image.ImageType == ImageType.PaletteWithArgb && image.m_indices.Length > targetOffset)
                    image.m_indices[targetOffset] = m_indices[thisOffset];

                if (alpha == 255 || alpha == AlphaFlag)
                    image.m_pixels[targetOffset] = pixel;
                else
                    image.m_pixels[targetOffset] = BlendPixels(image.m_pixels[targetOffset], pixel);
            }
        }
        image.m_transparentPixelCount = -1;
        image.m_hasPartialAlpha = -1;
    }

    public void Fill(Color color)
    {
        m_pixels.Fill(color.Uint);
        m_transparentPixelCount = -1;
        m_hasPartialAlpha = -1;
    }

    public void FillIndices(byte index)
    {
        for (int i = 0; i < m_indices.Length; i++)
            m_indices[i] = index;
    }

    public void FillRows(Color color, int startY, int endY)
    {
        int offsetStart = startY * Width;
        int offsetEnd = endY * Width;
        uint argb = color.Uint;
        for (int i = offsetStart; i < offsetEnd; i++)
            m_pixels[i] = argb;
        m_transparentPixelCount = -1;
        m_hasPartialAlpha = -1;
    }

    public void FillRows(byte index, int startY, int endY)
    {
        if (ImageType != ImageType.PaletteWithArgb)
            return;
        int offsetStart = startY * Width;
        int offsetEnd = endY * Width;
        for (int i = offsetStart; i < offsetEnd; i++)
            m_indices[i] = index;
    }

    public int TransparentPixelCount()
    {
        if (m_transparentPixelCount != -1)
            return m_transparentPixelCount;

        m_transparentPixelCount = 0;
        for (int i = 0; i < m_pixels.Length; i++)
            m_transparentPixelCount += (int)(((m_pixels[i] >> 24) - 1u) >> 31);
        return m_transparentPixelCount;
    }

    public bool HasPartialAlpha()
    {
        if (m_hasPartialAlpha != -1)
            return m_hasPartialAlpha != 0;

        for (int i = 0; i < m_pixels.Length; i++)
        {
            uint alpha = m_pixels[i] >> 24;
            if (alpha > 0 && alpha < 255 && alpha != AlphaFlag)
            {
                m_hasPartialAlpha = 1;
                return true;
            }
        }

        m_hasPartialAlpha = 0;
        return false;
    }

    public Color GetPixel(int x, int y)
    {
        int offset = (y * Dimension.Width) + x;
        uint argb = m_pixels[offset];
        return new(argb);
    }

    public uint GetPixelUint(int x, int y)
    {
        return m_pixels[(y * Dimension.Width) + x];
    }

    public byte GetIndex(int x, int y)
    {
        int offset = (y * Dimension.Width) + x;
        return m_indices[offset];
    }

    public void SetPixel(int x, int y, Color color)
    {
        int offset = (y * Dimension.Width) + x;
        if (offset >= 0 && offset < m_pixels.Length)
        {
            m_pixels[offset] = color.Uint;
            m_transparentPixelCount = -1;
            m_hasPartialAlpha = -1;
        }
    }

    public void SetPixelUint(int x, int y, uint pixel)
    {
        int offset = (y * Dimension.Width) + x;
        if (offset >= 0 && offset < m_pixels.Length)
        {
            m_pixels[offset] = pixel;
            m_transparentPixelCount = -1;
            m_hasPartialAlpha = -1;
        }
    }

    public void SetIndex(int x, int y, byte index)
    {
        int offset = (y * Dimension.Width) + x;
        if (offset >= 0 && offset < m_indices.Length)
            m_indices[offset] = index;
    }

    public void SetPixel(int x, int y, Color color, Palette palette)
    {
        byte index = 0;
        if (ImageType == ImageType.PaletteWithArgb)
            index = palette.GetNearestColorIndex(color);

        int offset = (y * Width) + x;
        if (offset >= 0 && offset < m_pixels.Length)
        {
            if (ImageType == ImageType.PaletteWithArgb)
                m_indices[offset] = index;
            m_pixels[offset] = color.Uint;
            m_transparentPixelCount = -1;
            m_hasPartialAlpha = -1;
        }
    }

    public void CopyPixelsFrom(Image image)
    {
        Precondition(!(image.Indices.Length > 0 && Indices.Length == 0), "Image type mismatch");

        var palette = image.ImageType == ImageType.PaletteWithArgb;
        var width = Math.Min(image.Dimension.Width, Dimension.Width);
        var height = Math.Min(image.Dimension.Height, Dimension.Height);
        int srcIndex;
        int dstIndex;
        m_transparentPixelCount = 0;
        m_hasPartialAlpha = 0;
        for (int y = 0; y < height; y++)
        {
            srcIndex = y * image.Dimension.Width;
            dstIndex = y * Dimension.Width;
            for (int x = 0; x < width; x++)
            {
                var pixel = image.m_pixels[srcIndex];
                m_pixels[dstIndex] = pixel;
                m_transparentPixelCount += (int)(((pixel >> 24) - 1u) >> 31);
                uint alpha = pixel >> 24;
                if (alpha > 0 && alpha < 255 && alpha != AlphaFlag)
                    m_hasPartialAlpha = 1;

                if (palette)
                    m_indices[dstIndex] = image.m_indices[srcIndex];

                srcIndex++;
                dstIndex++;
            }
        }
    }

    public void ClearPixels()
    {
        m_pixels.ZeroArray();
        if (ImageType == ImageType.PaletteWithArgb)
            m_indices.ZeroArray();
        m_transparentPixelCount = -1;
        m_hasPartialAlpha = -1;
    }

    public void ConvertToGrayscale(bool normalize)
    {
        if (ImageType == ImageType.Palette)
            throw new("Cannot convert palette image to grayscale, only ARGB");

        uint minGrayscale = 255;
        uint maxGrayscale = 0;

        for (int i = 0; i < m_pixels.Length; i++)
        {
            uint argb = m_pixels[i];
            uint a = (argb & 0xFF000000) >> 24;
            uint r = (argb & 0x00FF0000) >> 16;
            uint g = (argb & 0x0000FF00) >> 8;
            uint b = argb & 0x000000FF;

            uint grayscale = (uint)((0.299 * r) + (0.587 * g) + (0.114 * b));
            uint grayscaleArgb = (a << 24) | (grayscale << 16) | (grayscale << 8) | grayscale;
            m_pixels[i] = grayscaleArgb;

            if (a > 0)
            {
                minGrayscale = Math.Min(minGrayscale, grayscale);
                maxGrayscale = Math.Max(maxGrayscale, grayscale);
            }
        }

        if (normalize && minGrayscale < maxGrayscale)
        {
            // The intention here is to find out how far along the way the color
            // is from Min -> Max, and then scale that up so Min stays at Min,
            // but Max ends up at 255. This is effectively stretching anything
            // from [Min, Max] to [Min, 255]. For most fonts, this preserves the
            // darker edges which plays nicely with RGBA color adjustments.
            double deltaInverse = 1.0 / (maxGrayscale - minGrayscale);
            double minToByteMax = 255 - minGrayscale;

            for (int i = 0; i < m_pixels.Length; i++)
            {
                uint argb = m_pixels[i];
                uint alphaComponent = argb & 0xFF000000;
                if (alphaComponent == 0)
                    continue;

                uint currentGrayscale = argb & 0x000000FF;
                double factor = (currentGrayscale - minGrayscale) * deltaInverse;
                uint adjustedGrayscale = minGrayscale + (uint)(minToByteMax * factor);
                uint grayscaleArgb = alphaComponent | (adjustedGrayscale << 16) | (adjustedGrayscale << 8) | adjustedGrayscale;
                m_pixels[i] = grayscaleArgb;
            }
        }
    }

    public uint[] GetGlTexturePixels(bool indexedSupported)
    {
        if (m_indices.Length == 0 || !indexedSupported || UploadType != ImageType.PaletteWithArgb)
            return m_pixels;

        if (HasPartialAlpha() && Namespace is ResourceNamespace.Graphics or ResourceNamespace.Global or ResourceNamespace.Undefined or ResourceNamespace.Fonts)
            return m_pixels;

        uint[] pixels = new uint[m_indices.Length];
        for (int i = 0; i < m_indices.Length; i++)
        {
            uint pixel = m_pixels[i];
            byte origAlpha = (byte)(pixel >> 24);
            if (origAlpha == 0)
                pixels[i] = 0;
            else if (origAlpha == 255 || origAlpha == AlphaFlag)
                pixels[i] = (uint)(AlphaFlag << 24 | (byte)m_indices[i] << 16);
            else
                pixels[i] = pixel;
        }

        return pixels;
    }

    private static Image CreateNullImage()
    {
        const int Dimension = 8;
        const int HalfDimension = Dimension / 2;

        Image image = new((Dimension, Dimension), ImageType.Argb);

        image.Fill(Color.Black);

        for (int y = 0; y < HalfDimension; y++)
            for (int x = 0; x < HalfDimension; x++)
                image.SetPixel(x, y, Color.Red, Palette.GetDefaultPalette());

        for (int y = HalfDimension; y < Dimension; y++)
            for (int x = HalfDimension; x < Dimension; x++)
                image.SetPixel(x, y, Color.Red, Palette.GetDefaultPalette());

        return image;
    }

    private static Image CreateWhiteImage()
    {
        return new(new[] { Color.White.Uint }, (1, 1), ImageType.Argb, (0, 0), ResourceNamespace.Global);
    }

    private static Image CreateTransparentImage()
    {
        return new(new[] { Color.Transparent.Uint }, (1, 1), ImageType.Argb, (0, 0), ResourceNamespace.Global);
    }
}
