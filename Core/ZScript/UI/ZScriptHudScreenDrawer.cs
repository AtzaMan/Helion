using System;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Geometry;
using Helion.Render.Common;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Resources;
using Helion.Util;
using Helion.ZScript.Bindings;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.UI;

/// <summary>
/// Bridges UZDoom ZScript `Screen.*` and `BaseStatusBar.*` UI drawing calls
/// (DrawText, DrawTexture, DrawShape, Dim, Clear, DrawLine, DrawThickLine, SetClipRect,
/// Font metrics with FON2/FONTDEFS lookup, and DTA_* virtual scaling / alpha / color / flip / clip tags)
/// onto Helion's IHudRenderContext.
/// </summary>
public sealed class ZScriptHudScreenDrawer : IZScriptScreenDrawer
{
    private IHudRenderContext m_hud;
    private int m_statusBarTop;
    private ZScriptWorldRuntime? m_runtime;
    private bool m_hasClipRect;
    private int m_clipLeft;
    private int m_clipTop;
    private int m_clipRight;
    private int m_clipBottom;

    public ZScriptHudScreenDrawer(IHudRenderContext hud, int statusBarTop = -1, ZScriptWorldRuntime? runtime = null)
    {
        m_hud = hud;
        m_statusBarTop = statusBarTop;
        m_runtime = runtime;
    }

    public void Reset(IHudRenderContext hud, int statusBarTop, ZScriptWorldRuntime? runtime)
    {
        m_hud = hud;
        m_statusBarTop = statusBarTop;
        m_runtime = runtime;
        m_hasClipRect = false;
    }

    public int Width => m_hud.Dimension.Width;
    public int Height => m_hud.Dimension.Height;
    public int StatusBarTop => m_statusBarTop >= 0 ? m_statusBarTop : (int)(m_hud.Dimension.Height * 0.84);

    public int GetFontHeight(string fontName)
    {
        string font = ResolveFont(fontName);
        int h = m_hud.GetFontMaxHeight(font);
        if (h > 0)
            return h;
        var resolved = m_hud.ArchiveCollection.GetFont(font);
        return resolved != null && resolved.MaxHeight > 0 ? resolved.MaxHeight : 12;
    }

    public int MeasureTextWidth(string fontName, string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        string font = ResolveFont(fontName);
        int h = Math.Max(8, GetFontHeight(font));
        var dim = m_hud.MeasureText(text, font, h);
        return dim.Width > 0 ? dim.Width : text.Length * 8;
    }

    public void SetClipRect(int x, int y, int width, int height)
    {
        m_hasClipRect = true;
        m_clipLeft = x;
        m_clipTop = y;
        m_clipRight = x + Math.Max(0, width);
        m_clipBottom = y + Math.Max(0, height);
    }

    public void GetClipRect(out int x, out int y, out int width, out int height)
    {
        if (m_hasClipRect)
        {
            x = m_clipLeft;
            y = m_clipTop;
            width = Math.Max(0, m_clipRight - m_clipLeft);
            height = Math.Max(0, m_clipBottom - m_clipTop);
        }
        else
        {
            x = 0;
            y = 0;
            width = Width;
            height = Height;
        }
    }

    public void ClearClipRect() => m_hasClipRect = false;

    public void Dim(uint argbColor, float alpha, int x, int y, int width, int height)
    {
        int x1 = x;
        int y1 = y;
        int x2 = x + width;
        int y2 = y + height;
        if (!ClipBox(ref x1, ref y1, ref x2, ref y2, null))
            return;

        var color = UnpackColor(argbColor, defaultOpaqueIfZeroAlpha: true);
        m_hud.FillBox(new HudBox((x1, y1), (x2, y2)), color, alpha: Math.Clamp(alpha, 0f, 1f));
    }

    public void Clear(int left, int top, int right, int bottom, uint color)
    {
        int x1 = Math.Min(left, right);
        int y1 = Math.Min(top, bottom);
        int x2 = Math.Max(left, right);
        int y2 = Math.Max(top, bottom);
        if (!ClipBox(ref x1, ref y1, ref x2, ref y2, null))
            return;

        var c = UnpackColor(color, defaultOpaqueIfZeroAlpha: true);
        m_hud.FillBox(new HudBox((x1, y1), (x2, y2)), c, alpha: c.A / 255f);
    }

