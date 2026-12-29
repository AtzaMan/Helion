using System;
using System.Runtime.CompilerServices;

namespace Helion.Graphics;

/// <summary>
/// Stateless, thread-safe, alpha-aware ARGB (0xAARRGGBB) xBRZ 2x–5x image scaler.
/// Uses alpha-weighted perceptual YCbCr color distance and premultiplied alpha-weighted
/// blending so transparent edges, translucent HUD overlays, and faint glowing sprites
/// upscale smoothly without opaque alpha corruption or dark border halos.
/// </summary>
public static class XbrzArgbScaler
{
    private const float LuminanceWeight = 1.0f;
    private const float EqualColorTolerance = 30.0f;
    private const float DominantDirectionThreshold = 3.6f;
    private const float SteepDirectionThreshold = 2.2f;
    private const float CenterDirectionBias = 4.0f;

    // BT.2020 YCbCr coefficients (matching xBRZ 1.5–1.8)
    private const float Kr = 0.2627f;
    private const float Kb = 0.0593f;
    private const float Kg = 1.0f - Kr - Kb;
    private const float ScaleB = 0.5f / (1.0f - Kb);
    private const float ScaleR = 0.5f / (1.0f - Kr);

    private const byte BlendNone = 0;
    private const byte BlendNormal = 1;
    private const byte BlendDominant = 2;

    // Corner bit positions in per-pixel blend byte (2 bits per corner)
    private const int ShiftTopR = 0;
    private const int ShiftBottomR = 2;
    private const int ShiftBottomL = 4;
    private const int ShiftTopL = 6;

