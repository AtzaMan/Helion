using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Resources;
using Helion.Resources.Definitions.Fonts.Definition;

namespace Helion.Graphics.Fonts;

/// <summary>
/// Loads ZDoom binary FON2 / FON1 bitmap fonts and parses ZDoom FONTDEFS text definitions.
/// </summary>
public static class ZDoomFontLoader
{
    public static Font? TryLoadBinaryFont(string name, byte[] data)
    {
        if (data == null || data.Length < 12)
            return null;

        if (data[0] == (byte)'F' && data[1] == (byte)'O' && data[2] == (byte)'N' && data[3] == (byte)'2')
            return TryLoadFon2(name, data);

        if (data[0] == (byte)'F' && data[1] == (byte)'O' && data[2] == (byte)'N' && data[3] == (byte)'1')
            return TryLoadFon1(name, data);

        return null;
    }

    private static Font? TryLoadFon2(string name, byte[] data)
    {
        try
        {
            int pos = 4;
            int charHeight = data[pos] | (data[pos + 1] << 8); pos += 2;
            int firstChar = data[pos++];
            int lastChar = data[pos++];
            bool constantWidth = data[pos++] != 0;
            byte shadingType = data[pos++];
            int activeColors = data[pos++] + 1;
            byte flags = data[pos++];

            if (charHeight <= 0 || charHeight > 256 || lastChar < firstChar)
                return null;

            if ((flags & 1) != 0) // has kerning
            {
                if (pos + 2 > data.Length) return null;
                pos += 2; // short kerning
            }

            int numChars = lastChar - firstChar + 1;
            int[] widths = new int[numChars];
            if (constantWidth)
            {
                if (pos + 2 > data.Length) return null;
                int w = data[pos] | (data[pos + 1] << 8); pos += 2;
                Array.Fill(widths, w);
            }
            else
            {
                if (pos + numChars * 2 > data.Length) return null;
                for (int i = 0; i < numChars; i++)
                {
                    widths[i] = data[pos] | (data[pos + 1] << 8);
                    pos += 2;
                }
            }

            // Palette: activeColors RGB triplets
            if (pos + activeColors * 3 > data.Length)
                return null;
            var rawR = new byte[256];
            var rawG = new byte[256];
            var rawB = new byte[256];
            double maxLum = 0.0;
            for (int i = 0; i < activeColors && i < 256; i++)
            {
                rawR[i] = data[pos++];
                rawG[i] = data[pos++];
                rawB[i] = data[pos++];
                if (i > 0)
                {
                    double lum = 0.299 * rawR[i] + 0.587 * rawG[i] + 0.114 * rawB[i];
                    if (lum > maxLum)
                        maxLum = lum;
                }
            }

            // In ZDoom FON2, shadingType == 0 marks a translatable font whose colors are luminance-remapped
            // so multiplicative tinting (White, Gold, Green, Red, etc.) produces true colors while keeping black outlines.
            bool normalizeGrayscale = shadingType == 0 && maxLum > 1.0;
            var palette = new uint[256];
            for (int i = 0; i < activeColors && i < 256; i++)
            {
                if (i == 0)
                {
                    palette[i] = 0u; // Index 0 is always transparent in FON2
                    continue;
                }

                if (normalizeGrayscale)
                {
                    double lum = 0.299 * rawR[i] + 0.587 * rawG[i] + 0.114 * rawB[i];
                    byte v = (byte)Math.Clamp((int)Math.Round(lum / maxLum * 255.0), 0, 255);
                    palette[i] = 0xFF000000u | ((uint)v << 16) | ((uint)v << 8) | v;
                }
                else
                {
                    palette[i] = 0xFF000000u | ((uint)rawR[i] << 16) | ((uint)rawG[i] << 8) | rawB[i];
                }
            }

            // Decode RLE pixel arrays for each glyph
            var decodedGlyphs = new List<(char Ch, int Width, uint[] Pixels)>(numChars);
            int totalAtlasWidth = 0;
            for (int i = 0; i < numChars; i++)
            {
                int w = widths[i];
                if (w <= 0 || w > 256)
                    continue;

                int pixelCount = w * charHeight;
                var pixels = new uint[pixelCount];
                int outIdx = 0;
                while (outIdx < pixelCount && pos < data.Length)
                {
                    sbyte code = unchecked((sbyte)data[pos++]);
                    if (code >= 0)
                    {
                        int count = code + 1;
                        for (int k = 0; k < count && outIdx < pixelCount && pos < data.Length; k++)
                            pixels[outIdx++] = palette[data[pos++]];
                    }
                    else if (code != -128)
                    {
                        int count = -code + 1;
                        if (pos >= data.Length) break;
                        uint col = palette[data[pos++]];
                        for (int k = 0; k < count && outIdx < pixelCount; k++)
                            pixels[outIdx++] = col;
                    }
                }

                char ch = (char)(firstChar + i);
                decodedGlyphs.Add((ch, w, pixels));
                totalAtlasWidth += w + 1;
            }

            if (decodedGlyphs.Count == 0 || totalAtlasWidth <= 0)
                return null;

            int? fixedW = constantWidth && widths.Length > 0 && widths[0] > 0 ? widths[0] : null;
            return BuildFontFromAtlas(name, charHeight, decodedGlyphs, fixedW);
        }
        catch
        {
            return null;
        }
    }

