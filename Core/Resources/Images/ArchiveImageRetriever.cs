using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.Texture;
using NLog;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Image = Helion.Graphics.Image;

namespace Helion.Resources.Images;

/// <summary>
/// Performs image retrieval from an archive collection.
/// </summary>
public class ArchiveImageRetriever(ArchiveCollection archiveCollection, bool findNearestPaletteIndex) : IImageRetriever
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly ArchiveCollection m_archiveCollection = archiveCollection;
    private readonly ResourceTracker<Image> m_compiledImages = new();
    private readonly Dictionary<(string Path, ResourceNamespace Namespace), Image> m_fullPathImages = new(FullPathKeyComparer.Instance);
    private bool m_findNearestPaletteIndex = findNearestPaletteIndex;

    private sealed class FullPathKeyComparer : IEqualityComparer<(string Path, ResourceNamespace Namespace)>
    {
        public static readonly FullPathKeyComparer Instance = new();
        public bool Equals((string Path, ResourceNamespace Namespace) x, (string Path, ResourceNamespace Namespace) y) =>
            x.Namespace == y.Namespace && StringComparer.OrdinalIgnoreCase.Equals(x.Path, y.Path);
        public int GetHashCode((string Path, ResourceNamespace Namespace) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path), (int)obj.Namespace);
    }

    public void UpdateToPaletteColor()
    {
        m_findNearestPaletteIndex = true;

        var paletteTranslationColorLookup = m_archiveCollection.PaletteColorLookup;

        // Need to check for images that may have only loaded true-color like PNGs.
        // These need to be converted to their nearest palette index if not set.
        foreach (var image in m_compiledImages.GetValues())
            image.UpdateToPaletteColor(paletteTranslationColorLookup);
        foreach (var image in m_fullPathImages.Values)
            image.UpdateToPaletteColor(paletteTranslationColorLookup);
    }

    public static bool IsPng(byte[] data)
    {
        return data.Length > 8 && data[0] == 137 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G';
    }

    public static bool IsJpg(byte[] data)
    {
        return data.Length > 10 && data[0] == 0xFF && data[1] == 0xD8;
    }

    public static bool IsBmp(byte[] data)
    {
        return data.Length > 14 && data[0] == 'B' && data[1] == 'M';
    }

    public static bool IsTga(Entry entry) =>
        entry.Path.Extension.Equals("tga", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decodes a standalone true-color PNG/JPG/BMP image directly from raw bytes (used for early GAMEINFO
    /// startup screens such as STARTUP.png and NOTCH.png before full archive indexing completes).
    /// </summary>
    public static Image? TryDecodeStandaloneImage(byte[] data, ResourceNamespace ns = ResourceNamespace.Graphics)
    {
        if (data == null || data.Length == 0)
            return null;
        bool isPng = IsPng(data);
        if (!isPng && !IsJpg(data) && !IsBmp(data))
            return null;

        try
        {
            using var inputStream = new MemoryStream(data);
            using var img = SixLabors.ImageSharp.Image.Load<Rgba32>(inputStream);
            Vec2I offset = isPng ? PngChunk.GetPngOffset(new BinaryReader(inputStream)) : default;
            var decoded = Image.FromImageSharp(img, offset, ns, null, null, null, alwaysTrueColor: true);
            decoded.DisableIndexedUpload();
            return decoded;
        }
        catch
        {
            return null;
        }
    }

    public Image? Get(ReadOnlySpan<char> name, ResourceNamespace priorityNamespace, GetImageOptions options = GetImageOptions.Default)
    {
        if (m_archiveCollection.Definitions.TexturesDef.Remaps.Count > 0)
        {
            string origName = name.ToString();
            string lookupName = origName;
            int depth = 0;
            while (depth++ < 4 && m_archiveCollection.Definitions.TexturesDef.Remaps.TryGetValue(lookupName, out string? remapped))
                lookupName = remapped;

            if (depth > 1)
            {
                Image? cachedRemap = m_compiledImages.Get(origName, priorityNamespace);
                if (cachedRemap != null)
                    return cachedRemap;

                Image? replacement = GetUnremapped(lookupName, priorityNamespace, options, cacheEntry: true);
                if (replacement != null)
                {
                    Image? original = GetUnremapped(origName, priorityNamespace, options, cacheEntry: false);
                    if (original != null &&
                        original.LogicalDimension.Width > 0 && original.LogicalDimension.Height > 0 &&
                        (replacement.Width != original.LogicalDimension.Width || replacement.Height != original.LogicalDimension.Height))
                    {
                        Vec2I offset = replacement.Offset == Vec2I.Zero ? original.Offset : replacement.Offset;
                        replacement = replacement.WithLogicalDimension(original.LogicalDimension, offset);
                    }

                    m_compiledImages.Insert(origName, priorityNamespace, replacement);
                    return replacement;
                }
            }
        }

        return GetUnremapped(name, priorityNamespace, options, cacheEntry: true);
    }

    private Image? GetUnremapped(ReadOnlySpan<char> name, ResourceNamespace priorityNamespace, GetImageOptions options, bool cacheEntry)
    {
        if (cacheEntry)
        {
            Image? compiledImage = m_compiledImages.Get(name, priorityNamespace);
            if (compiledImage != null)
                return compiledImage;
        }

        TextureDefinition? explicitDef = m_archiveCollection.Definitions.Textures.GetOnly(name, priorityNamespace);
        if (explicitDef != null && !explicitDef.IsAutoImageTexture)
            return ImageFromDefinition(explicitDef, options, cacheEntry: cacheEntry);

        Entry? entry = m_archiveCollection.Entries.FindByNamespace(name, priorityNamespace);
        if (entry != null)
            return ImageFromEntry(entry, cacheEntry: cacheEntry, options: options);

        TextureDefinition? definition = explicitDef ?? m_archiveCollection.Definitions.Textures.Get(name, priorityNamespace);
        if (definition != null)
            return ImageFromDefinition(definition, options, cacheEntry: cacheEntry);

        return null;
    }

    /// <summary>
    /// Returns a list of all image names.
    /// This creates a new list.
    /// </summary>
    /// <returns>All image names, optionally filtered to a specific namespace</returns>
    public IEnumerable<string> GetNames(ResourceNamespace specificNamespace)
    {
        return m_compiledImages.GetNames(specificNamespace)
            .Concat(m_archiveCollection.Entries.GetNames(specificNamespace))
            .Concat(m_archiveCollection.Definitions.Textures.GetNames(specificNamespace));
    }

    public Image? GetByFullPath(string path, ResourceNamespace targetNamespace)
    {
        var cacheKey = (path, targetNamespace);
        if (m_fullPathImages.TryGetValue(cacheKey, out var cached))
            return cached;

        var entry = m_archiveCollection.FindEntryByPath(path);
        if (entry == null)
            return null;

        Image? image;
        if (targetNamespace == ResourceNamespace.Brightmaps && entry.Namespace != ResourceNamespace.Brightmaps)
        {
            image = ImageFromEntry(entry, cacheEntry: false, forceTrueColor: true, applySpriteOffset: false);
        }
        else if (targetNamespace != ResourceNamespace.Undefined && entry.Namespace != targetNamespace)
        {
            return null;
        }
        else if (entry.Namespace is ResourceNamespace.Materials or ResourceNamespace.Fonts)
        {
            // Material and directory font assets (e.g. fonts/PBFONT/0030.png vs fonts/PBBOLD/0030.png) may share basenames
            // and must stay full-precision true color without colliding in m_compiledImages.
            image = ImageFromEntry(entry, cacheEntry: false, forceTrueColor: true, applySpriteOffset: false);
        }
        else
        {
            image = ImageFromEntry(entry);
        }

        if (image != null)
            m_fullPathImages[cacheKey] = image;
        return image;
    }

    public Image? GetOnly(ReadOnlySpan<char> name, ResourceNamespace targetNamespace, GetImageOptions options = GetImageOptions.Default) =>
        GetOnlyMapped(name, name, targetNamespace, null, options);

    public Image? GetOnlyMapped(ReadOnlySpan<char> mappedName, ReadOnlySpan<char> entryName, ResourceNamespace targetNamespace, byte[]? colorTranslation, GetImageOptions options = GetImageOptions.Default)
    {
        if (colorTranslation == null &&
            m_archiveCollection.Definitions.TexturesDef.Remaps.Count > 0 &&
            mappedName.Equals(entryName, StringComparison.OrdinalIgnoreCase))
        {
            string origName = mappedName.ToString();
            if (m_archiveCollection.Definitions.TexturesDef.Remaps.ContainsKey(origName))
                return Get(mappedName, targetNamespace, options);
        }

        Image? compiledImage = m_compiledImages.GetOnly(mappedName, targetNamespace);
        if (compiledImage != null)
            return compiledImage;

        TextureDefinition? definition = m_archiveCollection.Definitions.Textures.GetOnly(mappedName, targetNamespace)
            ?? m_archiveCollection.Definitions.Textures.GetOnly(entryName, targetNamespace);
        if (definition != null)
        {
            var img = ImageFromDefinition(definition, options, colorTranslation: colorTranslation, cacheEntry: colorTranslation == null);
            if (colorTranslation != null)
                m_compiledImages.Insert(mappedName.ToString(), targetNamespace, img);
            return img;
        }

        Entry? entry = m_archiveCollection.Entries.FindByNamespace(entryName, targetNamespace);
        return entry != null ? ImageFromEntry(entry, colorTranslation: colorTranslation) : null;
    }

    private Image ImageFromDefinition(TextureDefinition definition, GetImageOptions options = default, byte[]? colorTranslation = null, bool cacheEntry = true, int depth = 0)
    {
        var storeIndices = ShouldStoreIndices();
        var imageType = storeIndices ? ImageType.PaletteWithArgb : ImageType.Argb;

        Image image;
        if (definition.IsAutoImageTexture)
        {
            Image? findImage = null;
            if (definition.Components.Count > 0)
            {
                var entry = m_archiveCollection.Entries.FindByNamespace(definition.Components[0].Name, definition.Namespace);
                if (entry != null)
                    findImage = ImageFromEntry(entry, cacheEntry: false, options, colorTranslation: colorTranslation);
            }

            image = findImage ?? new Image(0, 0, imageType, (0, 0), definition.Namespace);
        }
        else
        {
            (int w, int h) = definition.Dimension;
            Vec2I defOffset = new((int)Math.Round(definition.Options.Offset.X), (int)Math.Round(definition.Options.Offset.Y));
            image = new(w, h, imageType, defOffset, definition.Namespace);

            foreach (TextureDefinitionComponent component in definition.Components)
            {
                Image? subImage = ResolveDefinitionComponentImage(component.Name, definition.Namespace, options, colorTranslation, depth);

                if (subImage == null)
                {
                    Log.Warn("Cannot find sub-image {0} when making image {1}, resulting will be corrupt", component.Name, definition.Name);
                    continue;
                }

                Vec2I patchOffset = component.Offset;
                var compOpts = component.Options;
                if ((compOpts.Flags & TextureComponentFlags.UseOffets) != 0)
                    patchOffset -= subImage.Offset;

                bool flipX = (compOpts.Flags & TextureComponentFlags.FlipX) != 0;
                bool flipY = (compOpts.Flags & TextureComponentFlags.FlipY) != 0;
                int rot = (int)Math.Round(compOpts.Rotate);
                if (flipX || flipY || (rot % 360) != 0)
                    subImage = subImage.Transform(flipX, flipY, rot);

                subImage.DrawOnTopOf(image, patchOffset);
            }

            double xScale = definition.Options.Scale.X > 0 ? definition.Options.Scale.X : 1.0;
            double yScale = definition.Options.Scale.Y > 0 ? definition.Options.Scale.Y : 1.0;
            if (Math.Abs(xScale - 1.0) > 1e-6 || Math.Abs(yScale - 1.0) > 1e-6)
            {
                image.TextureScale = new Vec2D(1.0 / xScale, 1.0 / yScale);
                image.LogicalDimension = new Geometry.Dimension(
                    Math.Max(1, (int)Math.Round(w / xScale)),
                    Math.Max(1, (int)Math.Round(h / yScale)));
            }
        }

        if (definition.Namespace == ResourceNamespace.Sprites)
            SetSpriteOffset(image);

        if (cacheEntry)
            m_compiledImages.Insert(definition.Name, definition.Namespace, image);
        return image;
    }

    private Image? ResolveDefinitionComponentImage(string componentName, ResourceNamespace targetNamespace,
        GetImageOptions options, byte[]? colorTranslation, int depth)
    {
        Entry? entry = null;
        if (componentName.Contains('/') || componentName.Contains('\\'))
            entry = m_archiveCollection.FindEntryByPath(componentName);

        entry ??= m_archiveCollection.Entries.FindByNamespace(componentName, ResourceNamespace.Global, noFallback: true)
            ?? m_archiveCollection.Entries.FindByNamespace(componentName, targetNamespace, noFallback: true)
            ?? m_archiveCollection.Entries.FindByNamespace(componentName, ResourceNamespace.Graphics, noFallback: true)
            ?? m_archiveCollection.Entries.FindByNamespace(componentName, ResourceNamespace.Sprites, noFallback: true)
            ?? m_archiveCollection.Entries.FindByNamespace(componentName, targetNamespace);

        if (entry != null)
            return ImageFromEntry(entry, cacheEntry: false, options, colorTranslation: colorTranslation, applySpriteOffset: false);

        if (depth < 4)
        {
            TextureDefinition? nestedDef = m_archiveCollection.Definitions.Textures.Get(componentName, targetNamespace);
            if (nestedDef != null)
                return ImageFromDefinition(nestedDef, options, colorTranslation, cacheEntry: false, depth: depth + 1);
        }

        return null;
    }

    private static void SetSpriteOffset(Image image)
    {
        int blankRowsFromBottom = GetBlankRows(image, fromTop: false);
        if (blankRowsFromBottom <= image.Dimension.Height && blankRowsFromBottom >= 0)
            image.BlankRowsFromBottom = blankRowsFromBottom;

        int blankRowsFromTop = GetBlankRows(image, fromTop: true);
        if (blankRowsFromTop <= image.Dimension.Height && blankRowsFromTop >= 0)
            image.BlankRowsFromTop = blankRowsFromTop;
    }

    private static int GetBlankRows(Image image, bool fromTop)
    {
        if (image.ImageType != ImageType.Argb && image.ImageType != ImageType.PaletteWithArgb)
            return 0;

        int width = image.Width;
        int height = image.Height;

        int y = fromTop ? 0 : height - 1;
        int step = fromTop ? 1 : -1;
        int opaqueThreshold = (int)(width * 0.05f);

        while (y >= 0 && y < height)
        {
            int opaqueCount = 0;
            for (int x = 0; x < width; x++)
            {
                if (image.GetPixel(x, y).A != 0)
                {
                    opaqueCount++;
                    if (opaqueCount >= opaqueThreshold)
                        goto Done;
                }
            }

            y += step;
        }

    Done:
        if (fromTop)
            return Math.Max(0, y);
        else
            return Math.Max(0, height - y - 1);
    }

    // Forces helion graphics like the options background, and brightmaps, to always be true color
    private static bool IsZDoomCrosshairLump(string name) =>
        name.Length > 6 &&
        char.IsAsciiDigit(name[6]) &&
        (name.StartsWith("XHAIRB", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("XHAIRS", StringComparison.OrdinalIgnoreCase));

    private static bool AlwaysTrueColor(Entry entry) =>
        entry.Path.Name.StartsWith("helion", StringComparison.Ordinal) ||
        entry.Namespace == ResourceNamespace.Brightmaps ||
        entry.Namespace == ResourceNamespace.Materials ||
        IsZDoomCrosshairLump(entry.Path.Name);

    private static void NormalizeCrosshairTintMask(Image image)
    {
        var pixels = image.Pixels;
        int maxChannel = 0;
        bool hasTransparency = false;
        for (int i = 0; i < pixels.Length; i++)
        {
            uint argb = pixels[i];
            uint a = argb >> 24;
            if (a < 255)
                hasTransparency = true;
            if (a == 0)
                continue;
            int r = (int)((argb >> 16) & 0xFF);
            int g = (int)((argb >> 8) & 0xFF);
            int b = (int)(argb & 0xFF);
            int peak = Math.Max(r, Math.Max(g, b));
            if (peak > maxChannel)
                maxChannel = peak;
        }

        // ZDoom XHAIRB/XHAIRS graphics are rendered as alpha masks (STYLE_Shaded):
        // when the image has no alpha channel (all pixels A==255, e.g. Brutal Doom's RGB PNG
        // crosshairs including blank "Nothing" XHAIRB41 / XHAIRB05), luminance IS the alpha mask
        // and black (0,0,0) becomes completely transparent.
        if (!hasTransparency)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                uint argb = pixels[i];
                int r = (int)((argb >> 16) & 0xFF);
                int g = (int)((argb >> 8) & 0xFF);
                int b = (int)(argb & 0xFF);
                uint alpha = (uint)Math.Max(r, Math.Max(g, b));
                pixels[i] = alpha == 0 ? 0u : (alpha << 24) | 0x00FFFFFFu;
            }
            return;
        }

        if (maxChannel <= 0)
            return;

        double invMax = 255.0 / maxChannel;
        for (int i = 0; i < pixels.Length; i++)
        {
            uint argb = pixels[i];
            uint a = argb & 0xFF000000u;
            if (a == 0)
                continue;
            int r = (int)((argb >> 16) & 0xFF);
            int g = (int)((argb >> 8) & 0xFF);
            int b = (int)(argb & 0xFF);
            int peak = Math.Max(r, Math.Max(g, b));
            uint v = (uint)Math.Clamp((int)Math.Round(peak * invMax), 0, 255);
            pixels[i] = a | (v << 16) | (v << 8) | v;
        }
    }

    private Image? ImageFromEntry(Entry entry, bool cacheEntry = true, GetImageOptions options = GetImageOptions.Default, byte[]? colorTranslation = null, bool forceTrueColor = false, bool applySpriteOffset = true)
    {
        Image? image = null;
        byte[] data = entry.ReadData();
        bool isPng = IsPng(data);
        if (isPng || IsBmp(data) || IsJpg(data) || IsTga(entry))
        {
            try
            {
                using var inputStream = new MemoryStream(data);
                using var img = SixLabors.ImageSharp.Image.Load<Rgba32>(inputStream);
                Vec2I offset = default;
                if (isPng)
                    offset = PngChunk.GetPngOffset(new BinaryReader(inputStream));

                Palette? paletteTransltion = null;
                PaletteColorLookup? paletteTranslationColorLookup = null;
                var alwaysTrueColor = forceTrueColor || AlwaysTrueColor(entry);
                if (m_findNearestPaletteIndex && !alwaysTrueColor)
                {
                    paletteTransltion = m_archiveCollection.Palette;
                    paletteTranslationColorLookup = m_archiveCollection.PaletteColorLookup;
                }
                // Only search for nearest palette colors if colorTranslation is set (e.g. for blood colors)
                else if (!m_findNearestPaletteIndex && !alwaysTrueColor && colorTranslation != null)
                {
                    paletteTransltion = m_archiveCollection.Palette;
                    paletteTranslationColorLookup = m_archiveCollection.PaletteColorLookup;
                }

                image = Image.FromImageSharp(img, offset, entry.Namespace, paletteTransltion, paletteTranslationColorLookup, colorTranslation, alwaysTrueColor);
            }
            catch
            {
                return null;
            }
        }
        else
        {
            bool clearBlackPixels = (options & GetImageOptions.ClearBlackPixels) != 0;
            var dataEntries = m_archiveCollection.Data;
            var storeIndices = ShouldStoreIndices();
            var palette = entry.Parent.TranslationPalette ?? dataEntries.Palette;
            
            if (colorTranslation == null && palette.Translation != null)
                colorTranslation = palette.Translation;

            if (entry.Namespace == ResourceNamespace.Flats && PaletteReaders.LikelyFlat(data))
            {
                if (PaletteReaders.ReadFlat(data, entry.Namespace, out var paletteImage))
                {
                    if (storeIndices && colorTranslation != null)
                        TranslatePaletteIndices(paletteImage.Indices, colorTranslation);
                    image = Image.PaletteToArgb(paletteImage, palette, dataEntries.Colormap.FullBright, storeIndices, clearBlackPixels, colorTranslation);
                }
            }
            else
            {
                if (PaletteReaders.ReadColumn(data, entry.Namespace, out var paletteImage))
                {
                    if (storeIndices && colorTranslation != null)
                        TranslatePaletteIndices(paletteImage.Indices, colorTranslation);
                    image = Image.PaletteToArgb(paletteImage, palette, dataEntries.Colormap.FullBright, storeIndices, clearBlackPixels, colorTranslation);
                }
                else if (PaletteReaders.LikelyFlat(data) && PaletteReaders.ReadFlat(data, entry.Namespace, out paletteImage))
                {
                    if (storeIndices && colorTranslation != null)
                        TranslatePaletteIndices(paletteImage.Indices, colorTranslation);
                    image = Image.PaletteToArgb(paletteImage, palette, dataEntries.Colormap.FullBright, storeIndices, clearBlackPixels, colorTranslation);
                }
            }
        }

        if (image == null)
            return null;

        if (IsHiResEntry(entry))
            ApplyHiResLogicalDimensions(entry, image, options);

        if (IsZDoomCrosshairLump(entry.Path.Name))
            NormalizeCrosshairTintMask(image);

        if (applySpriteOffset && entry.Namespace == ResourceNamespace.Sprites)
            SetSpriteOffset(image);

        if (cacheEntry)
            m_compiledImages.Insert(entry.Path.Name, entry.Namespace, image);
        return image;
    }

    private static bool IsHiResEntry(Entry entry) =>
        entry.Path.FullPath.StartsWith("hires/", StringComparison.OrdinalIgnoreCase) ||
        entry.Path.FullPath.StartsWith("hires\\", StringComparison.OrdinalIgnoreCase);

    private void ApplyHiResLogicalDimensions(Entry hiresEntry, Image hiresImage, GetImageOptions options)
    {
        string lumpName = hiresEntry.Path.Name;
        if (string.IsNullOrEmpty(lumpName))
            return;

        // Find the most recent non-HIRES graphic/texture/flat/sprite entry with the same lump name
        // (matching ZDoom's HIRES folder behavior where the replacement inherits the target's logical size).
        Entry? baseEntry = null;
        foreach (var archive in m_archiveCollection.AllArchives)
        {
            foreach (var candidate in archive.Entries)
            {
                if (ReferenceEquals(candidate, hiresEntry))
                    continue;
                if (!candidate.Path.Name.Equals(lumpName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IsHiResEntry(candidate))
                    continue;
                if (candidate.Namespace is ResourceNamespace.Brightmaps or ResourceNamespace.Materials or
                    ResourceNamespace.Sounds or ResourceNamespace.Music or ResourceNamespace.ACS or
                    ResourceNamespace.Voxels or ResourceNamespace.Colormaps)
                    continue;

                baseEntry = candidate;
            }
        }

        if (baseEntry != null)
        {
            Image? baseImage = ImageFromEntry(baseEntry, cacheEntry: false, options: options, applySpriteOffset: false);
            if (baseImage != null && baseImage.Width > 0 && baseImage.Height > 0 &&
                (baseImage.Width != hiresImage.Width || baseImage.Height != hiresImage.Height))
            {
                hiresImage.LogicalDimension = baseImage.Dimension;
                hiresImage.TextureScale = new Vec2D(baseImage.Width / (double)hiresImage.Width, baseImage.Height / (double)hiresImage.Height);
                if (hiresImage.Offset == Vec2I.Zero && baseImage.Offset != Vec2I.Zero)
                    hiresImage.Offset = baseImage.Offset;
                return;
            }
        }

        TextureDefinition? texDef = m_archiveCollection.Definitions.Textures.Get(lumpName, ResourceNamespace.Textures);
        if (texDef != null && !texDef.IsAutoImageTexture && texDef.Dimension.Width > 0 && texDef.Dimension.Height > 0)
        {
            double scaleX = texDef.Options.Scale.X > 0 ? texDef.Options.Scale.X : 1.0;
            double scaleY = texDef.Options.Scale.Y > 0 ? texDef.Options.Scale.Y : 1.0;
            int logicalW = Math.Max(1, (int)Math.Round(texDef.Dimension.Width / scaleX));
            int logicalH = Math.Max(1, (int)Math.Round(texDef.Dimension.Height / scaleY));
            if (logicalW != hiresImage.Width || logicalH != hiresImage.Height)
            {
                hiresImage.LogicalDimension = new Geometry.Dimension(logicalW, logicalH);
                hiresImage.TextureScale = new Vec2D(1.0 / scaleX, 1.0 / scaleY);
            }
        }
    }

    private bool ShouldStoreIndices() => ArchiveCollection.StoreImageIndices || m_archiveCollection.Definitions.RetroBrightmapsDefinition != null;

    private static void TranslatePaletteIndices(ushort[] indices, byte[] translation)
    {
        for (int i = 0; i < indices.Length; i++)
        {
            var value = indices[i];
            if (value == Image.TransparentIndex)
                continue;
            indices[i] = translation[value];
        }
    }

    public void Add(string name, ResourceNamespace resourceNamespace, Image image) =>
        m_compiledImages.Insert(name, resourceNamespace, image);
}
