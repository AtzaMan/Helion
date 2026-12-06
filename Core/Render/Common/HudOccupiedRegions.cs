using System;

namespace Helion.Render.Common;

/// <summary>
/// Tracks screen-space regions occupied by the active status bar (SBARDEF or SBARINFO)
/// during the current frame so engine HUD widgets (top-right stats/FPS) and mod overlays
/// (ACS HudMessages) can coordinate placement without overlapping.
/// </summary>
public struct HudOccupiedRegions
{
    public int BottomBarTop;
    public HudBox TopLeft;
    public HudBox TopRight;
    public HudBox BottomLeft;
    public HudBox BottomRight;

    /// <summary>
    /// True when the active status bar displays level stats outside the top bar (e.g., bottom corners)
    /// and no engine or status-bar widgets occupy the top edge, allowing upper custom ACS HUD clusters
    /// to dock cleanly near the top of the screen.
    /// </summary>
    public bool CompactTopEdge;

    public static HudOccupiedRegions Empty(int screenHeight) => new()
    {
        BottomBarTop = screenHeight
    };

    public static bool HasBounds(in HudBox box) => box.Max.X > box.Min.X && box.Max.Y > box.Min.Y;

    public static void Union(ref HudBox target, int minX, int minY, int maxX, int maxY)
    {
        if (maxX <= minX || maxY <= minY)
            return;

        if (!HasBounds(target))
        {
            target = new HudBox((minX, minY), (maxX, maxY));
            return;
        }

        target = new HudBox(
            (Math.Min(target.Min.X, minX), Math.Min(target.Min.Y, minY)),
            (Math.Max(target.Max.X, maxX), Math.Max(target.Max.Y, maxY)));
    }

    /// <summary>
    /// Classifies a non-fullscreen drawn element box into its occupied screen corner quadrant.
    /// Fullscreen overlays (visors/borders) and centered banners are ignored.
    /// </summary>
    public void RecordCorner(int screenW, int screenH, int minX, int minY, int maxX, int maxY)
    {
        if (screenW <= 0 || screenH <= 0)
            return;

        int x0 = Math.Clamp(minX, 0, screenW);
        int y0 = Math.Clamp(minY, 0, screenH);
        int x1 = Math.Clamp(maxX, 0, screenW);
        int y1 = Math.Clamp(maxY, 0, screenH);
        if (x1 <= x0 || y1 <= y0)
            return;

        // Ignore fullscreen visors, wide horizontal bars, or tall vertical overlays.
        if (x1 - x0 > (int)(screenW * 0.65) || y1 - y0 > (int)(screenH * 0.55))
            return;

        int midX = screenW / 2;
        int midY = screenH / 2;
        int centerX = (x0 + x1) / 2;
        int centerY = (y0 + y1) / 2;

        if (centerY < midY)
        {
            if (x0 >= midX)
                Union(ref TopRight, x0, y0, x1, y1);
            else if (x1 <= midX)
                Union(ref TopLeft, x0, y0, x1, y1);
        }
        else
        {
            if (x1 <= midX || (centerX < midX && x0 < (int)(screenW * 0.35)))
                Union(ref BottomLeft, x0, y0, x1, y1);
            else if (x0 >= midX || (centerX >= midX && x1 > (int)(screenW * 0.65)))
                Union(ref BottomRight, x0, y0, x1, y1);
        }
    }
}
