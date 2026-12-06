using System;
using System.Collections.Generic;
using System.Globalization;

namespace Helion.Util.Configs.Components;

/// <summary>
/// General-purpose handler for standard ZDoom/GZDoom HUD and UI scaling console variables
/// (<c>vid_scalemode</c>, <c>vid_scale_customwidth</c>/<c>height</c>, <c>vid_defwidth</c>/<c>height</c>,
/// <c>uiscale</c>, <c>hud_scale</c>, <c>hud_althudscale</c>, <c>st_scale</c>, <c>con_scaletext</c>,
/// <c>hud_aspectscale</c>, <c>crosshairscale</c>).
/// Translates mod HUD-fitting aliases and console commands into resolution-independent Helion
/// <see cref="ConfigHud"/> settings that adapt seamlessly across windowed and fullscreen displays.
/// </summary>
public sealed class ZDoomHudScaleController
{
    private int m_vidScaleMode;
    private int m_customWidth;
    private int m_customHeight;
    private double m_uiScale;
    private double m_hudScale;
    private double m_altHudScale;
    private double m_stScale;
    private double m_conScaleText;
    private double? m_preWidescreenWidth;
    private bool m_applying;

    public int VidScaleMode => m_vidScaleMode;
    public int CustomWidth => m_customWidth;
    public int CustomHeight => m_customHeight;

    /// <summary>
    /// Clears any custom virtual reference dimensions so normal Helion auto-scaling or manual scale applies.
    /// </summary>
    public void ResetReference(ConfigHud hud)
    {
        if (m_applying)
            return;

        m_vidScaleMode = 0;
        m_customWidth = 0;
        m_customHeight = 0;
        m_uiScale = 0;
        m_hudScale = 0;
        m_altHudScale = 0;
        m_stScale = 0;
        m_conScaleText = 0;
        hud.AutoScaleRefWidth = 0;
        hud.AutoScaleRefHeight = 0;
        hud.AcsOverlayScaleMultiplier = 1.0;
    }

    public bool TryHandleCommand(string command, IReadOnlyList<string> args, ConfigHud hud, int viewportWidth, int viewportHeight)
    {
        m_applying = true;
        try
        {
            return TryHandleCommandCore(command, args, hud, viewportWidth, viewportHeight);
        }
        finally
        {
            m_applying = false;
        }
    }