    private static Font? TryLoadFon1(string name, byte[] data)
    {
        try
        {
            if (data.Length < 8)
                return null;
            int charWidth = data[4] | (data[5] << 8);
            int charHeight = data[6] | (data[7] << 8);
            if (charWidth <= 0 || charWidth > 128 || charHeight <= 0 || charHeight > 128)
                return null;

            int pos = 8;
            var decodedGlyphs = new List<(char Ch, int Width, uint[] Pixels)>(256);
            int pixelCount = charWidth * charHeight;
            for (int i = 0; i < 256 && pos < data.Length; i++)
            {
                var pixels = new uint[pixelCount];
                int outIdx = 0;
                while (outIdx < pixelCount && pos < data.Length)
                {
                    sbyte code = unchecked((sbyte)data[pos++]);
                    if (code >= 0)
                    {
                        int count = code + 1;
                        for (int k = 0; k < count && outIdx < pixelCount && pos < data.Length; k++)
                        {
                            byte v = data[pos++];
                            pixels[outIdx++] = v == 0 ? 0u : (0xFF000000u | ((uint)v << 16) | ((uint)v << 8) | v);
                        }
                    }
                    else if (code != -128)
                    {
                        int count = -code + 1;
                        if (pos >= data.Length) break;
                        byte v = data[pos++];
                        uint col = v == 0 ? 0u : (0xFF000000u | ((uint)v << 16) | ((uint)v << 8) | v);
                        for (int k = 0; k < count && outIdx < pixelCount; k++)
                            pixels[outIdx++] = col;
                    }
                }
                if (i >= 32 && i < 127)
                    decodedGlyphs.Add(((char)i, charWidth, pixels));
            }

            if (decodedGlyphs.Count == 0)
                return null;
            return BuildFontFromAtlas(name, charHeight, decodedGlyphs, fixedWidth: charWidth);
        }
        catch
        {
            return null;
        }
    }

    private static Font BuildFontFromAtlas(string name, int charHeight, List<(char Ch, int Width, uint[] Pixels)> decodedGlyphs, int? fixedWidth)
    {
        // Pack glyphs onto rows up to 1024px wide so OpenGL texture limits are never exceeded
        const int MaxRowWidth = 1024;
        int curX = 0, curY = 0, atlasW = 1, atlasH = charHeight;
        var positions = new Vec2I[decodedGlyphs.Count];
        for (int i = 0; i < decodedGlyphs.Count; i++)
        {
            int w = decodedGlyphs[i].Width;
            if (curX > 0 && curX + w + 1 > MaxRowWidth)
            {
                curX = 0;
                curY += charHeight + 1;
            }
            positions[i] = new Vec2I(curX, curY);
            curX += w + 1;
            if (curX > atlasW) atlasW = curX;
            if (curY + charHeight > atlasH) atlasH = curY + charHeight;
        }

        uint[] atlasPixels = new uint[atlasW * atlasH];
        var glyphs = new Dictionary<char, Glyph>(decodedGlyphs.Count + 32);
        float invW = 1f / atlasW;
        float invH = 1f / atlasH;

        for (int i = 0; i < decodedGlyphs.Count; i++)
        {
            var (ch, w, px) = decodedGlyphs[i];
            int gx = positions[i].X;
            int gy = positions[i].Y;
            for (int y = 0; y < charHeight; y++)
            {
                int srcRow = y * w;
                int dstRow = (gy + y) * atlasW + gx;
                for (int x = 0; x < w; x++)
                    atlasPixels[dstRow + x] = px[srcRow + x];
            }

            var area = new Box2I((gx, gy), (gx + w, gy + charHeight));
            var uv = new Box2F((gx * invW, gy * invH), ((gx + w) * invW, (gy + charHeight) * invH));
            glyphs[ch] = new Glyph(ch, uv, area, default);
        }

        // Mirror uppercase/lowercase glyphs when a ZDoom bitmap font only defines one case (e.g., ASCII 32..96)
        for (char upper = 'A'; upper <= 'Z'; upper++)
        {
            char lower = (char)(upper + 32);
            if (glyphs.TryGetValue(upper, out var upperGlyph) && !glyphs.ContainsKey(lower))
                glyphs[lower] = new Glyph(lower, upperGlyph.UV, upperGlyph.Area, upperGlyph.Offset);
            else if (glyphs.TryGetValue(lower, out var lowerGlyph) && !glyphs.ContainsKey(upper))
                glyphs[upper] = new Glyph(upper, lowerGlyph.UV, lowerGlyph.Area, lowerGlyph.Offset);
        }

        if (!glyphs.ContainsKey(' '))
        {
            int spaceW = fixedWidth ?? Math.Max(3, charHeight / 2);
            glyphs[' '] = new Glyph(' ', new Box2F((0, 0), (0, 0)), new Box2I((0, 0), (spaceW, charHeight)), (0, 0));
        }

        var image = new Image(atlasPixels, (atlasW, atlasH), ImageType.Argb, (0, 0), ResourceNamespace.Global);
        image.DisableIndexedUpload();
        return new Font(name, glyphs, image, fixedWidth: fixedWidth, fixedHeight: charHeight);
    }

