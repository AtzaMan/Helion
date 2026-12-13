using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Fonts.Definition;
using Helion.Resources.Images;
using Helion.Util.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using static Helion.Util.Assertion.Assert;

namespace Helion.Graphics.Fonts;

public static class BitmapFont
{
    private static readonly char[] NumberChars = [' ', '+', '-', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9'];

    /// <summary>
    /// Reads a bitmap font.
    /// </summary>
    /// <param name="definition">The font definition.</param>
    /// <param name="archiveCollection">The source of the images.</param>
    /// <param name="upscalingFactor">Upscaling multiplier for xBRZ filter.  If set to 1, no upscaling will be performed.</param>
    /// <returns>The font, or null if it cannot be made.</returns>
    public static Font? From(FontDefinition definition, ArchiveCollection archiveCollection, int upscalingFactor)
    {
        if (!definition.IsValid())
            return null;

        try
        {
            var charImages = GetCharacterImages(definition, archiveCollection,
                out int maxHeight, out int logicalMaxHeight, out double hiresRatio, out int? numberFixedWidth, out ImageType imageType);

            if (charImages.Empty())
                return null;

            bool isHiRes = hiresRatio > 1.001;
            int effectiveUpscalingFactor = isHiRes ? 1 : upscalingFactor;
            int? effectiveFixedWidth = definition.FixedWidth.HasValue
                ? Math.Max(1, (int)Math.Round(definition.FixedWidth.Value * hiresRatio))
                : null;
            int? effectiveFixedHeight = definition.FixedHeight.HasValue
                ? Math.Max(maxHeight, (int)Math.Round(definition.FixedHeight.Value * hiresRatio))
                : null;

            AddSpaceGlyphIfMissing(charImages, definition, maxHeight, hiresRatio, imageType);

            var (glyphs, image) = CreateGlyphs(definition, charImages, maxHeight, effectiveFixedWidth, effectiveFixedHeight, numberFixedWidth, imageType, effectiveUpscalingFactor, hiresRatio);

            // SmallGrayscaleFont has colors applied and needs to be full color to support different colors.
            // Upscaling a bitmapped font (or loading true-color HIRES PNG glyphs) adds colors that may not fit the palette.
            if (definition.Grayscale || effectiveUpscalingFactor > 1 || isHiRes)
            {
                image.DisableIndexedUpload();
            }

            return new Font(definition.Name, glyphs, image, fixedWidth: effectiveFixedWidth, fixedHeight: effectiveFixedHeight,
                fixedWidthChar: definition.FixedWidthChar, upscalingFactor: effectiveUpscalingFactor, logicalMaxHeight: logicalMaxHeight);
        }
        catch
        {
            return null;
        }
    }

    private static int CalculateMaxHeight(Dictionary<char, Image> charImages)
    {
        return charImages.Values.Select(i => i.Height).Max();
    }

    private static bool NotAllSameImageType(ImageType type, Dictionary<char, Image> charImages)
    {
        return charImages.Values.Any(i => i.ImageType != type);
    }

    private static void AddSpaceGlyphIfMissing(Dictionary<char, Image> charImages, FontDefinition definition,
        int maxHeight, double hiresRatio, ImageType imageType)
    {
        if (charImages.ContainsKey(' '))
            return;

        Precondition(definition.SpaceWidth != null, "Invalid definition detected, has no space image nor spacing attribute");
        int width = Math.Max(1, (int)Math.Round((definition.SpaceWidth ?? 1) * hiresRatio));
        int height = maxHeight;

        charImages[' '] = new Image(width, height, imageType);
    }

    private static Dictionary<char, Image> GetCharacterImages(FontDefinition definition,
        ArchiveCollection archiveCollection, out int maxHeight, out int logicalMaxHeight, out double hiresRatio, out int? numberFixedWidth, out ImageType imageType)
    {
        imageType = ImageType.Argb;
        maxHeight = 0;
        logicalMaxHeight = 0;
        hiresRatio = 1.0;
        numberFixedWidth = null;
        Dictionary<char, Image> charImages = new();

        // TODO: TEMPORARY: The texture manager should do all of this for us later on!
        var imageRetriever = new ArchiveImageRetriever(archiveCollection, false);

        // Unfortunately we need to know the max height, and require all of
        // the images beforehand to make such a calculation.

        foreach ((char c, CharDefinition charDef) in definition.CharDefinitions)
        {
            Image? image = imageRetriever.Get(charDef.ImageName, ResourceNamespace.Graphics);
            if (image != null)
                charImages[c] = image;
        }

        if (charImages.Empty())
            return new Dictionary<char, Image>();

        int rawPixelMaxHeight = CalculateMaxHeight(charImages);
        int rawLogicalMaxHeight = charImages.Values.Select(i => i.LogicalDimension.Height).Max();
        if (rawLogicalMaxHeight > 0 && rawPixelMaxHeight > rawLogicalMaxHeight)
            hiresRatio = (double)rawPixelMaxHeight / rawLogicalMaxHeight;

        logicalMaxHeight = definition.FixedHeight ?? (rawLogicalMaxHeight > 0 ? rawLogicalMaxHeight : rawPixelMaxHeight);
        maxHeight = definition.FixedHeight.HasValue
            ? Math.Max(rawPixelMaxHeight, (int)Math.Round(definition.FixedHeight.Value * hiresRatio))
            : rawPixelMaxHeight;

        imageType = charImages.Values.First().ImageType;
        if (NotAllSameImageType(imageType, charImages))
            throw new Exception("Mixing different image types when making bitmap font");

        if (definition.FixedWidthNumber != null
            && definition.FixedWidth == null
            && charImages.TryGetValue(definition.FixedWidthNumber.Value, out Image? fixedWidthImage)
            && fixedWidthImage != null)
            numberFixedWidth = fixedWidthImage.Width;

        Dictionary<char, Image> processedCharImages = new();
        foreach ((char c, Image charImage) in charImages)
        {
            FontAlignment alignment = definition.CharDefinitions[c].Alignment ?? definition.Alignment;
            processedCharImages[c] = CreateCharImage(charImage, maxHeight, alignment, imageType);
        }

        return processedCharImages;
    }

    private static (Dictionary<char, Glyph>, Image) CreateGlyphs(FontDefinition definition, Dictionary<char, Image> charImages,
        int maxHeight, int? fixedWidth, int? fixedHeight, int? numberFixedWidth, ImageType imageType, int upscalingFactor, double hiresRatio)
    {
        Dictionary<char, Glyph> glyphs = new();
        int atlasOffsetX = 0;
        const int padding = 1;
        int width = 0;
        if (fixedWidth != null)
        {
            // All chars are fixed width
            width = (charImages.Count * fixedWidth.Value) + (padding * charImages.Count * 2);
        }
        else if (numberFixedWidth != null)
        {
            // Chars are variable width except for numbers
            width = charImages.Where(c => !NumberChars.Contains(c.Key)).Select(i => i.Value.Width).Sum();
            width += numberFixedWidth.Value * NumberChars.Length;
            width += padding * charImages.Count * 2;
        }
        else
        {
            // All chars are variable width
            width = charImages.Values.Select(i => i.Width).Sum() + padding * charImages.Count * 2;
        }

        if (fixedHeight != null)
            maxHeight = fixedHeight.Value;

        width = width * upscalingFactor;
        maxHeight = maxHeight * upscalingFactor;

        Dimension atlasDimension = (width, maxHeight);
        Image atlas = new(width, maxHeight, upscalingFactor > 1 ? ImageType.Argb : imageType);

        foreach (var item in charImages)
        {
            var c = item.Key;
            var image = item.Value;

            if (definition.Grayscale)
            {
                image = image.Copy();
                image.ConvertToGrayscale(true);
            }

            var charImage = upscalingFactor != 1
                ? image.GetUpscaled(upscalingFactor)
                : image;
            atlasOffsetX += padding;

            int? numberWidth = numberFixedWidth != null && NumberChars.Contains(c)
                ? numberFixedWidth * upscalingFactor
                : null;

            int charWidth = fixedWidth * upscalingFactor ?? numberWidth ?? charImage.Width;
            if (numberWidth != null)
            {
                // Center-align within a fixed-width cell
                charImage.DrawOnTopOf(atlas, (atlasOffsetX + (charWidth - charImage.Width) / 2, 0));
            }
            else
            {
                charImage.DrawOnTopOf(atlas, (atlasOffsetX, 0));
            }

            var glyphDimension = charImage.Dimension;
            glyphDimension.Width = charWidth;
            var offset = definition.UseOffset
                ? new Vec2I((int)Math.Round(charImage.Offset.X * hiresRatio), -(int)Math.Round(charImage.Offset.Y * hiresRatio))
                : Vec2I.Zero;

            if (fixedWidth != null && charImage.Width < fixedWidth.Value)
                offset.X += fixedWidth.Value - charImage.Width;
            // Offsets need to handled in the renderer as they can be drawn off atlas.
            glyphs[c] = new Glyph(c, (atlasOffsetX, 0), glyphDimension, atlasDimension, offset);
            atlasOffsetX += charWidth + padding;
        }

        return (glyphs, atlas);
    }

    private static Image CreateCharImage(Image image, int maxHeight, FontAlignment alignment, ImageType imageType)
    {
        Precondition(maxHeight >= image.Height, "Miscalculated max height when making font");

        if (image.Height == maxHeight)
            return image;

        int startY = alignment switch
        {
            FontAlignment.Top => 0,
            FontAlignment.Center => (maxHeight / 2) - (image.Height / 2),
            FontAlignment.Bottom => maxHeight - image.Height,
            _ => throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "Unexpected font alignment in glyph creation"),
        };
        Image glyphImage = new(image.Width, maxHeight, imageType, offset: image.Offset);
        image.DrawOnTopOf(glyphImage, (0, startY));

        return glyphImage;
    }
}