    private bool TryHandleCommandCore(string command, IReadOnlyList<string> args, ConfigHud hud, int viewportWidth, int viewportHeight)
    {
        if (command.Equals("hud_aspectscale", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count >= 1 && TryParseBool(args[0], out bool aspectScale))
            {
                hud.AspectScale.Set(aspectScale);
                if (!aspectScale)
                {
                    if (hud.Width.Value > 0)
                        m_preWidescreenWidth ??= hud.Width.Value;
                    hud.Width.Set(0.0);
                }
                else if (m_preWidescreenWidth.HasValue)
                {
                    hud.Width.Set(m_preWidescreenWidth.Value);
                    m_preWidescreenWidth = null;
                }
            }
            return true;
        }

        if (command.Equals("vid_scalemode", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count >= 1 && TryParseInt(args[0], out int mode))
            {
                m_vidScaleMode = mode;
                if (m_vidScaleMode == 5)
                {
                    ApplyCustomReferenceIfReady(hud, viewportWidth, viewportHeight);
                }
                else
                {
                    hud.AutoScaleRefWidth = 0;
                    hud.AutoScaleRefHeight = 0;
                    hud.AcsOverlayScaleMultiplier = 1.0;
                    if (hud.AutoScale.Value && viewportWidth > 0 && viewportHeight > 0)
                        hud.Scale.Set(HudView.CalculateAutoScale(viewportWidth, viewportHeight));
                }
            }
            return true;
        }

        if (command.Equals("vid_scale_customwidth", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("vid_defwidth", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count >= 1 && TryParseInt(args[0], out int w) && w >= 320)
            {
                m_customWidth = Math.Clamp(w, 320, 7680);
                if (m_vidScaleMode == 5)
                    ApplyCustomReferenceIfReady(hud, viewportWidth, viewportHeight);
            }
            return true;
        }

        if (command.Equals("vid_scale_customheight", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("vid_defheight", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count >= 1 && TryParseInt(args[0], out int h) && h >= 200)
            {
                m_customHeight = Math.Clamp(h, 200, 4320);
                if (m_vidScaleMode == 5)
                    ApplyCustomReferenceIfReady(hud, viewportWidth, viewportHeight);
            }
            return true;
        }

        bool isUiScale = command.Equals("uiscale", StringComparison.OrdinalIgnoreCase);
        bool isHudScale = command.Equals("hud_scale", StringComparison.OrdinalIgnoreCase);
        bool isAltHudScale = command.Equals("hud_althudscale", StringComparison.OrdinalIgnoreCase);
        bool isStScale = command.Equals("st_scale", StringComparison.OrdinalIgnoreCase);
        bool isConScaleText = command.Equals("con_scaletext", StringComparison.OrdinalIgnoreCase);

        if (isUiScale || isHudScale || isAltHudScale || isStScale || isConScaleText)
        {
            if (args.Count >= 1 && TryParseDouble(args[0], out double scaleVal))
            {
                double clamped = scaleVal <= 0 ? 0 : Math.Clamp(scaleVal, 0.5, 6.0);
                if (isUiScale) m_uiScale = clamped;
                else if (isHudScale) m_hudScale = clamped;
                else if (isAltHudScale) m_altHudScale = clamped;
                else if (isStScale) m_stScale = clamped;
                else if (isConScaleText) m_conScaleText = clamped;

                if (m_vidScaleMode == 5 && m_customWidth >= 320 && m_customHeight >= 200)
                {
                    ApplyCustomReferenceIfReady(hud, viewportWidth, viewportHeight);
                }
                else if (isConScaleText)
                {
                    if (clamped <= 0)
                    {
                        hud.AcsOverlayScaleMultiplier = 1.0;
                    }
                    else
                    {
                        double baseScale = Math.Max(1.0, hud.Scale.Value);
                        hud.AcsOverlayScaleMultiplier = Math.Clamp(clamped / baseScale, 0.5, 2.0);
                    }
                }
                else if (clamped <= 0)
                {
                    hud.AutoScaleRefWidth = 0;
                    hud.AutoScaleRefHeight = 0;
                    hud.AcsOverlayScaleMultiplier = 1.0;
                    hud.AutoScale.Set(true);
                    if (viewportWidth > 0 && viewportHeight > 0)
                        hud.Scale.Set(HudView.CalculateAutoScale(viewportWidth, viewportHeight));
                }
                else
                {
                    hud.AutoScaleRefWidth = 0;
                    hud.AutoScaleRefHeight = 0;
                    hud.AcsOverlayScaleMultiplier = 1.0;
                    hud.AutoScale.Set(false);
                    hud.Scale.Set(clamped);
                }
            }
            return true;
        }

        if (command.Equals("crosshairscale", StringComparison.OrdinalIgnoreCase))
        {
            // In GZDoom, crosshairscale 0 means "default unscaled crosshair"; only apply positive overrides.
            if (args.Count >= 1 && TryParseDouble(args[0], out double chScale) && chScale > 0)
                hud.CrosshairScale.Set(Math.Clamp(chScale, 0.25, 5.0));
            return true;
        }

        return false;
    }

    private void ApplyCustomReferenceIfReady(ConfigHud hud, int viewportWidth, int viewportHeight)
    {
        if (m_customWidth < 320 || m_customHeight < 200)
            return;

        double refDivisor = FirstPositive(m_hudScale, m_uiScale, m_altHudScale, m_stScale, m_conScaleText, 1.0);
        double refW = Math.Clamp(m_customWidth / refDivisor, 320.0, 1920.0);
        double refH = Math.Clamp(m_customHeight / refDivisor, 200.0, 1080.0);

        hud.AutoScaleRefWidth = refW;
        hud.AutoScaleRefHeight = refH;
        hud.AcsOverlayScaleMultiplier = m_conScaleText > 0
            ? Math.Clamp(m_conScaleText / refDivisor, 0.5, 2.0)
            : 1.0;

        hud.AutoScale.Set(true);
        if (viewportWidth > 0 && viewportHeight > 0)
            hud.Scale.Set(HudView.CalculateAutoScale(viewportWidth, viewportHeight, refW, refH));
    }

    private static double FirstPositive(double a, double b, double c, double d, double e, double fallback)
    {
        if (a > 0) return a;
        if (b > 0) return b;
        if (c > 0) return c;
        if (d > 0) return d;
        if (e > 0) return e;
        return fallback;
    }

    private static bool TryParseInt(string s, out int value) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryParseDouble(string s, out double value) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static bool TryParseBool(string s, out bool value)
    {
        if (bool.TryParse(s, out value))
            return true;
        if (TryParseInt(s, out int i))
        {
            value = i != 0;
            return true;
        }
        value = false;
        return false;
    }
}