    public static void Scale(int factor, uint[] src, uint[] dst, int srcWidth, int srcHeight)
    {
        if (factor < 2 || factor > 5)
            throw new ArgumentOutOfRangeException(nameof(factor), "Scale factor must be between 2 and 5.");
        if (srcWidth <= 0 || srcHeight <= 0)
            return;

        int dstWidth = srcWidth * factor;
        byte[] preProcBuffer = new byte[srcWidth];

        // Pre-compute blend info for row -1 (boundary row clamped to row 0) so row 0 has top corners populated.
        if (srcHeight > 0)
        {
            for (int x = 0; x < srcWidth; x++)
            {
                // Row y = -1: corners (f, g, j, k) sit at rows (-1, 0), clamped to (0, 0).
                // Only bottom corners of row -1 (= top corners of row 0) matter, and since rows -1 and 0 are identical,
                // f == j and g == k, so no diagonal blend triggers on row -1.
                preProcBuffer[x] = 0;
            }
        }

        for (int y = 0; y < srcHeight; y++)
        {
            int yM1 = Math.Max(y - 1, 0);
            int y0 = y;
            int yP1 = Math.Min(y + 1, srcHeight - 1);
            int yP2 = Math.Min(y + 2, srcHeight - 1);

            int rowM1 = yM1 * srcWidth;
            int row0 = y0 * srcWidth;
            int rowP1 = yP1 * srcWidth;
            int rowP2 = yP2 * srcWidth;

            byte blendXy1 = 0; // Top-left corner accumulator for pixel (x, y + 1)

            for (int x = 0; x < srcWidth; x++)
            {
                int xM1 = Math.Max(x - 1, 0);
                int x0 = x;
                int xP1 = Math.Min(x + 1, srcWidth - 1);
                int xP2 = Math.Min(x + 2, srcWidth - 1);

                uint e = src[row0 + x0];

                // Fast check for the 4x4 corner kernel centered on bottom-right corner of (x, y):
                // | a | b | c | d |   (row y - 1)
                // | e | f | g | h |   (row y)       note: f = (x, y), g = (x + 1, y)
                // | i | j | k | l |   (row y + 1)   note: j = (x, y + 1), k = (x + 1, y + 1)
                // | m | n | o | p |   (row y + 2)
                uint kf = e;
                uint kg = src[row0 + xP1];
                uint kj = src[rowP1 + x0];
                uint kk = src[rowP1 + xP1];

                byte blendF = BlendNone;
                byte blendG = BlendNone;
                byte blendJ = BlendNone;
                byte blendK = BlendNone;

                if (!((kf == kg && kj == kk) || (kf == kj && kg == kk)))
                {
                    uint kb = src[rowM1 + x0];
                    uint kc = src[rowM1 + xP1];
                    uint ke = src[row0 + xM1];
                    uint kh = src[row0 + xP2];
                    uint ki = src[rowP1 + xM1];
                    uint kl = src[rowP1 + xP2];
                    uint kn = src[rowP2 + x0];
                    uint ko = src[rowP2 + xP1];

                    float jg = DistYCbCrAlpha(ki, kf) + DistYCbCrAlpha(kf, kc)
                             + DistYCbCrAlpha(kn, kk) + DistYCbCrAlpha(kk, kh)
                             + CenterDirectionBias * DistYCbCrAlpha(kj, kg);

                    float fk = DistYCbCrAlpha(ke, kj) + DistYCbCrAlpha(kj, ko)
                             + DistYCbCrAlpha(kb, kg) + DistYCbCrAlpha(kg, kl)
                             + CenterDirectionBias * DistYCbCrAlpha(kf, kk);

                    if (jg < fk)
                    {
                        bool dominant = DominantDirectionThreshold * jg < fk;
                        if (kf != kg && kf != kj)
                            blendF = dominant ? BlendDominant : BlendNormal;
                        if (kk != kg && kk != kj)
                            blendK = dominant ? BlendDominant : BlendNormal;
                    }
                    else if (fk < jg)
                    {
                        bool dominant = DominantDirectionThreshold * fk < jg;
                        if (kj != kf && kj != kk)
                            blendJ = dominant ? BlendDominant : BlendNormal;
                        if (kg != kf && kg != kk)
                            blendG = dominant ? BlendDominant : BlendNormal;
                    }
                }

                // Current pixel (x, y) already has its TopL and TopR from the previous row (preProcBuffer[x]),
                // and its BottomL from the previous column's blendG (stored into preProcBuffer[x] when x-1 processed).
                byte blendXy = preProcBuffer[x];
                blendXy |= (byte)(blendF << ShiftBottomR);

                // Propagate bottom-left corner to next pixel on this row (x + 1, y)
                if (x + 1 < srcWidth)
                    preProcBuffer[x + 1] |= (byte)(blendG << ShiftBottomL);

                // Save top corners for pixel (x, y + 1): its TopL came from previous column's blendK (blendXy1),
                // and its TopR is blendJ from this 4x4 kernel.
                preProcBuffer[x] = (byte)(blendXy1 | (blendJ << ShiftTopR));

                // Next column's (x + 1, y + 1) gets TopL = blendK
                blendXy1 = (byte)(blendK << ShiftTopL);

                // Fill output N x N block with center pixel e
                int dstBase = (y * factor) * dstWidth + (x * factor);
                FillBlock(dst, dstBase, dstWidth, factor, e);

                if (blendXy == 0)
                    continue;

                // 3x3 neighborhood centered at (x, y) = e
                uint a = src[rowM1 + xM1];
                uint b = src[rowM1 + x0];
                uint c = src[rowM1 + xP1];
                uint d = src[row0 + xM1];
                uint f = kg;
                uint g = src[rowP1 + xM1];
                uint h = kj;
                uint i = kk;

                // R0: Bottom-Right corner (between f and h, diagonal i)
                byte br = (byte)((blendXy >> ShiftBottomR) & 3);
                if (br != BlendNone)
                    BlendCornerRotation(factor, dst, dstBase, dstWidth, 0, br,
                        (byte)((blendXy >> ShiftTopR) & 3), (byte)((blendXy >> ShiftBottomL) & 3),
                        a, b, c, d, e, f, g, h, i);

                // R90 (90° CW): Top-Right corner (between b and f, diagonal c)
                byte tr = (byte)((blendXy >> ShiftTopR) & 3);
                if (tr != BlendNone)
                    BlendCornerRotation(factor, dst, dstBase, dstWidth, 1, tr,
                        (byte)((blendXy >> ShiftTopL) & 3), (byte)((blendXy >> ShiftBottomR) & 3),
                        g, d, a, h, e, b, i, f, c);

                // R180 (180°): Top-Left corner (between d and b, diagonal a)
                byte tl = (byte)((blendXy >> ShiftTopL) & 3);
                if (tl != BlendNone)
                    BlendCornerRotation(factor, dst, dstBase, dstWidth, 2, tl,
                        (byte)((blendXy >> ShiftBottomL) & 3), (byte)((blendXy >> ShiftTopR) & 3),
                        i, h, g, f, e, d, c, b, a);

                // R270 (270° CW): Bottom-Left corner (between h and d, diagonal g)
                byte bl = (byte)((blendXy >> ShiftBottomL) & 3);
                if (bl != BlendNone)
                    BlendCornerRotation(factor, dst, dstBase, dstWidth, 3, bl,
                        (byte)((blendXy >> ShiftBottomR) & 3), (byte)((blendXy >> ShiftTopL) & 3),
                        c, f, i, b, e, h, a, d, g);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillBlock(uint[] dst, int dstBase, int dstWidth, int factor, uint color)
    {
        for (int r = 0; r < factor; r++)
        {
            int rowStart = dstBase + r * dstWidth;
            for (int c = 0; c < factor; c++)
                dst[rowStart + c] = color;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendCornerRotation(
        int factor,
        uint[] dst,
        int dstBase,
        int dstWidth,
        int rot,
        byte curBlend,
        byte adjTopR,
        byte adjBottomL,
        uint a, uint b, uint c,
        uint d, uint e, uint f,
        uint g, uint h, uint i)
    {
        bool doLineBlend;
        if (curBlend >= BlendDominant)
        {
            doLineBlend = true;
        }
        else if (adjTopR != BlendNone && !ColorsEqual(e, g))
        {
            doLineBlend = false;
        }
        else if (adjBottomL != BlendNone && !ColorsEqual(e, c))
        {
            doLineBlend = false;
        }
        else if (ColorsEqual(g, h) && ColorsEqual(h, i) && ColorsEqual(i, f) && ColorsEqual(f, c) && !ColorsEqual(e, i))
        {
            doLineBlend = false;
        }
        else
        {
            doLineBlend = true;
        }

        uint px = DistYCbCrAlpha(e, f) <= DistYCbCrAlpha(e, h) ? f : h;

        if (!doLineBlend)
        {
            ApplyBlendCorner(factor, dst, dstBase, dstWidth, rot, px);
            return;
        }

        float fg = DistYCbCrAlpha(f, g);
        float hc = DistYCbCrAlpha(h, c);

        bool haveShallowLine = SteepDirectionThreshold * fg <= hc && e != g && d != g;
        bool haveSteepLine = SteepDirectionThreshold * hc <= fg && e != c && b != c;

        if (haveShallowLine)
        {
            if (haveSteepLine)
                ApplyBlendSteepAndShallow(factor, dst, dstBase, dstWidth, rot, px);
            else
                ApplyBlendShallow(factor, dst, dstBase, dstWidth, rot, px);
        }
        else if (haveSteepLine)
        {
            ApplyBlendSteep(factor, dst, dstBase, dstWidth, rot, px);
        }
        else
        {
            ApplyBlendDiagonal(factor, dst, dstBase, dstWidth, rot, px);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RotIndex(int dstBase, int dstWidth, int factor, int rot, int r, int c)
    {
        int rr, cc;
        switch (rot)
        {
            case 0:
                rr = r;
                cc = c;
                break;
            case 1:
                rr = factor - 1 - c;
                cc = r;
                break;
            case 2:
                rr = factor - 1 - r;
                cc = factor - 1 - c;
                break;
            default:
                rr = c;
                cc = factor - 1 - r;
                break;
        }
        return dstBase + rr * dstWidth + cc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixPixel(uint[] dst, int dstBase, int dstWidth, int factor, int rot, int r, int c, int n, int m, uint front)
    {
        int idx = RotIndex(dstBase, dstWidth, factor, rot, r, c);
        dst[idx] = AlphaBlend(n, m, dst[idx], front);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetPixel(uint[] dst, int dstBase, int dstWidth, int factor, int rot, int r, int c, uint front)
    {
        dst[RotIndex(dstBase, dstWidth, factor, rot, r, c)] = front;
    }

    private static void ApplyBlendShallow(int factor, uint[] dst, int dstBase, int dstWidth, int rot, uint col)
    {
        switch (factor)
        {
            case 2:
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 1, 3, 4, col);
                break;
            case 3:
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 1, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 1, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 3, rot, 2, 2, col);
                break;
            case 4:
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 2, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 1, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 2, 3, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 3, 2, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 3, 3, col);
                break;
            case 5:
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 2, 4, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 1, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 3, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 2, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 3, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 3, 4, col);
                break;
        }
    }

    private static void ApplyBlendSteep(int factor, uint[] dst, int dstBase, int dstWidth, int rot, uint col)
    {
        switch (factor)
        {
            case 2:
                MixPixel(dst, dstBase, dstWidth, 2, rot, 0, 1, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 1, 3, 4, col);
                break;
            case 3:
                MixPixel(dst, dstBase, dstWidth, 3, rot, 0, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 1, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 1, 2, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 3, rot, 2, 2, col);
                break;
            case 4:
                MixPixel(dst, dstBase, dstWidth, 4, rot, 0, 3, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 2, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 1, 3, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 2, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 2, 3, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 3, 3, col);
                break;
            case 5:
                MixPixel(dst, dstBase, dstWidth, 5, rot, 0, 4, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 2, 3, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 1, 4, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 3, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 2, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 3, col);
                break;
        }
    }

    private static void ApplyBlendSteepAndShallow(int factor, uint[] dst, int dstBase, int dstWidth, int rot, uint col)
    {
        switch (factor)
        {
            case 2:
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 2, rot, 0, 1, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 1, 5, 6, col);
                break;
            case 3:
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 0, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 1, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 1, 2, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 3, rot, 2, 2, col);
                break;
            case 4:
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 1, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 1, 3, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 0, 3, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 2, 2, 1, 3, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 3, 3, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 3, 2, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 2, 3, col);
                break;
            case 5:
                MixPixel(dst, dstBase, dstWidth, 5, rot, 0, 4, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 0, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 1, 4, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 1, 3, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 2, 3, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 2, 1, 4, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 3, 2, 3, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 2, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 3, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 4, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 3, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 2, col);
                break;
        }
    }

    private static void ApplyBlendDiagonal(int factor, uint[] dst, int dstBase, int dstWidth, int rot, uint col)
    {
        switch (factor)
        {
            case 2:
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 1, 1, 2, col);
                break;
            case 3:
                MixPixel(dst, dstBase, dstWidth, 3, rot, 1, 2, 1, 8, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 1, 1, 8, col);
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 2, 7, 8, col);
                break;
            case 4:
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 2, 1, 2, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 2, 3, 1, 2, col);
                SetPixel(dst, dstBase, dstWidth, 4, rot, 3, 3, col);
                break;
            case 5:
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 2, 1, 8, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 3, 1, 8, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 2, 4, 1, 8, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 3, 7, 8, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 4, 7, 8, col);
                SetPixel(dst, dstBase, dstWidth, 5, rot, 4, 4, col);
                break;
        }
    }

    private static void ApplyBlendCorner(int factor, uint[] dst, int dstBase, int dstWidth, int rot, uint col)
    {
        switch (factor)
        {
            case 2:
                MixPixel(dst, dstBase, dstWidth, 2, rot, 1, 1, 21, 100, col);
                break;
            case 3:
                MixPixel(dst, dstBase, dstWidth, 3, rot, 2, 2, 45, 100, col);
                break;
            case 4:
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 3, 68, 100, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 3, 2, 9, 100, col);
                MixPixel(dst, dstBase, dstWidth, 4, rot, 2, 3, 9, 100, col);
                break;
            case 5:
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 4, 86, 100, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 4, 3, 23, 100, col);
                MixPixel(dst, dstBase, dstWidth, 5, rot, 3, 4, 23, 100, col);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ColorsEqual(uint pix1, uint pix2)
    {
        if (pix1 == pix2)
            return true;
        return DistYCbCrAlpha(pix1, pix2) < EqualColorTolerance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DistYCbCrAlpha(uint pix1, uint pix2)
    {
        if (pix1 == pix2)
            return 0f;

        int a1 = (int)(pix1 >> 24);
        int a2 = (int)(pix2 >> 24);
        if (a1 == 0 && a2 == 0)
            return 0f;

        int rDiff = (int)((pix1 >> 16) & 0xFFu) - (int)((pix2 >> 16) & 0xFFu);
        int gDiff = (int)((pix1 >> 8) & 0xFFu) - (int)((pix2 >> 8) & 0xFFu);
        int bDiff = (int)(pix1 & 0xFFu) - (int)(pix2 & 0xFFu);

        float y = Kr * rDiff + Kg * gDiff + Kb * bDiff;
        float cB = ScaleB * (bDiff - y);
        float cR = ScaleR * (rDiff - y);
        float ly = LuminanceWeight * y;
        float d = MathF.Sqrt(ly * ly + cB * cB + cR * cR);

        if (a1 < a2)
            return (a1 * (1.0f / 255.0f)) * d + (a2 - a1);
        return (a2 * (1.0f / 255.0f)) * d + (a1 - a2);
    }

    /// <summary>
    /// Alpha-weighted premultiplied blend of <paramref name="front"/> (weight n/m) over
    /// <paramref name="back"/> (weight (m-n)/m). Guarantees zero RGB bleed from transparent pixels
    /// and exact linear alpha blending across semi-transparent gradients.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint AlphaBlend(int n, int m, uint back, uint front)
    {
        uint weightFront = (front >> 24) * (uint)n;
        uint weightBack = (back >> 24) * (uint)(m - n);
        uint weightSum = weightFront + weightBack;
        if (weightSum == 0)
            return 0u;

        uint outA = (weightSum + (uint)(m >> 1)) / (uint)m;
        uint half = weightSum >> 1;
        uint outR = (((front >> 16) & 0xFFu) * weightFront + ((back >> 16) & 0xFFu) * weightBack + half) / weightSum;
        uint outG = (((front >> 8) & 0xFFu) * weightFront + ((back >> 8) & 0xFFu) * weightBack + half) / weightSum;
        uint outB = ((front & 0xFFu) * weightFront + (back & 0xFFu) * weightBack + half) / weightSum;

        return (outA << 24) | (outR << 16) | (outG << 8) | outB;
    }
}