    public void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255)
    {
        float a = Math.Clamp(alpha / 255f, 0f, 1f);
        if (a <= 0f)
            return;
        var c = UnpackColor(color, defaultOpaqueIfZeroAlpha: true);
        if (x0 == x1 || y0 == y1)
        {
            int bx1 = Math.Min(x0, x1);
            int by1 = Math.Min(y0, y1);
            int bx2 = Math.Max(x0, x1) + 1;
            int by2 = Math.Max(y0, y1) + 1;
            if (ClipBox(ref bx1, ref by1, ref bx2, ref by2, null))
                m_hud.FillBox(new HudBox((bx1, by1), (bx2, by2)), c, alpha: a);
            return;
        }
        m_hud.Line(new Seg2D((x0, y0), (x1, y1)), new Color((byte)Math.Clamp(alpha, 0, 255), c.R, c.G, c.B));
    }

    public void DrawThickLine(int x0, int y0, int x1, int y1, double thickness, uint color, int alpha = 255)
    {
        int thick = Math.Max(1, (int)Math.Round(thickness));
        if (thick <= 1)
        {
            DrawLine(x0, y0, x1, y1, color, alpha);
            return;
        }

        float a = Math.Clamp(alpha / 255f, 0f, 1f);
        if (a <= 0f)
            return;

        var c = UnpackColor(color, defaultOpaqueIfZeroAlpha: true);
        int half = thick / 2;
        if (x0 == x1 || y0 == y1)
        {
            int bx1 = Math.Min(x0, x1) - (x0 == x1 ? half : 0);
            int by1 = Math.Min(y0, y1) - (y0 == y1 ? half : 0);
            int bx2 = Math.Max(x0, x1) + (x0 == x1 ? thick - half : 1);
            int by2 = Math.Max(y0, y1) + (y0 == y1 ? thick - half : 1);
            if (ClipBox(ref bx1, ref by1, ref bx2, ref by2, null))
                m_hud.FillBox(new HudBox((bx1, by1), (bx2, by2)), c, alpha: a);
            return;
        }

        double dx = x1 - x0;
        double dy = y1 - y0;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6)
        {
            int bx1 = x0 - half, by1 = y0 - half, bx2 = x0 - half + thick, by2 = y0 - half + thick;
            if (ClipBox(ref bx1, ref by1, ref bx2, ref by2, null))
                m_hud.FillBox(new HudBox((bx1, by1), (bx2, by2)), c, alpha: a);
            return;
        }

        double nx = -dy / len;
        double ny = dx / len;
        var lc = new Color((byte)Math.Clamp(alpha, 0, 255), c.R, c.G, c.B);
        for (int i = -half; i <= thick - half - 1; i++)
        {
            double ox = nx * i;
            double oy = ny * i;
            m_hud.Line(new Seg2D((x0 + ox, y0 + oy), (x1 + ox, y1 + oy)), lc);
        }
    }

    public void DrawText(string fontName, int translationColor, double x, double y, string text) =>
        DrawText(fontName, translationColor, x, y, text, ZScriptDrawOptions.Default);

    public void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options)
    {
        if (string.IsNullOrEmpty(text))
            return;

        string font = ResolveFont(fontName);
        Color color = options.HasColor
            ? UnpackColor(options.Color, defaultOpaqueIfZeroAlpha: true)
            : MapFontTranslationColor(translationColor);
        float alpha = Math.Clamp(options.Alpha, 0f, 1f);
        int baseFontSize = Math.Max(8, GetFontHeight(font));
        double scaleY = options.ScaleY > 0 ? options.ScaleY : 1.0;

        int px, py, scaledFontSize;
        if (options.VirtualWidth > 0 && options.VirtualHeight > 0)
        {
            var scale = ComputeVirtualTransform(options.VirtualWidth, options.VirtualHeight, options.KeepRatio, out double ofsX, out double ofsY);
            px = (int)Math.Round(ofsX + (x - options.LeftOffset) * scale.X);
            py = (int)Math.Round(ofsY + (y - options.TopOffset) * scale.Y);
            scaledFontSize = Math.Max(8, (int)Math.Round(baseFontSize * scale.Y * scaleY));
        }
        else if (options.CleanNoMove1 || options.Clean)
        {
            double cleanScale = Math.Max(1.0, Math.Min(Width / 320.0, Height / 200.0));
            px = (int)Math.Round(x - options.LeftOffset * cleanScale);
            py = (int)Math.Round(y - options.TopOffset * cleanScale);
            scaledFontSize = Math.Max(8, (int)Math.Round(baseFontSize * cleanScale * scaleY));
        }
        else
        {
            px = (int)Math.Round(x - options.LeftOffset);
            py = (int)Math.Round(y - options.TopOffset);
            scaledFontSize = Math.Max(8, (int)Math.Round(baseFontSize * scaleY));
        }

        if (IsOutsideClip(px, py, options))
            return;

        m_hud.Text(text, font, scaledFontSize, (px, py), color: color, alpha: alpha);
    }

    public void DrawTexture(int textureIndex, double x, double y) =>
        DrawTexture(textureIndex, x, y, ZScriptDrawOptions.Default);

    public void DrawTexture(int textureIndex, double x, double y, in ZScriptDrawOptions options)
    {
        if (!TryResolveTexture(textureIndex, out string texName, out int w, out int h))
            return;

        float alpha = Math.Clamp(options.Alpha, 0f, 1f);
        if (alpha <= 0f)
            return;
        if (m_hud.Textures.TryGet(texName, out var handle))
        {
            w = Math.Max(1, handle.Dimension.Width);
            h = Math.Max(1, handle.Dimension.Height);
        }

        Color? tint = null;
        if (options.HasFillColor)
            tint = UnpackColor(options.FillColor, defaultOpaqueIfZeroAlpha: true);
        else if (options.HasColor)
            tint = UnpackColor(options.Color, defaultOpaqueIfZeroAlpha: true);
        else if (options.ColorOverlay != 0)
            tint = UnpackColor(options.ColorOverlay, defaultOpaqueIfZeroAlpha: true);

        if (options.Fullscreen)
        {
            m_hud.Image(texName, new HudBox((0, 0), (Width, Height)), color: tint, alpha: alpha, flipX: options.FlipX);
            return;
        }

        double drawW = options.DestWidth > 0 ? options.DestWidth : w * (options.ScaleX > 0 ? options.ScaleX : 1.0);
        double drawH = options.DestHeight > 0 ? options.DestHeight : h * (options.ScaleY > 0 ? options.ScaleY : 1.0);

        double localX = x - options.LeftOffset;
        double localY = y - options.TopOffset;
        if (options.CenterOffset)
        {
            localX -= drawW * 0.5;
            localY -= drawH * 0.5;
        }
        else if (options.CenterBottomOffset)
        {
            localX -= drawW * 0.5;
            localY -= drawH;
        }

        int px, py, pw, ph;
        if (options.VirtualWidth > 0 && options.VirtualHeight > 0)
        {
            var scale = ComputeVirtualTransform(options.VirtualWidth, options.VirtualHeight, options.KeepRatio, out double ofsX, out double ofsY);
            px = (int)Math.Round(ofsX + localX * scale.X);
            py = (int)Math.Round(ofsY + localY * scale.Y);
            pw = Math.Max(1, (int)Math.Round(drawW * scale.X));
            ph = Math.Max(1, (int)Math.Round(drawH * scale.Y));
        }
        else if (options.CleanNoMove1 || options.Clean)
        {
            double cleanScale = Math.Max(1.0, Math.Min(Width / 320.0, Height / 200.0));
            px = (int)Math.Round(localX);
            py = (int)Math.Round(localY);
            pw = Math.Max(1, (int)Math.Round(drawW * cleanScale));
            ph = Math.Max(1, (int)Math.Round(drawH * cleanScale));
        }
        else
        {
            px = (int)Math.Round(localX);
            py = (int)Math.Round(localY);
            pw = Math.Max(1, (int)Math.Round(drawW));
            ph = Math.Max(1, (int)Math.Round(drawH));
        }

        int x1 = px, y1 = py, x2 = px + pw, y2 = py + ph;
        if (!ClipBox(ref x1, ref y1, ref x2, ref y2, options))
            return;

        ImageBox2I? crop = null;
        if (x1 != px || y1 != py || x2 != px + pw || y2 != py + ph)
        {
            double u0 = (x1 - px) / (double)Math.Max(1, pw);
            double v0 = (y1 - py) / (double)Math.Max(1, ph);
            double u1 = (x2 - px) / (double)Math.Max(1, pw);
            double v1 = (y2 - py) / (double)Math.Max(1, ph);
            int cx0 = Math.Clamp((int)Math.Floor(u0 * w), 0, w);
            int cy0 = Math.Clamp((int)Math.Floor(v0 * h), 0, h);
            int cx1 = Math.Clamp((int)Math.Ceiling(u1 * w), cx0, w);
            int cy1 = Math.Clamp((int)Math.Ceiling(v1 * h), cy0, h);
            if (cx1 > cx0 && cy1 > cy0)
                crop = new ImageBox2I((cx0, cy0), (cx1, cy1));
        }

        m_hud.Image(texName, new HudBox((x1, y1), (x2, y2)), color: tint, alpha: alpha, crop: crop, flipX: options.FlipX);
    }

    public void DrawShape(int textureIndex, ZScriptShape2D shape, in ZScriptDrawOptions options)
    {
        if (shape.Vertices.Count == 0 || !TryResolveTexture(textureIndex, out string texName, out _, out _))
            return;

        float alpha = Math.Clamp(options.Alpha, 0f, 1f);
        Color tint = options.HasColor
            ? UnpackColor(options.Color, defaultOpaqueIfZeroAlpha: true)
            : (options.HasFillColor ? UnpackColor(options.FillColor, defaultOpaqueIfZeroAlpha: true) : Color.White);

        // Per GZDoom F2DDrawer::AddShape, Shape2D vertices are always in physical screen coordinates
        // (DTA_VirtualWidth/DTA_VirtualHeight do not rescale Shape2D geometry; Shape2DTransform applies directly).
        var xform = shape.Transform;

        if (shape.Triangles.Count > 0)
        {
            int vertCount = shape.Vertices.Count;
            var positions = new Vec2F[vertCount];
            var uvs = new Vec2F[vertCount];
            for (int i = 0; i < vertCount; i++)
            {
                var (vx, vy) = shape.Vertices[i];
                if (xform != null)
                    (vx, vy) = xform.TransformPoint(vx, vy);
                positions[i] = new Vec2F((float)vx, (float)vy);
                if (i < shape.Coords.Count)
                {
                    var (u, v) = shape.Coords[i];
                    uvs[i] = new Vec2F((float)u, (float)v);
                }
            }

            var indices = new int[shape.Triangles.Count * 3];
            for (int i = 0; i < shape.Triangles.Count; i++)
            {
                var (a, b, c) = shape.Triangles[i];
                indices[i * 3] = a;
                indices[i * 3 + 1] = b;
                indices[i * 3 + 2] = c;
            }

            m_hud.TexturedTriangles(texName, positions, uvs, indices, color: tint, alpha: alpha);
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < shape.Vertices.Count; i++)
        {
            var (vx, vy) = shape.Vertices[i];
            if (xform != null)
                (vx, vy) = xform.TransformPoint(vx, vy);
            if (vx < minX) minX = vx;
            if (vy < minY) minY = vy;
            if (vx > maxX) maxX = vx;
            if (vy > maxY) maxY = vy;
        }

        if (maxX <= minX || maxY <= minY)
            return;

        var box = new HudBox(
            ((int)Math.Round(minX), (int)Math.Round(minY)),
            ((int)Math.Round(maxX), (int)Math.Round(maxY)));
        m_hud.Image(texName, box, color: tint, alpha: alpha);
    }

    private bool ClipBox(ref int x1, ref int y1, ref int x2, ref int y2, in ZScriptDrawOptions? opts)
    {
        if (m_hasClipRect)
        {
            if (x1 < m_clipLeft) x1 = m_clipLeft;
            if (y1 < m_clipTop) y1 = m_clipTop;
            if (x2 > m_clipRight) x2 = m_clipRight;
            if (y2 > m_clipBottom) y2 = m_clipBottom;
        }
        if (opts is { HasClipRect: true } o)
        {
            if (x1 < o.ClipLeft) x1 = o.ClipLeft;
            if (y1 < o.ClipTop) y1 = o.ClipTop;
            if (x2 > o.ClipRight) x2 = o.ClipRight;
            if (y2 > o.ClipBottom) y2 = o.ClipBottom;
        }
        return x2 > x1 && y2 > y1;
    }

    private bool IsOutsideClip(int px, int py, in ZScriptDrawOptions opts)
    {
        if (m_hasClipRect && (px >= m_clipRight || py >= m_clipBottom))
            return true;
        if (opts.HasClipRect && (px >= opts.ClipRight || py >= opts.ClipBottom))
            return true;
        return false;
    }

    private static Color UnpackColor(uint argb, bool defaultOpaqueIfZeroAlpha)
    {
        byte a = (byte)((argb >> 24) & 0xFF);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        if (defaultOpaqueIfZeroAlpha && a == 0)
            a = 255;
        return new Color(a, r, g, b);
    }

    private bool TryResolveTexture(int textureIndex, out string name, out int width, out int height)
    {
        if (textureIndex <= 0)
        {
            name = string.Empty;
            width = 0;
            height = 0;
            return false;
        }

        if (m_runtime != null && m_runtime.TryGetTextureInfo(textureIndex, out name, out width, out height))
        {
            if (width <= 0) width = 16;
            if (height <= 0) height = 16;
            return !string.IsNullOrEmpty(name);
        }

        var tex = m_hud.ArchiveCollection.TextureManager.GetTexture(textureIndex);
        if (tex.Index == Constants.NoTextureIndex || string.IsNullOrEmpty(tex.Name))
        {
            name = string.Empty;
            width = 0;
            height = 0;
            return false;
        }

        name = tex.Name;
        width = tex.Image?.Width ?? 16;
        height = tex.Image?.Height ?? 16;
        return true;
    }

    private Vec2D ComputeVirtualTransform(int virtualW, int virtualH, bool keepRatio, out double ofsX, out double ofsY)
    {
        double sx = Width / (double)Math.Max(1, virtualW);
        double sy = Height / (double)Math.Max(1, virtualH);
        if (keepRatio)
        {
            double s = Math.Min(sx, sy);
            ofsX = (Width - virtualW * s) * 0.5;
            ofsY = (Height - virtualH * s) * 0.5;
            return new Vec2D(s, s);
        }

        ofsX = 0;
        ofsY = 0;
        return new Vec2D(sx, sy);
    }

    private string ResolveFont(string fontName)
    {
        if (string.IsNullOrEmpty(fontName))
            return Constants.Fonts.Small;
        if (fontName.Equals("smallfont", StringComparison.OrdinalIgnoreCase) ||
            fontName.Equals("newsmallfont", StringComparison.OrdinalIgnoreCase))
            return Constants.Fonts.Small;
        if (fontName.Equals("bigfont", StringComparison.OrdinalIgnoreCase))
            return Constants.Fonts.LargeHud;
        if (fontName.Equals("confont", StringComparison.OrdinalIgnoreCase) ||
            fontName.Equals("newconsolefont", StringComparison.OrdinalIgnoreCase))
            return Constants.Fonts.Console;

        // Check ArchiveCollection.GetFont so FON2 / FON1 / FONTDEFS mod fonts work seamlessly
        if (m_hud.ArchiveCollection.GetFont(fontName) != null)
            return fontName;

        return Constants.Fonts.Small;
    }

    private static Color MapFontTranslationColor(int cr) => cr switch
    {
        0 => new Color(255, 180, 60, 60),    // CR_BRICK
        1 => new Color(255, 210, 180, 140),  // CR_TAN
        2 => new Color(255, 160, 160, 160),  // CR_GRAY
        3 => new Color(255, 64, 224, 64),    // CR_GREEN
        4 => new Color(255, 160, 110, 60),   // CR_BROWN
        5 => new Color(255, 255, 215, 0),    // CR_GOLD
        6 => new Color(255, 255, 48, 48),    // CR_RED
        7 => new Color(255, 80, 140, 255),   // CR_BLUE
        8 => new Color(255, 255, 165, 0),    // CR_ORANGE
        9 => Color.White,                    // CR_WHITE
        10 => new Color(255, 255, 255, 64),  // CR_YELLOW
        12 => new Color(255, 32, 32, 32),    // CR_BLACK
        13 => new Color(255, 130, 190, 255), // CR_LIGHTBLUE
        14 => new Color(255, 255, 240, 200), // CR_CREAM
        15 => new Color(255, 160, 180, 70),  // CR_OLIVE
        16 => new Color(255, 32, 140, 32),   // CR_DARKGREEN
        17 => new Color(255, 160, 24, 24),   // CR_DARKRED
        20 => new Color(255, 190, 80, 255),  // CR_PURPLE
        22 => new Color(255, 64, 240, 240),  // CR_CYAN
        _ => Color.White
    };
}