    /// <summary>
    /// Loads a ZDoom Unicode directory font (e.g. fonts/&lt;name&gt;/font.inf + 0020.png..007E.png).
    /// Scales glyphs into a compact crisp atlas and preserves LogicalMaxHeight according to font.inf Scale.
    /// </summary>
    public static Font? TryLoadDirectoryFont(
        string name,
        string? fontInfText,
        IEnumerable<(char Ch, Image Img)> glyphImages)
    {
        double fontScale = 1.0;
        int spaceWidth = 0;
        if (!string.IsNullOrWhiteSpace(fontInfText))
        {
            foreach (string rawLine in fontInfText.Split('\n'))
            {
                string line = rawLine.Trim();
                int cmt = line.IndexOf("//", StringComparison.Ordinal);
                if (cmt >= 0) line = line[..cmt].Trim();
                if (line.Length == 0) continue;
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    if (parts[0].Equals("Scale", StringComparison.OrdinalIgnoreCase) &&
                        double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sc) && sc > 0.05)
                    {
                        fontScale = sc;
                    }
                    else if (parts[0].Equals("SpaceWidth", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sw) && sw > 0)
                    {
                        spaceWidth = sw;
                    }
                }
            }
        }

        var rawList = new List<(char Ch, Image Img)>(96);
        int rawMaxH = 0;
        foreach (var item in glyphImages)
        {
            if (item.Img == null || item.Img.Width <= 0 || item.Img.Height <= 0)
                continue;
            rawList.Add(item);
            if (item.Img.Height > rawMaxH)
                rawMaxH = item.Img.Height;
        }

        if (rawList.Count == 0 || rawMaxH <= 0)
            return null;

        int logicalHeight = Math.Max(6, (int)Math.Round(rawMaxH / fontScale));
        // Keep atlas crisp (~3x logical height, capped at 64px) while keeping memory/pack time tiny
        int targetHeight = Math.Clamp(Math.Min(rawMaxH, logicalHeight * 3), 8, 64);
        double downsample = targetHeight / (double)rawMaxH;

        var decodedGlyphs = new List<(char Ch, int Width, uint[] Pixels)>(rawList.Count);
        foreach (var (ch, img) in rawList)
        {
            int dstW = Math.Max(1, (int)Math.Round(img.Width * downsample));
            int dstH = Math.Max(1, (int)Math.Round(img.Height * downsample));
            var pixels = new uint[dstW * targetHeight];
            int yPad = targetHeight - dstH;

            for (int dy = 0; dy < dstH; dy++)
            {
                int sy0 = Math.Clamp((int)Math.Floor(dy / downsample), 0, img.Height - 1);
                int sy1 = Math.Clamp((int)Math.Ceiling((dy + 1) / downsample), sy0 + 1, img.Height);
                int dstRow = (yPad + dy) * dstW;
                for (int dx = 0; dx < dstW; dx++)
                {
                    int sx0 = Math.Clamp((int)Math.Floor(dx / downsample), 0, img.Width - 1);
                    int sx1 = Math.Clamp((int)Math.Ceiling((dx + 1) / downsample), sx0 + 1, img.Width);
                    long sumA = 0, sumR = 0, sumG = 0, sumB = 0;
                    int count = 0;
                    for (int sy = sy0; sy < sy1; sy++)
                    {
                        for (int sx = sx0; sx < sx1; sx++)
                        {
                            uint p = img.Pixels[sy * img.Width + sx];
                            uint a = (p >> 24) & 0xFF;
                            sumA += a;
                            sumR += ((p >> 16) & 0xFF) * a;
                            sumG += ((p >> 8) & 0xFF) * a;
                            sumB += (p & 0xFF) * a;
                            count++;
                        }
                    }
                    if (count > 0 && sumA > 0)
                    {
                        uint avgA = (uint)Math.Clamp(sumA / count, 0, 255);
                        uint avgR = (uint)Math.Clamp(sumR / sumA, 0, 255);
                        uint avgG = (uint)Math.Clamp(sumG / sumA, 0, 255);
                        uint avgB = (uint)Math.Clamp(sumB / sumA, 0, 255);
                        pixels[dstRow + dx] = (avgA << 24) | (avgR << 16) | (avgG << 8) | avgB;
                    }
                }
            }

            decodedGlyphs.Add((ch, dstW, pixels));
        }

        const int MaxRowWidth = 1024;
        int curX = 0, curY = 0, atlasW = 1, atlasH = targetHeight;
        var positions = new Vec2I[decodedGlyphs.Count];
        for (int i = 0; i < decodedGlyphs.Count; i++)
        {
            int w = decodedGlyphs[i].Width;
            if (curX > 0 && curX + w + 1 > MaxRowWidth)
            {
                curX = 0;
                curY += targetHeight + 1;
            }
            positions[i] = new Vec2I(curX, curY);
            curX += w + 1;
            if (curX > atlasW) atlasW = curX;
            if (curY + targetHeight > atlasH) atlasH = curY + targetHeight;
        }

        uint[] atlasPixels = new uint[atlasW * atlasH];
        var glyphs = new Dictionary<char, Glyph>(decodedGlyphs.Count + 32);
        float invW = 1f / atlasW;
        float invH = 1f / atlasH;
        for (int i = 0; i < decodedGlyphs.Count; i++)
        {
            var (ch, w, px) = decodedGlyphs[i];
            int gx = positions[i].X;
            int gy = positions[i].Y;
            for (int y = 0; y < targetHeight; y++)
            {
                int srcRow = y * w;
                int dstRow = (gy + y) * atlasW + gx;
                for (int x = 0; x < w; x++)
                    atlasPixels[dstRow + x] = px[srcRow + x];
            }
            var area = new Box2I((gx, gy), (gx + w, gy + targetHeight));
            var uv = new Box2F((gx * invW, gy * invH), ((gx + w) * invW, (gy + targetHeight) * invH));
            glyphs[ch] = new Glyph(ch, uv, area, default);
        }

        for (char upper = 'A'; upper <= 'Z'; upper++)
        {
            char lower = (char)(upper + 32);
            if (glyphs.TryGetValue(upper, out var upperGlyph) && !glyphs.ContainsKey(lower))
                glyphs[lower] = new Glyph(lower, upperGlyph.UV, upperGlyph.Area, upperGlyph.Offset);
            else if (glyphs.TryGetValue(lower, out var lowerGlyph) && !glyphs.ContainsKey(upper))
                glyphs[upper] = new Glyph(upper, lowerGlyph.UV, lowerGlyph.Area, lowerGlyph.Offset);
        }

        if (!glyphs.ContainsKey(' '))
        {
            int swPx = spaceWidth > 0
                ? Math.Max(2, (int)Math.Round(spaceWidth * (targetHeight / (double)logicalHeight)))
                : Math.Max(4, targetHeight / 3);
            glyphs[' '] = new Glyph(' ', new Box2F((0, 0), (0, 0)), new Box2I((0, 0), (swPx, targetHeight)), (0, 0));
        }

        var atlasImage = new Image(atlasPixels, (atlasW, atlasH), ImageType.Argb, (0, 0), ResourceNamespace.Global);
        atlasImage.DisableIndexedUpload();
        return new Font(name, glyphs, atlasImage, fixedHeight: targetHeight, logicalMaxHeight: logicalHeight);
    }

    /// <summary>
    /// Parses a ZDoom FONTDEFS lump into Helion FontDefinition entries.
    /// </summary>
    public static List<FontDefinition> ParseZDoomFontDefs(string text)
    {
        var result = new List<FontDefinition>();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        var tokens = TokenizeFontDefs(text);
        int i = 0;
        while (i < tokens.Count)
        {
            string fontName = tokens[i++];
            if (i >= tokens.Count || tokens[i] != "{")
                continue;
            i++; // consume '{'

            var def = new FontDefinition(fontName) { SpaceWidth = 4 };
            while (i < tokens.Count && tokens[i] != "}")
            {
                string key = tokens[i++];
                if (key.Equals("TEMPLATE", StringComparison.OrdinalIgnoreCase) && i < tokens.Count)
                {
                    string tmpl = tokens[i++];
                    // Populate printable ASCII 33..126 from C-style printf template (e.g., STCFN%.3d)
                    for (int ch = 33; ch <= 126; ch++)
                    {
                        string patch = FormatTemplate(tmpl, ch);
                        def.CharDefinitions[(char)ch] = new CharDefinition((char)ch, patch, false, null);
                    }
                }
                else if (key.Equals("SPACEWIDTH", StringComparison.OrdinalIgnoreCase) && i < tokens.Count)
                {
                    if (int.TryParse(tokens[i++], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sw) && sw > 0)
                        def.SpaceWidth = sw;
                }
                else if (key.Equals("KERNING", StringComparison.OrdinalIgnoreCase) && i < tokens.Count)
                {
                    i++;
                }
                else if (key.Equals("BASE", StringComparison.OrdinalIgnoreCase) && i < tokens.Count)
                {
                    i++;
                }
                else if (key.Equals("NOTRANSLATION", StringComparison.OrdinalIgnoreCase))
                {
                    while (i < tokens.Count && int.TryParse(tokens[i], out _))
                        i++;
                }
                else if (key.Equals("CURSOR", StringComparison.OrdinalIgnoreCase) && i < tokens.Count)
                {
                    i++;
                }
                else if (key.Length == 1 && i < tokens.Count && tokens[i] != "}")
                {
                    char c = key[0];
                    string patch = tokens[i++];
                    def.CharDefinitions[c] = new CharDefinition(c, patch, false, null);
                }
                else if (key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(key.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hexCh) &&
                         hexCh >= 32 && hexCh < 127 && i < tokens.Count && tokens[i] != "}")
                {
                    string patch = tokens[i++];
                    def.CharDefinitions[(char)hexCh] = new CharDefinition((char)hexCh, patch, false, null);
                }
            }
            if (i < tokens.Count && tokens[i] == "}")
                i++;

            if (def.CharDefinitions.Count > 0)
            {
                char defaultKey = def.CharDefinitions.ContainsKey('?')
                    ? '?'
                    : (def.CharDefinitions.ContainsKey('A') ? 'A' : System.Linq.Enumerable.First(def.CharDefinitions.Keys));
                var orig = def.CharDefinitions[defaultKey];
                def.CharDefinitions[defaultKey] = new CharDefinition(orig.Character, orig.ImageName, true, orig.Alignment);
            }

            if (def.IsValid())
                result.Add(def);
        }

        return result;
    }

    private static string FormatTemplate(string template, int charCode)
    {
        int pct = template.IndexOf('%');
        if (pct < 0)
            return template;
        int end = pct + 1;
        while (end < template.Length && template[end] is '.' or '0' or '1' or '2' or '3' or '4' or '5' or '6' or '7' or '8' or '9')
            end++;
        if (end >= template.Length)
            return template;
        char spec = template[end];
        string widthStr = template[(pct + 1)..end].TrimStart('.');
        int pad = int.TryParse(widthStr, out int p) ? p : 0;
        string num = (spec == 'x' || spec == 'X')
            ? charCode.ToString(spec == 'X' ? $"X{pad}" : $"x{pad}", CultureInfo.InvariantCulture)
            : charCode.ToString(pad > 0 ? $"D{pad}" : "D", CultureInfo.InvariantCulture);
        return template[..pct] + num + template[(end + 1)..];
    }

    private static List<string> TokenizeFontDefs(string text)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i += 2;
                continue;
            }
            if (c == '{' || c == '}')
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                sb.Clear();
                while (i < text.Length && text[i] != quote)
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                        i++;
                    sb.Append(text[i++]);
                }
                if (i < text.Length) i++;
                tokens.Add(sb.ToString());
                continue;
            }
            sb.Clear();
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}')
                sb.Append(text[i++]);
            tokens.Add(sb.ToString());
        }
        return tokens;
    }
}
