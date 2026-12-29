using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using Helion.Geometry.Boxes;
using Helion.Graphics;
using Helion.Render.Common;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Util;
using Helion.Util.Configs.Components;

namespace Helion.ACS;

public sealed class AcsHudMessage
{
    internal readonly record struct CachedMonoRun(string Text, Color Color, int LeadSpaces, string VisibleText, bool HasVisible);
    internal sealed class CachedParsedLine
    {
        public readonly List<CachedMonoRun> Runs = [];
        public bool HasVisible;
    }

    public int Id;
    public int Type;
    public int ColorRange;
    public string Text = string.Empty;
    public string FontName = string.Empty;
    public double X;
    public double Y;
    public int HudWidth;
    public int HudHeight;
    public int HoldTics;
    public int FadeInTics;
    public int FadeOutTics;
    public double TypeTicsPerChar;
    public int TypeTotalTics;
    public int ElapsedTics;
    public float BaseAlpha = 1.0f;
    public int ClipX;
    public int ClipY;
    public int ClipW;
    public int ClipH;
    public int WrapWidth;
    public bool StatusBar;
    public string? ColorString;

    internal List<CachedParsedLine>? CachedLines;
    internal bool CachedHasAnyText;
    internal bool CachedIsMonoFont;
    internal string? CachedText;
    internal string? CachedFontName;
    internal int CachedColorRange;
    internal int CachedWrapWidth;
    internal string? CachedColorString;
}

public sealed class AcsScreenFade
{
    public byte R;
    public byte G;
    public byte B;
    public byte EndR;
    public byte EndG;
    public byte EndB;
    public float StartAlpha;
    public float EndAlpha;
    public int DurationTics;
    public int ElapsedTics;
}

/// <summary>
/// Manages active ACS HudMessages (both text and SetFont-image overlays like Doom EXP's intro animation,
/// XP/Rank HUD, BuyMenu feedback, and kill-spree popups) plus FadeTo/FadeRange screen fades.
/// </summary>
public sealed class AcsHudState
{
    public const int HudMsgPlain = 0;
    public const int HudMsgFadeOut = 1;
    public const int HudMsgTypeOn = 2;
    public const int HudMsgFadeInOut = 3;
    public const uint HudMsgNotWith3DViewFlag = 0x00010000;
    public const uint HudMsgNotWithFullMapFlag = 0x00020000;
    public const uint HudMsgNotWithOverlayMapFlag = 0x00040000;
    public const uint HudMsgAlphaFlag = 0x10000000;
    public const uint HudMsgColorStringFlag = 0x20000000;
    public const uint HudMsgAddBlendFlag = 0x40000000;
    public const uint HudMsgLogFlag = 0x80000000;
    public const int CenterPrintMessageId = int.MinValue + 1;

    private readonly Dictionary<int, AcsHudMessage> m_keyedMessages = [];
    private readonly List<AcsHudMessage> m_unkeyedMessages = [];
    private readonly List<AcsHudMessage> m_sortedKeyed = [];
    private readonly List<int> m_expiredKeys = [];
    private readonly Dictionary<string, int> m_fontDefLineHeightCache = new(StringComparer.OrdinalIgnoreCase);
    private int[] m_lineWidthsBuffer = new int[64];
    private AcsScreenFade? m_fade;

    public string CurrentFont { get; set; } = string.Empty;
    public int HudWidth { get; set; }
    public int HudHeight { get; set; }
    public int ScreenWidth { get; private set; } = 1280;
    public int ScreenHeight { get; private set; } = 720;
    public int LastDockedTopLeftBottomY { get; private set; }

    public void SetScreenSize(int width, int height, double hudScale = 0)
    {
        if (width <= 0 || height <= 0)
            return;

        // Report UI-scaled virtual screen dimensions to ACS GetScreenWidth/GetScreenHeight so
        // scripts that call SetHudSize(GetScreenWidth(), GetScreenHeight(), ...) scale proportionally
        // with Helion's HUD scale across 720p, 1080p, 1440p, 4K, and ultrawide displays.
        double effectiveScale = hudScale > 0.01
            ? Math.Clamp(hudScale, 0.5, 10.0)
            : HudView.CalculateAutoScale(width, height);
        double uiDivisor = Math.Max(1.0, effectiveScale / 2.0);
        ScreenWidth = Math.Max(320, (int)Math.Round(width / uiDivisor));
        ScreenHeight = Math.Max(200, (int)Math.Round(height / uiDivisor));
    }

    /// <summary>
    /// Computes an aspect-aware scale factor for unscaled ACS HudMessages (when SetHudSize is not active).
    /// Preserves at least an 800x450 virtual layout canvas within the available play view height
    /// (800x600 on 4:3 fullscreen, 800x504 above a classic 4:3 status bar, 800x450 on 16:9 fullscreen,
    /// 952x450 above a classic 16:9 status bar) while tracking manual HUD scale adjustments.
    /// </summary>
    public static double ResolveUnscaledOverlayScale(double screenW, double screenH, double hudScale, double overlayScaleMultiplier = 1.0, double viewHeight = 0)
    {
        if (screenW <= 0 || screenH <= 0)
            return 1.0;

        double effectiveViewH = (viewHeight > 0 && viewHeight < screenH) ? viewHeight : screenH;
        double mult = overlayScaleMultiplier > 0.01 ? Math.Clamp(overlayScaleMultiplier, 0.5, 2.0) : 1.0;
        double baseOverlayScale = Math.Min(screenW / HudView.DefaultOverlayRefWidth, effectiveViewH / HudView.DefaultOverlayRefHeight);
        double autoHudScale = HudView.CalculateAutoScale((int)Math.Round(screenW), (int)Math.Round(screenH));

        double targetScale = baseOverlayScale * mult;
        if (hudScale > 0.01 && autoHudScale > 0.01)
        {
            double userFactor = hudScale / autoHudScale;
            targetScale *= userFactor;
            double maxSafeScale = Math.Min(screenW / HudView.DefaultHudRefWidth, effectiveViewH / HudView.DefaultHudRefHeight);
            targetScale = Math.Min(targetScale, Math.Max(baseOverlayScale * mult, maxSafeScale));
        }

        return Math.Clamp(targetScale, 0.5, 10.0);
    }

    public bool HasActiveContent => m_keyedMessages.Count > 0 || m_unkeyedMessages.Count > 0 || m_fade != null;
    public bool HasActiveFade => m_fade != null;
    public AcsScreenFade? ActiveFade => m_fade;
    public float CurrentFadeAlpha
    {
        get
        {
            if (m_fade == null)
                return 0f;
            float t = m_fade.DurationTics > 0 ? Math.Clamp(m_fade.ElapsedTics / (float)m_fade.DurationTics, 0f, 1f) : 1f;
            return m_fade.StartAlpha + (m_fade.EndAlpha - m_fade.StartAlpha) * t;
        }
    }
    public IReadOnlyCollection<AcsHudMessage> KeyedMessages => m_keyedMessages.Values;
    public IReadOnlyList<AcsHudMessage> UnkeyedMessages => m_unkeyedMessages;
    public int LastMessageSequence { get; private set; }
    public string LastMessageText { get; private set; } = string.Empty;
    public string LastMessageFont { get; private set; } = string.Empty;

    public void Clear()
    {
        m_keyedMessages.Clear();
        m_unkeyedMessages.Clear();
        m_fontDefLineHeightCache.Clear();
        m_fade = null;
        CurrentFont = string.Empty;
        HudWidth = 0;
        HudHeight = 0;
    }

    public void FadeTo(byte r, byte g, byte b, float targetAlpha, double durationSeconds)
    {
        float clampedTarget = Math.Clamp(targetAlpha, 0f, 1f);
        float startAlpha = CurrentFadeAlpha;
        int tics = durationSeconds <= 0.001 ? 0 : Math.Max(1, (int)Math.Round(durationSeconds * Constants.TicksPerSecond));
        if (tics == 0 && clampedTarget <= 0.001f)
        {
            m_fade = null;
            return;
        }

        m_fade = new AcsScreenFade
        {
            R = r,
            G = g,
            B = b,
            EndR = r,
            EndG = g,
            EndB = b,
            StartAlpha = tics == 0 ? clampedTarget : startAlpha,
            EndAlpha = clampedTarget,
            DurationTics = tics,
            ElapsedTics = 0
        };
    }

    public void SetFade(byte r, byte g, byte b, float startAlpha, float endAlpha, double durationSeconds) =>
        SetFadeRange(r, g, b, startAlpha, r, g, b, endAlpha, durationSeconds);

    public void SetFadeRange(byte r1, byte g1, byte b1, float startAlpha, byte r2, byte g2, byte b2, float endAlpha, double durationSeconds)
    {
        int tics = durationSeconds <= 0.001 ? 0 : Math.Max(1, (int)Math.Round(durationSeconds * Constants.TicksPerSecond));
        m_fade = new AcsScreenFade
        {
            R = r1,
            G = g1,
            B = b1,
            EndR = r2,
            EndG = g2,
            EndB = b2,
            StartAlpha = Math.Clamp(startAlpha, 0f, 1f),
            EndAlpha = Math.Clamp(endAlpha, 0f, 1f),
            DurationTics = tics,
            ElapsedTics = 0
        };
    }

    public void CancelFade() => m_fade = null;

    public void AddOrUpdateMessage(AcsHudMessage msg)
    {
        if (!string.IsNullOrEmpty(msg.Text))
            RecordLastMessage(msg.Text, msg.FontName);

        if (msg.Id != 0)
        {
            if (string.IsNullOrEmpty(msg.Text))
            {
                m_keyedMessages.Remove(msg.Id);
                return;
            }
            m_keyedMessages[msg.Id] = msg;
        }
        else if (!string.IsNullOrEmpty(msg.Text))
        {
            if (m_unkeyedMessages.Count >= 64)
                m_unkeyedMessages.RemoveAt(0);
            m_unkeyedMessages.Add(msg);
        }
    }

    public void AddOrUpdateMessage(
        int id,
        int type,
        int colorRange,
        string text,
        string fontName,
        double x,
        double y,
        int hudWidth,
        int hudHeight,
        int holdTics,
        int fadeInTics,
        int fadeOutTics,
        float baseAlpha,
        double typeTimePerCharSec = 0.0,
        int clipX = 0,
        int clipY = 0,
        int clipW = 0,
        int clipH = 0,
        int wrapWidth = 0,
        bool statusBar = false,
        string? colorString = null)
    {
        double typeTicsPerChar = 0.0;
        int typeTotalTics = 0;
        if ((type & 0xFF) == HudMsgTypeOn)
        {
            typeTicsPerChar = Math.Max(0.25, typeTimePerCharSec * Constants.TicksPerSecond);
            int visibleChars = CountVisibleCharacters(text);
            typeTotalTics = Math.Max(1, (int)Math.Ceiling(visibleChars * typeTicsPerChar));
        }

        if (!string.IsNullOrEmpty(text))
            RecordLastMessage(text, fontName);

        if (id != 0)
        {
            if (string.IsNullOrEmpty(text))
            {
                m_keyedMessages.Remove(id);
                return;
            }

            if (m_keyedMessages.TryGetValue(id, out var existing))
            {
                bool contentChanged = existing.ColorRange != colorRange ||
                                      existing.WrapWidth != wrapWidth ||
                                      !string.Equals(existing.ColorString, colorString, StringComparison.Ordinal) ||
                                      !string.Equals(existing.Text, text, StringComparison.Ordinal) ||
                                      !string.Equals(existing.FontName, fontName, StringComparison.Ordinal);
                existing.Type = type;
                existing.ColorRange = colorRange;
                existing.WrapWidth = wrapWidth;
                existing.StatusBar = statusBar;
                existing.ColorString = colorString;
                if (contentChanged)
                {
                    existing.Text = text;
                    existing.FontName = fontName;
                    existing.CachedLines = null;
                }
                existing.X = x;
                existing.Y = y;
                existing.HudWidth = hudWidth;
                existing.HudHeight = hudHeight;
                existing.HoldTics = holdTics;
                existing.FadeInTics = fadeInTics;
                existing.FadeOutTics = fadeOutTics;
                existing.TypeTicsPerChar = typeTicsPerChar;
                existing.TypeTotalTics = typeTotalTics;
                existing.ElapsedTics = 0;
                existing.BaseAlpha = baseAlpha;
                existing.ClipX = clipX;
                existing.ClipY = clipY;
                existing.ClipW = clipW;
                existing.ClipH = clipH;
                return;
            }

            m_keyedMessages[id] = new AcsHudMessage
            {
                Id = id,
                Type = type,
                ColorRange = colorRange,
                Text = text,
                FontName = fontName,
                X = x,
                Y = y,
                HudWidth = hudWidth,
                HudHeight = hudHeight,
                HoldTics = holdTics,
                FadeInTics = fadeInTics,
                FadeOutTics = fadeOutTics,
                TypeTicsPerChar = typeTicsPerChar,
                TypeTotalTics = typeTotalTics,
                BaseAlpha = baseAlpha,
                ClipX = clipX,
                ClipY = clipY,
                ClipW = clipW,
                ClipH = clipH,
                WrapWidth = wrapWidth,
                StatusBar = statusBar,
                ColorString = colorString
            };
        }
        else if (!string.IsNullOrEmpty(text))
        {
            if (m_unkeyedMessages.Count >= 64)
                m_unkeyedMessages.RemoveAt(0);
            m_unkeyedMessages.Add(new AcsHudMessage
            {
                Id = 0,
                Type = type,
                ColorRange = colorRange,
                Text = text,
                FontName = fontName,
                X = x,
                Y = y,
                HudWidth = hudWidth,
                HudHeight = hudHeight,
                HoldTics = holdTics,
                FadeInTics = fadeInTics,
                FadeOutTics = fadeOutTics,
                TypeTicsPerChar = typeTicsPerChar,
                TypeTotalTics = typeTotalTics,
                BaseAlpha = baseAlpha,
                ClipX = clipX,
                ClipY = clipY,
                ClipW = clipW,
                ClipH = clipH,
                WrapWidth = wrapWidth,
                StatusBar = statusBar,
                ColorString = colorString
            });
        }
    }

    private void RecordLastMessage(string text, string? fontName)
    {
        LastMessageSequence++;
        LastMessageText = text;
        LastMessageFont = fontName ?? string.Empty;
    }

    public static string ParseLeadingColorAndStripCodes(string text, out Color? leadingColor)
    {
        leadingColor = null;
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\0')
                break;
            if (ch == '\x1c' && i + 1 < text.Length)
            {
                i = ConsumeColorCode(text, i + 1, ref leadingColor);
                continue;
            }
            if (ch == '\\' && i + 2 < text.Length && (text[i + 1] == 'c' || text[i + 1] == 'C'))
            {
                i = ConsumeColorCode(text, i + 2, ref leadingColor);
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string StripColorCodes(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        bool prevSpace = true;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\0')
                break;
            if (ch == '\x1c' && i + 1 < text.Length)
            {
                Color? dummy = null;
                i = ConsumeColorCode(text, i + 1, ref dummy);
                continue;
            }
            if (ch == '\\' && i + 2 < text.Length && (text[i + 1] == 'c' || text[i + 1] == 'C'))
            {
                Color? dummy = null;
                i = ConsumeColorCode(text, i + 2, ref dummy);
                continue;
            }
            if (ch == '\r' || ch == '\n' || ch == '\t' || ch == ' ')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            sb.Append(ch);
            prevSpace = false;
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }

    private static int CountVisibleCharacters(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r' || ch == '\n')
                continue;
            if (ch == '\x1c' && i + 1 < text.Length)
            {
                Color? dummy = null;
                i = ConsumeColorCode(text, i + 1, ref dummy);
                continue;
            }
            if (ch == '\\' && i + 2 < text.Length && (text[i + 1] == 'c' || text[i + 1] == 'C'))
            {
                Color? dummy = null;
                i = ConsumeColorCode(text, i + 2, ref dummy);
                continue;
            }
            count++;
        }
        return Math.Max(1, count);
    }

    public void ShowCenterPrint(string text, string fontName = "", double holdSeconds = 3.0, double fadeOutSeconds = 0.5)
    {
        if (string.IsNullOrEmpty(text))
        {
            m_keyedMessages.Remove(CenterPrintMessageId);
            return;
        }

        int holdTics = holdSeconds <= 0 ? 105 : Math.Max(1, (int)Math.Round(holdSeconds * Constants.TicksPerSecond));
        int fadeOutTics = fadeOutSeconds <= 0 ? 0 : Math.Max(1, (int)Math.Round(fadeOutSeconds * Constants.TicksPerSecond));

        AddOrUpdateMessage(new AcsHudMessage
        {
            Id = CenterPrintMessageId,
            Type = HudMsgFadeOut,
            ColorRange = 11, // CR_UNTRANSLATED
            Text = text,
            FontName = fontName,
            X = 0.5,
            Y = 0.375,
            HudWidth = 0,
            HudHeight = 0,
            HoldTics = holdTics,
            FadeInTics = 0,
            FadeOutTics = fadeOutTics,
            BaseAlpha = 1.0f
        });
    }

    public static bool HasZDoomFormatting(string text) =>
        !string.IsNullOrEmpty(text) && HasZDoomFormatting(text.AsSpan());

    public static bool HasZDoomFormatting(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\0')
                break;
            if (c == '\x1c' || c == '\n')
                return true;
            if (c == '\\' && i + 2 < text.Length && (text[i + 1] == 'c' || text[i + 1] == 'C'))
                return true;
        }
        return false;
    }

    public void Tick()
    {
        if (m_fade != null)
        {
            m_fade.ElapsedTics++;
            if (m_fade.ElapsedTics >= m_fade.DurationTics && m_fade.EndAlpha <= 0.001f)
                m_fade = null;
        }

        if (m_keyedMessages.Count > 0)
        {
            m_expiredKeys.Clear();
            foreach (var kv in m_keyedMessages)
            {
                kv.Value.ElapsedTics++;
                if (IsExpired(kv.Value))
                    m_expiredKeys.Add(kv.Key);
            }
            foreach (int key in m_expiredKeys)
                m_keyedMessages.Remove(key);
        }

        for (int i = m_unkeyedMessages.Count - 1; i >= 0; i--)
        {
            var m = m_unkeyedMessages[i];
            m.ElapsedTics++;
            if (IsExpired(m))
                m_unkeyedMessages.RemoveAt(i);
        }
    }

    private static bool IsExpired(AcsHudMessage m)
    {
        int baseType = m.Type & 0xFF;
        // HoldTics <= 0 in ZDoom means hold forever until overwritten or cleared by ID.
        if (m.HoldTics <= 0 && baseType == HudMsgPlain)
            return false;

        int leadTics = baseType == HudMsgTypeOn
            ? Math.Max(1, m.TypeTotalTics)
            : (baseType == HudMsgFadeInOut ? Math.Max(0, m.FadeInTics) : 0);
        int total = leadTics + Math.Max(1, m.HoldTics) + Math.Max(0, m.FadeOutTics);
        return m.ElapsedTics > total;
    }

    public void Render(
        IHudRenderContext hud,
        double hudScale = 0,
        bool fullAutomap = false,
        bool overlayAutomap = false,
        double overlayScaleMultiplier = 1.0,
        int statusBarTop = -1,
        HudOccupiedRegions? occupiedRegions = null)
    {
        int screenW = hud.Dimension.Width;
        int screenH = hud.Dimension.Height;
        int viewBottom = (statusBarTop > 0 && statusBarTop < screenH) ? statusBarTop : screenH;
        if (occupiedRegions is { } regions && regions.BottomBarTop > 0 && regions.BottomBarTop < viewBottom)
            viewBottom = regions.BottomBarTop;

        double effectiveScale = hudScale > 0.01
            ? Math.Clamp(hudScale, 0.5, 10.0)
            : HudView.CalculateAutoScale(screenW, screenH);
        SetScreenSize(screenW, screenH, effectiveScale);
        double unscaledOverlayScale = ResolveUnscaledOverlayScale(screenW, screenH, effectiveScale, overlayScaleMultiplier, viewBottom);

        if (m_fade != null)
        {
            float t = m_fade.DurationTics > 0 ? Math.Clamp(m_fade.ElapsedTics / (float)m_fade.DurationTics, 0f, 1f) : 1f;
            float alpha = m_fade.StartAlpha + (m_fade.EndAlpha - m_fade.StartAlpha) * t;
            if (alpha > 0.005f)
            {
                byte r = (byte)Math.Clamp((int)Math.Round(m_fade.R + (m_fade.EndR - m_fade.R) * t), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(m_fade.G + (m_fade.EndG - m_fade.G) * t), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(m_fade.B + (m_fade.EndB - m_fade.B) * t), 0, 255);
                hud.FillBox((0, 0, hud.Width, hud.Height), new Color(255, r, g, b), alpha: alpha);
            }
        }

        LastDockedTopLeftBottomY = 0;

        if (m_keyedMessages.Count == 0 && m_unkeyedMessages.Count == 0)
            return;

        int topLeftShiftY = 0;
        int topCenterShiftY = 0;
        int topRightShiftY = 0;
        if (occupiedRegions is { CompactTopEdge: true })
        {
            ComputeTopEdgeDocking(
                hud, unscaledOverlayScale, fullAutomap, overlayAutomap, screenW, viewBottom,
                out topLeftShiftY, out topCenterShiftY, out topRightShiftY, out int dockedTopLeftBottomY);
            LastDockedTopLeftBottomY = dockedTopLeftBottomY;
        }

        int bottomLeftLiftY = 0;
        int bottomRightLiftY = 0;
        double blThresholdY = 1.0;
        double brThresholdY = 1.0;
        if (occupiedRegions is { } occ && viewBottom == screenH &&
            (HudOccupiedRegions.HasBounds(occ.BottomLeft) || HudOccupiedRegions.HasBounds(occ.BottomRight)))
        {
            ComputeCornerLifts(
                hud, occ, unscaledOverlayScale, fullAutomap, overlayAutomap, screenW, screenH,
                out bottomLeftLiftY, out bottomRightLiftY, out blThresholdY, out brThresholdY);
        }

        // ZDoom draws higher HudMessage IDs behind lower IDs (e.g., HUDGL id=112 behind M_DOOM id=111)
        m_sortedKeyed.Clear();
        foreach (var msg in m_keyedMessages.Values)
            m_sortedKeyed.Add(msg);
        if (m_sortedKeyed.Count > 1)
            m_sortedKeyed.Sort(static (a, b) => b.Id.CompareTo(a.Id));
        for (int i = 0; i < m_sortedKeyed.Count; i++)
        {
            var msg = m_sortedKeyed[i];
            int liftY = GetMessageVerticalShift(
                msg, topLeftShiftY, topCenterShiftY, topRightShiftY,
                bottomLeftLiftY, bottomRightLiftY, blThresholdY, brThresholdY);
            RenderMessage(hud, msg, unscaledOverlayScale, fullAutomap, overlayAutomap, viewBottom, liftY);
        }

        for (int i = 0; i < m_unkeyedMessages.Count; i++)
        {
            var msg = m_unkeyedMessages[i];
            int liftY = GetMessageVerticalShift(
                msg, topLeftShiftY, topCenterShiftY, topRightShiftY,
                bottomLeftLiftY, bottomRightLiftY, blThresholdY, brThresholdY);
            RenderMessage(hud, msg, unscaledOverlayScale, fullAutomap, overlayAutomap, viewBottom, liftY);
        }
    }

    /// <summary>
    /// Returns true if any active, visible ACS HudMessage occupies the upper-right HUD region,
    /// allowing engine top-right stats to switch to a compact layout that stays clear of mod HUDs.
    /// </summary>
    public bool HasUpperRightContent(bool fullAutomap = false, bool overlayAutomap = false)
    {
        foreach (var msg in m_keyedMessages.Values)
        {
            if (IsUpperRightMessage(msg, fullAutomap, overlayAutomap))
                return true;
        }

        for (int i = 0; i < m_unkeyedMessages.Count; i++)
        {
            if (IsUpperRightMessage(m_unkeyedMessages[i], fullAutomap, overlayAutomap))
                return true;
        }

        return false;
    }

    private static bool IsVisibleInCurrentView(AcsHudMessage msg, bool fullAutomap, bool overlayAutomap)
    {
        uint uType = unchecked((uint)msg.Type);
        if (!fullAutomap && (uType & HudMsgNotWith3DViewFlag) != 0)
            return false;
        if (fullAutomap && (uType & HudMsgNotWithFullMapFlag) != 0)
            return false;
        if (overlayAutomap && (uType & HudMsgNotWithOverlayMapFlag) != 0)
            return false;
        return true;
    }

    private static bool IsUpperRightMessage(AcsHudMessage msg, bool fullAutomap, bool overlayAutomap)
    {
        if (string.IsNullOrEmpty(msg.Text) || !IsVisibleInCurrentView(msg, fullAutomap, overlayAutomap))
            return false;
        if (ComputeAlpha(msg) <= 0.05f)
            return false;

        double nx, ny;
        if (msg.HudWidth > 0 && msg.HudHeight > 0)
        {
            DecodeHudCoord(msg.X, out double cx, out _);
            DecodeHudCoord(msg.Y, out double cy, out _);
            nx = cx / msg.HudWidth;
            ny = cy / msg.HudHeight;
        }
        else
        {
            nx = Math.Abs(msg.X);
            ny = Math.Abs(msg.Y);
        }

        return nx >= 0.55 && nx <= 1.05 && ny >= 0.02 && ny <= 0.28;
    }

    private static int GetMessageVerticalShift(
        AcsHudMessage msg,
        int topLeftShiftY,
        int topCenterShiftY,
        int topRightShiftY,
        int bottomLeftLiftY,
        int bottomRightLiftY,
        double blThresholdY,
        double brThresholdY)
    {
        if (msg.HudWidth > 0 && msg.HudHeight > 0)
            return 0;

        double nx = Math.Abs(msg.X);
        double ny = Math.Abs(msg.Y);

        if ((msg.Type & 0xFF) != HudMsgTypeOn)
        {
            if (topLeftShiftY > 0 && nx <= 0.35 && ny >= 0.02 && ny <= 0.28)
                return topLeftShiftY;
            if (topCenterShiftY > 0 && nx > 0.35 && nx < 0.65 && ny >= 0.02 && ny <= 0.15)
                return topCenterShiftY;
            if (topRightShiftY > 0 && nx >= 0.65 && ny >= 0.02 && ny <= 0.28)
                return topRightShiftY;
        }

        if (bottomLeftLiftY > 0 && nx <= 0.35 && ny >= blThresholdY)
            return bottomLeftLiftY;
        if (bottomRightLiftY > 0 && nx >= 0.65 && ny >= brThresholdY)
            return bottomRightLiftY;
        return 0;
    }

    private void ComputeTopEdgeDocking(
        IHudRenderContext hud,
        double unscaledOverlayScale,
        bool fullAutomap,
        bool overlayAutomap,
        int screenW,
        int viewH,
        out int topLeftShiftY,
        out int topCenterShiftY,
        out int topRightShiftY,
        out int dockedTopLeftBottomY)
    {
        double minLeftY = double.MaxValue, minLeftNy = double.MaxValue, maxLeftY1 = 0;
        double minCenterY = double.MaxValue, minCenterNy = double.MaxValue;
        double minRightY = double.MaxValue, minRightNy = double.MaxValue;

        foreach (var msg in m_keyedMessages.Values)
            AccumulateTopCluster(hud, msg, unscaledOverlayScale, fullAutomap, overlayAutomap, screenW, viewH,
                ref minLeftY, ref minLeftNy, ref maxLeftY1, ref minCenterY, ref minCenterNy, ref minRightY, ref minRightNy);

        for (int i = 0; i < m_unkeyedMessages.Count; i++)
            AccumulateTopCluster(hud, m_unkeyedMessages[i], unscaledOverlayScale, fullAutomap, overlayAutomap, screenW, viewH,
                ref minLeftY, ref minLeftNy, ref maxLeftY1, ref minCenterY, ref minCenterNy, ref minRightY, ref minRightNy);

        int topTargetY = Math.Max(6, (int)Math.Round(6.0 * unscaledOverlayScale));
        int maxTopShift = (int)(viewH * 0.16);

        topLeftShiftY = (minLeftNy <= 0.18 && minLeftY > topTargetY && minLeftY < double.MaxValue)
            ? Math.Clamp((int)Math.Floor(minLeftY - topTargetY), 0, maxTopShift)
            : 0;
        topCenterShiftY = (minCenterNy <= 0.15 && minCenterY > topTargetY && minCenterY < double.MaxValue)
            ? Math.Clamp((int)Math.Floor(minCenterY - topTargetY), 0, maxTopShift)
            : 0;
        topRightShiftY = (minRightNy <= 0.18 && minRightY > topTargetY && minRightY < double.MaxValue)
            ? Math.Clamp((int)Math.Floor(minRightY - topTargetY), 0, maxTopShift)
            : 0;

        dockedTopLeftBottomY = topLeftShiftY > 0
            ? Math.Max(0, (int)Math.Ceiling(maxLeftY1 - topLeftShiftY))
            : 0;
    }

    private void AccumulateTopCluster(
        IHudRenderContext hud,
        AcsHudMessage msg,
        double hudScale,
        bool fullAutomap,
        bool overlayAutomap,
        int screenW,
        int viewH,
        ref double minLeftY,
        ref double minLeftNy,
        ref double maxLeftY1,
        ref double minCenterY,
        ref double minCenterNy,
        ref double minRightY,
        ref double minRightNy)
    {
        if ((msg.HudWidth > 0 && msg.HudHeight > 0) || string.IsNullOrEmpty(msg.Text))
            return;
        if ((msg.Type & 0xFF) == HudMsgTypeOn)
            return;
        if (!IsVisibleInCurrentView(msg, fullAutomap, overlayAutomap) || ComputeAlpha(msg) <= 0.05f)
            return;

        double nx = Math.Abs(msg.X);
        double ny = Math.Abs(msg.Y);
        if (ny < 0.02 || ny > 0.28)
            return;

        bool isLeft = nx <= 0.35;
        bool isCenter = nx > 0.35 && nx < 0.65 && ny <= 0.15;
        bool isRight = nx >= 0.65;
        if (!isLeft && !isCenter && !isRight)
            return;

        if (!TryMeasureUnscaledMessageBox(hud, msg, hudScale, screenW, viewH, out double x0, out double y0, out double x1, out double y1))
            return;

        if (x1 - x0 > screenW * 0.45 || y1 - y0 > viewH * 0.35)
            return;

        if (isLeft)
        {
            if (y0 < minLeftY) minLeftY = y0;
            if (ny < minLeftNy) minLeftNy = ny;
            if (y1 > maxLeftY1) maxLeftY1 = y1;
        }
        else if (isCenter)
        {
            if (y0 < minCenterY) minCenterY = y0;
            if (ny < minCenterNy) minCenterNy = ny;
        }
        else if (isRight)
        {
            if (y0 < minRightY) minRightY = y0;
            if (ny < minRightNy) minRightNy = ny;
        }
    }

    private void ComputeCornerLifts(
        IHudRenderContext hud,
        in HudOccupiedRegions occ,
        double unscaledOverlayScale,
        bool fullAutomap,
        bool overlayAutomap,
        int screenW,
        int screenH,
        out int bottomLeftLiftY,
        out int bottomRightLiftY,
        out double blThresholdY,
        out double brThresholdY)
    {
        bottomLeftLiftY = 0;
        bottomRightLiftY = 0;
        bool hasBL = HudOccupiedRegions.HasBounds(occ.BottomLeft);
        bool hasBR = HudOccupiedRegions.HasBounds(occ.BottomRight);
        blThresholdY = hasBL ? Math.Min(0.75, occ.BottomLeft.Top / (double)screenH - 0.12) : 1.0;
        brThresholdY = hasBR ? Math.Min(0.75, occ.BottomRight.Top / (double)screenH - 0.12) : 1.0;

        int margin = Math.Max(4, (int)Math.Round(3.0 * unscaledOverlayScale));
        int maxLift = (int)(screenH * 0.22);

        foreach (var msg in m_keyedMessages.Values)
            AccumulateCornerLift(hud, msg, occ, hasBL, hasBR, blThresholdY, brThresholdY, unscaledOverlayScale, fullAutomap, overlayAutomap, screenW, screenH, margin, ref bottomLeftLiftY, ref bottomRightLiftY);

        for (int i = 0; i < m_unkeyedMessages.Count; i++)
            AccumulateCornerLift(hud, m_unkeyedMessages[i], occ, hasBL, hasBR, blThresholdY, brThresholdY, unscaledOverlayScale, fullAutomap, overlayAutomap, screenW, screenH, margin, ref bottomLeftLiftY, ref bottomRightLiftY);

        bottomLeftLiftY = Math.Clamp(bottomLeftLiftY, 0, maxLift);
        bottomRightLiftY = Math.Clamp(bottomRightLiftY, 0, maxLift);
    }

    private void AccumulateCornerLift(
        IHudRenderContext hud,
        AcsHudMessage msg,
        in HudOccupiedRegions occ,
        bool hasBL,
        bool hasBR,
        double blThresholdY,
        double brThresholdY,
        double hudScale,
        bool fullAutomap,
        bool overlayAutomap,
        int screenW,
        int screenH,
        int margin,
        ref int bottomLeftLiftY,
        ref int bottomRightLiftY)
    {
        if ((msg.HudWidth > 0 && msg.HudHeight > 0) || string.IsNullOrEmpty(msg.Text))
            return;
        if (!IsVisibleInCurrentView(msg, fullAutomap, overlayAutomap) || ComputeAlpha(msg) <= 0.005f)
            return;

        double nx = Math.Abs(msg.X);
        double ny = Math.Abs(msg.Y);
        bool checkBL = hasBL && nx <= 0.35 && ny >= blThresholdY;
        bool checkBR = hasBR && nx >= 0.65 && ny >= brThresholdY;
        if (!checkBL && !checkBR)
            return;

        if (!TryMeasureUnscaledMessageBox(hud, msg, hudScale, screenW, screenH, out double x0, out double y0, out double x1, out double y1))
            return;

        if (x1 - x0 > screenW * 0.45 || y1 - y0 > screenH * 0.35)
            return;

        if (checkBL && x1 > occ.BottomLeft.Left - margin && x0 < occ.BottomLeft.Right + margin && y1 > occ.BottomLeft.Top - margin)
        {
            int needed = (int)Math.Ceiling(y1 - (occ.BottomLeft.Top - margin));
            if (needed > bottomLeftLiftY)
                bottomLeftLiftY = needed;
        }

        if (checkBR && x1 > occ.BottomRight.Left - margin && x0 < occ.BottomRight.Right + margin && y1 > occ.BottomRight.Top - margin)
        {
            int needed = (int)Math.Ceiling(y1 - (occ.BottomRight.Top - margin));
            if (needed > bottomRightLiftY)
                bottomRightLiftY = needed;
        }
    }

    private bool TryMeasureUnscaledMessageBox(
        IHudRenderContext hud,
        AcsHudMessage msg,
        double hudScale,
        int screenW,
        int viewH,
        out double x0,
        out double y0,
        out double x1,
        out double y1)
    {
        x0 = y0 = x1 = y1 = 0;

        if (TryResolveFontDefGlyph(hud, msg.FontName, msg.Text, out string glyphPatch, out _) &&
            TryGetHudImage(hud, glyphPatch, out var glyphHandle, out _))
        {
            if (glyphHandle.Dimension.Width >= 320 && glyphHandle.Dimension.Height >= 200)
                return false;
            double drawW = Math.Max(1, glyphHandle.Dimension.Width * hudScale);
            double drawH = Math.Max(1, glyphHandle.Dimension.Height * hudScale);
            x0 = msg.X < 0 ? (-msg.X) * screenW : Math.Clamp(msg.X, 0.0, 1.0) * Math.Max(0.0, screenW - drawW);
            y0 = msg.Y < 0 ? (-msg.Y) * viewH : Math.Clamp(msg.Y, 0.0, 1.0) * Math.Max(0.0, viewH - drawH);
            x1 = x0 + drawW;
            y1 = y0 + drawH;
            return true;
        }

        bool isSingleImageGlyph = (msg.Text == "A" || msg.Text == "a") &&
                                  !string.IsNullOrEmpty(msg.FontName) &&
                                  !IsStandardFontName(msg.FontName) &&
                                  hud.ArchiveCollection.GetFont(msg.FontName) == null;
        if (isSingleImageGlyph && TryGetHudImage(hud, msg.FontName, out var texHandle, out _))
        {
            if (texHandle.Dimension.Width >= 320 && texHandle.Dimension.Height >= 200)
                return false;
            double drawW = Math.Max(1, texHandle.Dimension.Width * hudScale);
            double drawH = Math.Max(1, texHandle.Dimension.Height * hudScale);
            x0 = msg.X < 0 ? (-msg.X) * screenW : Math.Clamp(msg.X, 0.0, 1.0) * Math.Max(0.0, screenW - drawW);
            y0 = msg.Y < 0 ? (-msg.Y) * viewH : Math.Clamp(msg.Y, 0.0, 1.0) * Math.Max(0.0, viewH - drawH);
            x1 = x0 + drawW;
            y1 = y0 + drawH;
            return true;
        }

        ResolveFontMetrics(hud, msg.FontName, out string font, out double fontBaseHeight, out bool isMonoFont, out double monoBaseWidth);
        var parsedLines = GetOrBuildCachedLines(msg, isMonoFont);
        if (parsedLines.Count == 0 || !msg.CachedHasAnyText)
            return false;

        int fontSize;
        int lineStep;
        int monoCellW = 0;
        if (isMonoFont)
        {
            double monoScale = parsedLines.Count > 12
                ? Math.Min(hudScale, Math.Max(0.75, viewH / 380.0))
                : Math.Max(0.75, hudScale);
            fontSize = Math.Max(7, (int)Math.Round(fontBaseHeight * monoScale));
            lineStep = Math.Max(fontSize + 1, (int)Math.Round((fontBaseHeight + 0.5) * monoScale));
            monoCellW = Math.Max(5, (int)Math.Round(monoBaseWidth * monoScale));
        }
        else
        {
            fontSize = Math.Max(8, (int)Math.Round(fontBaseHeight * hudScale));
            lineStep = Math.Max(fontSize + (int)Math.Round(2 * Math.Max(1.0, hudScale * 0.5)), 10);
        }

        int blockWidth = 0;
        for (int i = 0; i < parsedLines.Count; i++)
        {
            int lw = 0;
            var runs = parsedLines[i].Runs;
            for (int r = 0; r < runs.Count; r++)
            {
                string t = runs[r].Text;
                lw += isMonoFont ? t.Length * monoCellW : hud.MeasureText(t, font, fontSize).Width;
            }
            if (lw > blockWidth)
                blockWidth = lw;
        }

        double totalH = parsedLines.Count * lineStep;
        double blockX = msg.X < 0
            ? (-msg.X) * screenW
            : Math.Clamp(msg.X, 0.0, 1.0) * Math.Max(0.0, screenW - blockWidth);
        if (!isMonoFont)
            blockX = Math.Clamp(blockX, 2, Math.Max(2, screenW - blockWidth - 2));
        double startY = msg.Y < 0
            ? (-msg.Y) * viewH
            : Math.Clamp(msg.Y, 0.0, 1.0) * Math.Max(0.0, viewH - totalH);

        x0 = blockX;
        y0 = startY;
        x1 = blockX + blockWidth;
        y1 = startY + totalH;
        return true;
    }

    private void RenderMessage(IHudRenderContext hud, AcsHudMessage msg, double hudScale, bool fullAutomap, bool overlayAutomap, int viewBottom, int liftY = 0)
    {
        if (!IsVisibleInCurrentView(msg, fullAutomap, overlayAutomap))
            return;

        float alpha = ComputeAlpha(msg);
        if (alpha <= 0.005f)
            return;

        // Resolve single-character FONTDEFS glyph-to-patch mappings (e.g. custom HUD bars/icons)
        if (TryResolveFontDefGlyph(hud, msg.FontName, msg.Text, out string glyphPatch, out int fontLineHeight) &&
            TryGetHudImage(hud, glyphPatch, out var glyphHandle, out var glyphNs))
        {
            RenderImageMessage(hud, msg, glyphPatch, glyphNs, glyphHandle.Dimension.Width, glyphHandle.Dimension.Height, alpha, hudScale, fontLineHeight, viewBottom, liftY);
            return;
        }

        // ZDoom image-via-SetFont idiom: SetFont("M_DOOM"); HudMessage(s:"A"; ...)
        bool isSingleImageGlyph = (msg.Text == "A" || msg.Text == "a") &&
                                  !string.IsNullOrEmpty(msg.FontName) &&
                                  !IsStandardFontName(msg.FontName) &&
                                  hud.ArchiveCollection.GetFont(msg.FontName) == null;

        if (isSingleImageGlyph && TryGetHudImage(hud, msg.FontName, out var texHandle, out var texNs))
        {
            RenderImageMessage(hud, msg, msg.FontName, texNs, texHandle.Dimension.Width, texHandle.Dimension.Height, alpha, hudScale, 0, viewBottom, liftY);
            return;
        }

        RenderTextMessage(hud, msg, alpha, hudScale, viewBottom, liftY);
    }

    internal static bool TryGetHudImage(
        IHudRenderContext hud,
        string name,
        [NotNullWhen(true)] out Helion.Render.Common.Textures.IRenderableTextureHandle? handle,
        out Helion.Resources.ResourceNamespace matchedNamespace)
    {
        if (hud.Textures.TryGet(name, out handle, Helion.Resources.ResourceNamespace.Graphics))
        {
            matchedNamespace = Helion.Resources.ResourceNamespace.Graphics;
            return true;
        }

        if (hud.Textures.TryGet(name, out handle, Helion.Resources.ResourceNamespace.Undefined))
        {
            matchedNamespace = Helion.Resources.ResourceNamespace.Undefined;
            return true;
        }

        matchedNamespace = Helion.Resources.ResourceNamespace.Undefined;
        return false;
    }

    private bool TryResolveFontDefGlyph(IHudRenderContext hud, string fontName, string text, out string patchName, out int fontLineHeight)
    {
        patchName = string.Empty;
        fontLineHeight = 0;
        if (text.Length != 1 || string.IsNullOrEmpty(fontName) || IsStandardFontName(fontName))
            return false;

        var fontDef = hud.ArchiveCollection.Definitions.Fonts.Get(fontName);
        if (fontDef != null && fontDef.CharDefinitions.TryGetValue(text[0], out var charDef) &&
            !string.IsNullOrEmpty(charDef.ImageName))
        {
            patchName = charDef.ImageName;
            fontLineHeight = ResolveFontDefLineHeight(hud, fontName, fontDef);
            return true;
        }

        return false;
    }

    private int ResolveFontDefLineHeight(IHudRenderContext hud, string fontName, Helion.Resources.Definitions.Fonts.Definition.FontDefinition fontDef)
    {
        if (m_fontDefLineHeightCache.TryGetValue(fontName, out int cached))
            return cached;

        // ZDoom DHUDMessage aligns single-line glyph text using FFont::GetHeight() (the max height
        // across all glyphs in the FONTDEFS font), then draws the glyph from the top of that line box.
        int maxHeight = fontDef.FixedHeight ?? 0;
        if (maxHeight <= 0)
        {
            foreach (var cd in fontDef.CharDefinitions.Values)
            {
                if (!string.IsNullOrEmpty(cd.ImageName) &&
                    TryGetHudImage(hud, cd.ImageName, out var handle, out _) &&
                    handle.Dimension.Height > maxHeight)
                {
                    maxHeight = handle.Dimension.Height;
                }
            }
        }

        m_fontDefLineHeightCache[fontName] = maxHeight;
        return maxHeight;
    }

    private static void RenderImageMessage(IHudRenderContext hud, AcsHudMessage msg, string imageName, Helion.Resources.ResourceNamespace resourceNamespace, int imgW, int imgH, float alpha, double hudScale, int alignHeight = 0, int viewBottom = -1, int liftY = 0)
    {
        double screenW = hud.Dimension.Width;
        double screenH = hud.Dimension.Height;
        double viewH = (viewBottom > 0 && viewBottom < screenH) ? viewBottom : screenH;

        double px, py;

        Color? imageTint = (msg.ColorRange >= 0 && msg.ColorRange != 11 && msg.ColorRange != 9)
            ? MapColorRange(msg.ColorRange)
            : (Color?)null;

        if (msg.HudWidth > 0 && msg.HudHeight > 0)
        {
            // ZDoom SetHudSize(w, h, statusbar): statusbar=true covers full screen height; statusbar=false
            // fits above the classic status bar when one is active.
            double targetH = msg.StatusBar ? screenH : viewH;
            double scaleX = screenW / msg.HudWidth;
            double scaleY = targetH / msg.HudHeight;
            double uniformScale = Math.Min(scaleX, scaleY);
            double ofsX = (screenW - msg.HudWidth * uniformScale) * 0.5;
            double ofsY = (targetH - msg.HudHeight * uniformScale) * 0.5;

            DecodeHudCoord(msg.X, out double coordX, out int alignX);
            DecodeHudCoord(msg.Y, out double coordY, out int alignY);

            double drawW = Math.Max(1, imgW * uniformScale);
            double drawH = Math.Max(1, imgH * uniformScale);
            double alignH = Math.Max(drawH, alignHeight * uniformScale);

            px = ofsX + coordX * uniformScale;
            py = ofsY + coordY * uniformScale;
            if (alignX == 0) px -= drawW * 0.5;
            else if (alignX == 2) px -= drawW;
            if (alignY == 0) py -= alignH * 0.5;
            else if (alignY == 2) py -= alignH;

            int x0 = (int)Math.Floor(px + 0.5);
            int y0 = (int)Math.Floor(py + 0.5);
            int x1 = (int)Math.Floor(px + drawW + 0.5);
            int y1 = (int)Math.Floor(py + drawH + 0.5);
            Helion.Graphics.Geometry.ImageBox2I? crop = null;
            if (msg.ClipW > 0 && msg.ClipH > 0)
            {
                int cx0 = (int)Math.Round(ofsX + msg.ClipX * uniformScale);
                int cy0 = (int)Math.Round(ofsY + msg.ClipY * uniformScale);
                int cx1 = (int)Math.Round(ofsX + (msg.ClipX + msg.ClipW) * uniformScale);
                int cy1 = (int)Math.Round(ofsY + (msg.ClipY + msg.ClipH) * uniformScale);
                int ix0 = Math.Max(x0, cx0);
                int iy0 = Math.Max(y0, cy0);
                int ix1 = Math.Min(x1, cx1);
                int iy1 = Math.Min(y1, cy1);
                if (ix1 <= ix0 || iy1 <= iy0)
                    return;
                if (ix0 != x0 || iy0 != y0 || ix1 != x1 || iy1 != y1)
                {
                    int srcX0 = (int)Math.Floor((ix0 - px) / drawW * imgW);
                    int srcY0 = (int)Math.Floor((iy0 - py) / drawH * imgH);
                    int srcX1 = (int)Math.Ceiling((ix1 - px) / drawW * imgW);
                    int srcY1 = (int)Math.Ceiling((iy1 - py) / drawH * imgH);
                    crop = new Helion.Graphics.Geometry.ImageBox2I(
                        Math.Clamp(srcX0, 0, imgW), Math.Clamp(srcY0, 0, imgH),
                        Math.Clamp(srcX1, 0, imgW), Math.Clamp(srcY1, 0, imgH));
                    x0 = ix0; y0 = iy0; x1 = ix1; y1 = iy1;
                }
            }

            hud.Image(imageName, new HudBox((x0, y0), (x1, y1)),
                resourceNamespace: resourceNamespace, color: imageTint, alpha: alpha, crop: crop);
        }
        else
        {
            // Fullscreen graphic overlays (320x200, 640x360, 800x600, 1280x720, 1920x1080 screen effects)
            if (imgW >= 320 && imgH >= 200)
            {
                hud.Image(imageName, new HudBox((0, 0), ((int)screenW, (int)screenH)),
                    resourceNamespace: resourceNamespace, color: imageTint, alpha: alpha);
                return;
            }

            double drawW = Math.Max(1, imgW * hudScale);
            double drawH = Math.Max(1, imgH * hudScale);

            // ZDoom DHUDMessage normalized screen positioning (maps Y over [0 .. viewH] above classic status bar):
            //   x >= 0: interpolates [0..1] across [0 .. screenW - drawW] (0 = left, 0.5 = center, 1 = right)
            //   x <  0: left-aligned at (-x) * screenW
            px = msg.X < 0
                ? (-msg.X) * screenW
                : Math.Clamp(msg.X, 0.0, 1.0) * Math.Max(0.0, screenW - drawW);
            py = msg.Y < 0
                ? (-msg.Y) * viewH
                : Math.Clamp(msg.Y, 0.0, 1.0) * Math.Max(0.0, viewH - drawH);
            if (liftY > 0)
                py = Math.Max(0.0, py - liftY);

            hud.Image(imageName, new HudBox(
                ((int)Math.Round(px), (int)Math.Round(py)),
                ((int)Math.Round(px + drawW), (int)Math.Round(py + drawH))),
                resourceNamespace: resourceNamespace, color: imageTint, alpha: alpha);
        }
    }

    public readonly record struct ColoredRun(string Text, Color Color);

    private static List<AcsHudMessage.CachedParsedLine> GetOrBuildCachedLines(AcsHudMessage msg, bool isMonoFont)
    {
        if (msg.CachedLines != null &&
            msg.CachedIsMonoFont == isMonoFont &&
            msg.CachedColorRange == msg.ColorRange &&
            msg.CachedWrapWidth == msg.WrapWidth &&
            string.Equals(msg.CachedColorString, msg.ColorString, StringComparison.Ordinal) &&
            ReferenceEquals(msg.CachedText, msg.Text) &&
            ReferenceEquals(msg.CachedFontName, msg.FontName))
        {
            return msg.CachedLines;
        }

        Color defaultColor = !string.IsNullOrEmpty(msg.ColorString)
            ? (MapNamedColor(msg.ColorString.AsSpan()) ?? MapColorRange(msg.ColorRange))
            : MapColorRange(msg.ColorRange);
        string rawText = msg.Text;
        if (isMonoFont && rawText.Contains('`'))
            rawText = rawText.Replace('`', ' ');
        if (msg.WrapWidth > 0)
            rawText = WordWrapPreserveColors(rawText, Math.Max(4, msg.WrapWidth / 7));

        var parsed = ParseColoredLines(rawText, defaultColor);
        var cached = new List<AcsHudMessage.CachedParsedLine>(parsed.Count);
        bool hasAnyText = false;
        for (int i = 0; i < parsed.Count; i++)
        {
            var srcRuns = parsed[i];
            var line = new AcsHudMessage.CachedParsedLine();
            for (int r = 0; r < srcRuns.Count; r++)
            {
                string t = srcRuns[r].Text;
                if (t.Length == 0)
                    continue;

                bool hasVis = !string.IsNullOrWhiteSpace(t);
                int lead = 0;
                string visible = t;
                if (isMonoFont)
                {
                    while (lead < t.Length && t[lead] == ' ')
                        lead++;
                    int trail = t.Length - 1;
                    while (trail >= lead && t[trail] == ' ')
                        trail--;
                    if (lead <= trail)
                    {
                        visible = (lead == 0 && trail == t.Length - 1) ? t : t[lead..(trail + 1)];
                        hasVis = true;
                    }
                    else
                    {
                        visible = string.Empty;
                        hasVis = false;
                    }
                }

                if (hasVis)
                {
                    line.HasVisible = true;
                    hasAnyText = true;
                }
                line.Runs.Add(new AcsHudMessage.CachedMonoRun(t, srcRuns[r].Color, lead, visible, hasVis));
            }
            cached.Add(line);
        }

        msg.CachedLines = cached;
        msg.CachedHasAnyText = hasAnyText;
        msg.CachedIsMonoFont = isMonoFont;
        msg.CachedText = msg.Text;
        msg.CachedFontName = msg.FontName;
        msg.CachedColorRange = msg.ColorRange;
        msg.CachedWrapWidth = msg.WrapWidth;
        msg.CachedColorString = msg.ColorString;
        return cached;
    }

    private static string WordWrapPreserveColors(string text, int maxCols)
    {
        if (string.IsNullOrEmpty(text) || maxCols <= 0)
            return text;
        var sb = new StringBuilder(text.Length + 16);
        int col = 0;
        int lastSpaceOut = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                sb.Append(c);
                col = 0;
                lastSpaceOut = -1;
                continue;
            }
            if (c == '\x1c' && i + 1 < text.Length)
            {
                Color? dummy = null;
                int end = ConsumeColorCode(text, i + 1, ref dummy);
                sb.Append(text, i, end - i + 1);
                i = end;
                continue;
            }
            if (c == '\\' && i + 2 < text.Length && (text[i + 1] == 'c' || text[i + 1] == 'C'))
            {
                Color? dummy = null;
                int end = ConsumeColorCode(text, i + 2, ref dummy);
                sb.Append(text, i, end - i + 1);
                i = end;
                continue;
            }
            if (c == ' ')
                lastSpaceOut = sb.Length;
            sb.Append(c);
            col++;
            if (col >= maxCols && lastSpaceOut >= 0)
            {
                sb[lastSpaceOut] = '\n';
                col = sb.Length - lastSpaceOut - 1;
                lastSpaceOut = -1;
            }
        }
        return sb.ToString();
    }

    private void RenderTextMessage(IHudRenderContext hud, AcsHudMessage msg, float alpha, double hudScale, int viewBottom = -1, int liftY = 0)
    {
        if (string.IsNullOrEmpty(msg.Text))
            return;

        ResolveFontMetrics(hud, msg.FontName, out string font, out double fontBaseHeight, out bool isMonoFont, out double monoBaseWidth);
        var parsedLines = GetOrBuildCachedLines(msg, isMonoFont);
        if (parsedLines.Count == 0 || !msg.CachedHasAnyText)
            return;

        // Type-on reveal support: TypeTicsPerChar is tics per character (ZDoom HUDMSG_TYPEON)
        int maxCharsRemaining = int.MaxValue;
        if ((msg.Type & 0xFF) == HudMsgTypeOn && msg.TypeTicsPerChar > 0)
            maxCharsRemaining = Math.Max(1, (int)(msg.ElapsedTics / msg.TypeTicsPerChar) + 1);

        double screenW = hud.Dimension.Width;
        double screenH = hud.Dimension.Height;
        double viewH = (viewBottom > 0 && viewBottom < screenH) ? viewBottom : screenH;
        int fontSize;
        int lineStep;
        int monoCellW = 0;
        double baseX, baseY;
        int alignX = 0, alignY = 0;
        bool useHudSize = msg.HudWidth > 0 && msg.HudHeight > 0;
        double targetH = (useHudSize && msg.StatusBar) ? screenH : viewH;

        if (useHudSize)
        {
            double uniformScale = Math.Min(screenW / msg.HudWidth, targetH / msg.HudHeight);
            double ofsX = (screenW - msg.HudWidth * uniformScale) * 0.5;
            double ofsY = (targetH - msg.HudHeight * uniformScale) * 0.5;

            DecodeHudCoord(msg.X, out double cx, out alignX);
            DecodeHudCoord(msg.Y, out double cy, out alignY);

            baseX = ofsX + cx * uniformScale;
            baseY = ofsY + cy * uniformScale;
            fontSize = Math.Max(7, (int)Math.Round(fontBaseHeight * uniformScale));
            lineStep = Math.Max(fontSize + 2, 9);
            if (isMonoFont)
                monoCellW = Math.Max(4, (int)Math.Round(monoBaseWidth * uniformScale));
        }
        else if (isMonoFont)
        {
            // Monospaced bitmap fonts (e.g. grid-aligned HUD panels) scale proportionally while staying within viewport bounds
            double monoScale = parsedLines.Count > 12
                ? Math.Min(hudScale, Math.Max(0.75, viewH / 380.0))
                : Math.Max(0.75, hudScale);
            fontSize = Math.Max(7, (int)Math.Round(fontBaseHeight * monoScale));
            lineStep = Math.Max(fontSize + 1, (int)Math.Round((fontBaseHeight + 0.5) * monoScale));
            monoCellW = Math.Max(5, (int)Math.Round(monoBaseWidth * monoScale));
            baseX = msg.X;
            baseY = msg.Y;
        }
        else
        {
            fontSize = Math.Max(8, (int)Math.Round(fontBaseHeight * hudScale));
            lineStep = Math.Max(fontSize + (int)Math.Round(2 * Math.Max(1.0, hudScale * 0.5)), 10);
            baseX = msg.X;
            baseY = msg.Y;
        }

        // Measure line widths and total block dimensions without per-frame array allocations
        int lineCount = parsedLines.Count;
        if (m_lineWidthsBuffer.Length < lineCount)
            m_lineWidthsBuffer = new int[Math.Max(lineCount, m_lineWidthsBuffer.Length * 2)];
        int[] lineWidths = m_lineWidthsBuffer;
        int blockWidth = 0;
        for (int i = 0; i < lineCount; i++)
        {
            int lw = 0;
            var runs = parsedLines[i].Runs;
            for (int r = 0; r < runs.Count; r++)
            {
                string t = runs[r].Text;
                lw += isMonoFont ? t.Length * monoCellW : hud.MeasureText(t, font, fontSize).Width;
            }
            lineWidths[i] = lw;
            if (lw > blockWidth)
                blockWidth = lw;
        }

        double totalH = lineCount * lineStep;
        double startY;
        double blockX;

        if (useHudSize)
        {
            startY = alignY == 1 ? baseY : alignY == 2 ? baseY - totalH : baseY - totalH * 0.5;
            blockX = baseX;
        }
        else
        {
            // ZDoom normalized positioning: 0.0 = flush left/top, 0.5 = center, 1.0 = flush right/bottom; negative = left/top at |coord|
            if (baseX < 0)
            {
                alignX = 1;
                blockX = (-baseX) * screenW;
            }
            else
            {
                double nx = Math.Clamp(baseX, 0.0, 1.0);
                blockX = nx * Math.Max(0.0, screenW - blockWidth);
                alignX = nx <= 0.15 ? 1 : nx >= 0.85 ? 2 : 0;
            }

            startY = baseY < 0
                ? (-baseY) * viewH
                : Math.Clamp(baseY, 0.0, 1.0) * Math.Max(0.0, viewH - totalH);
            if (liftY > 0)
                startY = Math.Max(2.0, startY - liftY);
        }

        bool hasClip = msg.ClipW > 0 && msg.ClipH > 0;
        double clipX0 = 0, clipY0 = 0, clipX1 = screenW, clipY1 = targetH;
        if (hasClip)
        {
            if (useHudSize)
            {
                double uScale = Math.Min(screenW / msg.HudWidth, targetH / msg.HudHeight);
                double ox = (screenW - msg.HudWidth * uScale) * 0.5;
                double oy = (targetH - msg.HudHeight * uScale) * 0.5;
                clipX0 = ox + msg.ClipX * uScale;
                clipY0 = oy + msg.ClipY * uScale;
                clipX1 = ox + (msg.ClipX + msg.ClipW) * uScale;
                clipY1 = oy + (msg.ClipY + msg.ClipH) * uScale;
            }
            else
            {
                clipX0 = msg.ClipX * hudScale;
                clipY0 = msg.ClipY * hudScale;
                clipX1 = (msg.ClipX + msg.ClipW) * hudScale;
                clipY1 = (msg.ClipY + msg.ClipH) * hudScale;
            }
        }
        bool addBlend = (unchecked((uint)msg.Type) & HudMsgAddBlendFlag) != 0;

        for (int i = 0; i < lineCount && maxCharsRemaining > 0; i++)
        {
            var line = parsedLines[i];
            if (line.Runs.Count == 0 || !line.HasVisible)
                continue;

            int lw = lineWidths[i];
            double lx;
            if (useHudSize)
                lx = alignX == 1 ? blockX : alignX == 2 ? blockX - lw : blockX - lw * 0.5;
            else
                lx = alignX == 1 ? blockX : alignX == 2 ? blockX + (blockWidth - lw) : blockX + (blockWidth - lw) * 0.5;

            if (!isMonoFont)
                lx = Math.Clamp(lx, 2, Math.Max(2, screenW - lw - 2));
            double ly = startY + i * lineStep;
            if (ly < 2 || ly > targetH - lineStep)
                ly = Math.Clamp(ly, 2, Math.Max(2, targetH - lineStep - 2));

            if (hasClip && (ly + lineStep <= clipY0 || ly >= clipY1))
                continue;

            double curX = lx;
            var runs = line.Runs;
            for (int r = 0; r < runs.Count && maxCharsRemaining > 0; r++)
            {
                var run = runs[r];
                string seg = run.Text;
                bool truncated = seg.Length > maxCharsRemaining;
                if (truncated)
                    seg = seg[..maxCharsRemaining];
                maxCharsRemaining -= seg.Length;

                Color drawColor = addBlend
                    ? new Color(255, (byte)Math.Min(255, run.Color.R + 40), (byte)Math.Min(255, run.Color.G + 40), (byte)Math.Min(255, run.Color.B + 40))
                    : run.Color;

                if (isMonoFont)
                {
                    if (!truncated)
                    {
                        if (run.HasVisible)
                        {
                            double drawX = curX + run.LeadSpaces * monoCellW;
                            if (!hasClip || (drawX < clipX1 && drawX + run.VisibleText.Length * monoCellW > clipX0))
                            {
                                int ix = (int)Math.Round(drawX);
                                int iy = (int)Math.Round(ly);
                                if (!addBlend)
                                    hud.Text(run.VisibleText, font, fontSize, (ix + 1, iy + 1), color: Color.Black, alpha: alpha * 0.65f);
                                hud.Text(run.VisibleText, font, fontSize, (ix, iy), color: drawColor, alpha: alpha);
                            }
                        }
                    }
                    else
                    {
                        int lead = 0;
                        while (lead < seg.Length && seg[lead] == ' ')
                            lead++;
                        int trail = seg.Length - 1;
                        while (trail >= lead && seg[trail] == ' ')
                            trail--;
                        if (lead <= trail)
                        {
                            double drawX = curX + lead * monoCellW;
                            string visible = seg[lead..(trail + 1)];
                            if (!hasClip || (drawX < clipX1 && drawX + visible.Length * monoCellW > clipX0))
                            {
                                int ix = (int)Math.Round(drawX);
                                int iy = (int)Math.Round(ly);
                                if (!addBlend)
                                    hud.Text(visible, font, fontSize, (ix + 1, iy + 1), color: Color.Black, alpha: alpha * 0.65f);
                                hud.Text(visible, font, fontSize, (ix, iy), color: drawColor, alpha: alpha);
                            }
                        }
                    }
                    curX += seg.Length * monoCellW;
                }
                else
                {
                    int segW = hud.MeasureText(seg, font, fontSize).Width;
                    if (run.HasVisible && (!hasClip || (curX < clipX1 && curX + segW > clipX0)))
                    {
                        int ix = (int)Math.Round(curX);
                        int iy = (int)Math.Round(ly);
                        if (!addBlend)
                            hud.Text(seg, font, fontSize, (ix + 1, iy + 1), color: Color.Black, alpha: alpha * 0.6f);
                        hud.Text(seg, font, fontSize, (ix, iy), color: drawColor, alpha: alpha);
                    }
                    curX += segW;
                }
            }
        }
    }

    private static void ResolveFontMetrics(
        IHudRenderContext hud,
        string requestedFont,
        out string resolvedFontName,
        out double baseHeight,
        out bool isMonoFont,
        out double monoBaseWidth)
    {
        isMonoFont = false;
        monoBaseWidth = 6.0;

        if (string.IsNullOrEmpty(requestedFont) ||
            requestedFont.Equals("SMALLFONT", StringComparison.OrdinalIgnoreCase) ||
            requestedFont.Equals("SMALLFONT2", StringComparison.OrdinalIgnoreCase))
        {
            // SmallFontGrayscale is luminance-normalized so ZDoom \c color tinting produces true green/gold/blue/white
            // instead of multiplying against Doom's red SmallFont bitmap.
            resolvedFontName = Constants.Fonts.SmallGray;
            baseHeight = 7.0;
            return;
        }

        if (requestedFont.Equals("CONFONT", StringComparison.OrdinalIgnoreCase))
        {
            resolvedFontName = Constants.Fonts.Console;
            baseHeight = 8.0;
            return;
        }

        // Resolve custom FON2/FON1/FONTDEFS bitmap fonts dynamically from the loaded archives
        var customFont = hud.ArchiveCollection.GetFont(requestedFont);
        if (customFont != null && customFont.MaxHeight > 0)
        {
            resolvedFontName = customFont.Name;
            baseHeight = Math.Clamp(customFont.LogicalMaxHeight, 6.0, 24.0);
            if (customFont.FixedWidth.HasValue && customFont.FixedWidth.Value > 0)
            {
                isMonoFont = true;
                double ratio = customFont.LogicalMaxHeight > 0 ? (double)customFont.MaxHeight / customFont.LogicalMaxHeight : Math.Max(1, customFont.UpscalingFactor);
                monoBaseWidth = Math.Max(4.0, customFont.FixedWidth.Value / Math.Max(1.0, ratio));
            }
            return;
        }

        if (requestedFont.Equals("BIGFONT", StringComparison.OrdinalIgnoreCase) ||
            requestedFont.Equals("DBIGFONT", StringComparison.OrdinalIgnoreCase) ||
            requestedFont.Equals("HUDFONT_DOOM", StringComparison.OrdinalIgnoreCase))
        {
            // Standard ZDoom Doom-game BIGFONT resolves to DBIGFONT when provided by the IWAD/PWAD.
            var bigFont = hud.ArchiveCollection.GetFont("DBIGFONT");
            if (bigFont != null && bigFont.MaxHeight > 0)
            {
                resolvedFontName = bigFont.Name;
                baseHeight = Math.Clamp(bigFont.LogicalMaxHeight, 8.0, 24.0);
                return;
            }
            resolvedFontName = Constants.Fonts.SmallGray;
            baseHeight = 10.0;
            return;
        }

        resolvedFontName = Constants.Fonts.SmallGray;
        baseHeight = 8.0;
    }

    public static List<List<ColoredRun>> ParseColoredLines(string input, Color defaultColor) =>
        ParseColoredLines(input.AsSpan(), defaultColor);

    public static List<List<ColoredRun>> ParseColoredLines(ReadOnlySpan<char> input, Color defaultColor)
    {
        var lines = new List<List<ColoredRun>>();
        var currentLine = new List<ColoredRun>();
        var sb = new StringBuilder();
        Color currentColor = defaultColor;

        void FlushRun()
        {
            if (sb.Length > 0)
            {
                currentLine.Add(new ColoredRun(sb.ToString(), currentColor));
                sb.Clear();
            }
        }

        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (ch == '\0')
                break;

            if (ch == '\r')
                continue;

            if (ch == '\n')
            {
                FlushRun();
                lines.Add(currentLine);
                currentLine = [];
                continue;
            }

            if (ch == '\x1c' && i + 1 < input.Length)
            {
                FlushRun();
                Color? next = null;
                i = ConsumeColorCode(input, i + 1, ref next);
                currentColor = next ?? defaultColor;
                continue;
            }

            if (ch == '\\' && i + 2 < input.Length && (input[i + 1] == 'c' || input[i + 1] == 'C'))
            {
                FlushRun();
                Color? next = null;
                i = ConsumeColorCode(input, i + 2, ref next);
                currentColor = next ?? defaultColor;
                continue;
            }

            sb.Append(ch);
        }

        FlushRun();
        lines.Add(currentLine);
        return lines;
    }

    private static void DecodeHudCoord(double raw, out double coord, out int align)
    {
        // ZDoom SetHudSize fractional encoding: .0/.4 = center, .1/.5 = left/top, .2/.6 = right/bottom
        double absRaw = Math.Abs(raw);
        double intPart = Math.Floor(absRaw);
        int fracTenths = (int)Math.Round((absRaw - intPart) * 10.0);
        coord = raw < 0 ? -intPart : intPart;
        align = fracTenths switch
        {
            1 or 5 => 1, // left / top
            2 or 6 => 2, // right / bottom
            _ => 0       // center (.0, .4)
        };
    }

    private static float ComputeAlpha(AcsHudMessage m)
    {
        int baseType = m.Type & 0xFF;
        float alpha = m.BaseAlpha;
        if (baseType == HudMsgFadeInOut && m.FadeInTics > 0 && m.ElapsedTics < m.FadeInTics)
            alpha *= m.ElapsedTics / (float)m.FadeInTics;

        int leadTics = baseType == HudMsgTypeOn
            ? Math.Max(1, m.TypeTotalTics)
            : (baseType == HudMsgFadeInOut ? m.FadeInTics : 0);
        int fadeOutStart = leadTics + Math.Max(1, m.HoldTics);
        if ((baseType == HudMsgFadeOut || baseType == HudMsgFadeInOut || baseType == HudMsgTypeOn) &&
            m.FadeOutTics > 0 && m.ElapsedTics > fadeOutStart)
        {
            float fadeProgress = (m.ElapsedTics - fadeOutStart) / (float)m.FadeOutTics;
            alpha *= Math.Clamp(1.0f - fadeProgress, 0f, 1f);
        }

        return Math.Clamp(alpha, 0f, 1f);
    }

    public static bool IsStandardFontName(string name) =>
        name.Equals("SMALLFONT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("SMALLFONT2", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BIGFONT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DBIGFONT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("CONFONT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("INDEXFONT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("HUDFONT_DOOM", StringComparison.OrdinalIgnoreCase);

    public void Serialize(BinaryWriter bw)
    {
        bw.Write(1); // version
        bw.Write(CurrentFont ?? string.Empty);
        bw.Write(HudWidth);
        bw.Write(HudHeight);

        bw.Write(m_fade != null);
        if (m_fade != null)
        {
            bw.Write(m_fade.R); bw.Write(m_fade.G); bw.Write(m_fade.B);
            bw.Write(m_fade.EndR); bw.Write(m_fade.EndG); bw.Write(m_fade.EndB);
            bw.Write(m_fade.StartAlpha); bw.Write(m_fade.EndAlpha);
            bw.Write(m_fade.DurationTics); bw.Write(m_fade.ElapsedTics);
        }

        bw.Write(m_keyedMessages.Count);
        foreach (var msg in m_keyedMessages.Values)
            WriteMessage(bw, msg);

        bw.Write(m_unkeyedMessages.Count);
        for (int i = 0; i < m_unkeyedMessages.Count; i++)
            WriteMessage(bw, m_unkeyedMessages[i]);
    }

    public void Deserialize(BinaryReader br)
    {
        Clear();
        int version = br.ReadInt32();
        if (version != 1)
            return;

        CurrentFont = br.ReadString();
        HudWidth = br.ReadInt32();
        HudHeight = br.ReadInt32();

        if (br.ReadBoolean())
        {
            m_fade = new AcsScreenFade
            {
                R = br.ReadByte(), G = br.ReadByte(), B = br.ReadByte(),
                EndR = br.ReadByte(), EndG = br.ReadByte(), EndB = br.ReadByte(),
                StartAlpha = br.ReadSingle(), EndAlpha = br.ReadSingle(),
                DurationTics = br.ReadInt32(), ElapsedTics = br.ReadInt32()
            };
        }

        int keyedCount = br.ReadInt32();
        for (int i = 0; i < keyedCount; i++)
        {
            var m = ReadMessage(br);
            m_keyedMessages[m.Id] = m;
        }

        int unkeyedCount = br.ReadInt32();
        for (int i = 0; i < unkeyedCount; i++)
            m_unkeyedMessages.Add(ReadMessage(br));
    }

    private static void WriteMessage(BinaryWriter bw, AcsHudMessage m)
    {
        bw.Write(m.Id);
        bw.Write(m.Type);
        bw.Write(m.ColorRange);
        bw.Write(m.Text ?? string.Empty);
        bw.Write(m.FontName ?? string.Empty);
        bw.Write(m.X); bw.Write(m.Y);
        bw.Write(m.HudWidth); bw.Write(m.HudHeight);
        bw.Write(m.HoldTics); bw.Write(m.FadeInTics); bw.Write(m.FadeOutTics);
        bw.Write(m.TypeTicsPerChar); bw.Write(m.TypeTotalTics); bw.Write(m.ElapsedTics);
        bw.Write(m.BaseAlpha);
        bw.Write(m.ClipX); bw.Write(m.ClipY); bw.Write(m.ClipW); bw.Write(m.ClipH);
        bw.Write(m.WrapWidth);
        bw.Write(m.StatusBar);
        bw.Write(m.ColorString ?? string.Empty);
    }

    private static AcsHudMessage ReadMessage(BinaryReader br)
    {
        var m = new AcsHudMessage
        {
            Id = br.ReadInt32(),
            Type = br.ReadInt32(),
            ColorRange = br.ReadInt32(),
            Text = br.ReadString(),
            FontName = br.ReadString(),
            X = br.ReadDouble(), Y = br.ReadDouble(),
            HudWidth = br.ReadInt32(), HudHeight = br.ReadInt32(),
            HoldTics = br.ReadInt32(), FadeInTics = br.ReadInt32(), FadeOutTics = br.ReadInt32(),
            TypeTicsPerChar = br.ReadDouble(), TypeTotalTics = br.ReadInt32(), ElapsedTics = br.ReadInt32(),
            BaseAlpha = br.ReadSingle(),
            ClipX = br.ReadInt32(), ClipY = br.ReadInt32(), ClipW = br.ReadInt32(), ClipH = br.ReadInt32(),
            WrapWidth = br.ReadInt32(),
            StatusBar = br.ReadBoolean()
        };
        string cs = br.ReadString();
        m.ColorString = cs.Length > 0 ? cs : null;
        return m;
    }

    private static int ConsumeColorCode(ReadOnlySpan<char> s, int idx, ref Color? firstColor)
    {
        if (s[idx] == '[')
        {
            int relEnd = s.Slice(idx + 1).IndexOf(']');
            if (relEnd >= 0)
            {
                int end = idx + 1 + relEnd;
                firstColor ??= MapNamedColor(s.Slice(idx + 1, relEnd));
                return end;
            }
            return idx;
        }

        if (s[idx] == '-')
        {
            firstColor = null; // \c- resets to default color
            return idx;
        }
        if (s[idx] == '+')
        {
            firstColor ??= Color.Gold; // \c+ bold/highlight color
            return idx;
        }

        firstColor ??= MapLetterColor(char.ToLowerInvariant(s[idx]));
        return idx;
    }

    // Matches UZDoom EColorRange ('a'..'z' = CR_BRICK..CR_TEAL)
    private static Color? MapLetterColor(char c) => c switch
    {
        'a' => new Color(255, 180, 60, 60),    // CR_BRICK
        'b' => Color.Tan,                       // CR_TAN
        'c' => Color.Gray,                      // CR_GRAY
        'd' => new Color(255, 64, 224, 64),     // CR_GREEN
        'e' => Color.Brown,                     // CR_BROWN
        'f' => Color.Gold,                      // CR_GOLD
        'g' => Color.Red,                       // CR_RED
        'h' => Color.Blue,                      // CR_BLUE
        'i' => Color.Orange,                    // CR_ORANGE
        'j' => Color.White,                     // CR_WHITE
        'k' => Color.Yellow,                    // CR_YELLOW
        'l' => Color.White,                     // CR_UNTRANSLATED
        'm' => Color.Black,                     // CR_BLACK
        'n' => Color.LightBlue,                 // CR_LIGHTBLUE
        'o' => new Color(255, 255, 220, 180),   // CR_CREAM
        'p' => Color.Olive,                     // CR_OLIVE
        'q' => Color.DarkGreen,                 // CR_DARKGREEN
        'r' => Color.DarkRed,                   // CR_DARKRED
        's' => new Color(255, 100, 60, 30),     // CR_DARKBROWN
        't' => Color.Purple,                    // CR_PURPLE
        'u' => new Color(255, 140, 140, 140),   // CR_DARKGRAY
        'v' => Color.Cyan,                      // CR_CYAN
        'w' => new Color(255, 160, 220, 255),   // CR_ICE
        'x' => new Color(255, 255, 100, 30),    // CR_FIRE
        'y' => new Color(255, 80, 120, 255),    // CR_SAPPHIRE
        'z' => new Color(255, 64, 192, 192),    // CR_TEAL
        _ => null
    };

    private static Color? MapNamedColor(ReadOnlySpan<char> name)
    {
        if (name.Equals("BRICK", StringComparison.OrdinalIgnoreCase)) return new Color(255, 180, 60, 60);
        if (name.Equals("TAN", StringComparison.OrdinalIgnoreCase)) return Color.Tan;
        if (name.Equals("RED", StringComparison.OrdinalIgnoreCase)) return Color.Red;
        if (name.Equals("DARKRED", StringComparison.OrdinalIgnoreCase)) return Color.DarkRed;
        if (name.Equals("YELLOW", StringComparison.OrdinalIgnoreCase)) return Color.Yellow;
        if (name.Equals("GOLD", StringComparison.OrdinalIgnoreCase)) return Color.Gold;
        if (name.Equals("GREEN", StringComparison.OrdinalIgnoreCase)) return new Color(255, 64, 224, 64);
        if (name.Equals("DARKGREEN", StringComparison.OrdinalIgnoreCase)) return Color.DarkGreen;
        if (name.Equals("OLIVE", StringComparison.OrdinalIgnoreCase)) return Color.Olive;
        if (name.Equals("ORANGE", StringComparison.OrdinalIgnoreCase)) return Color.Orange;
        if (name.Equals("BROWN", StringComparison.OrdinalIgnoreCase)) return Color.Brown;
        if (name.Equals("DARKBROWN", StringComparison.OrdinalIgnoreCase)) return new Color(255, 100, 60, 30);
        if (name.Equals("CREAM", StringComparison.OrdinalIgnoreCase)) return new Color(255, 255, 220, 180);
        if (name.Equals("CYAN", StringComparison.OrdinalIgnoreCase)) return Color.Cyan;
        if (name.Equals("TEAL", StringComparison.OrdinalIgnoreCase)) return new Color(255, 64, 192, 192);
        if (name.Equals("BLUE", StringComparison.OrdinalIgnoreCase)) return Color.Blue;
        if (name.Equals("LIGHTBLUE", StringComparison.OrdinalIgnoreCase)) return Color.LightBlue;
        if (name.Equals("SAPPHIRE", StringComparison.OrdinalIgnoreCase)) return new Color(255, 80, 120, 255);
        if (name.Equals("WHITE", StringComparison.OrdinalIgnoreCase) || name.Equals("UNTRANSLATED", StringComparison.OrdinalIgnoreCase)) return Color.White;
        if (name.Equals("BLACK", StringComparison.OrdinalIgnoreCase)) return Color.Black;
        if (name.Equals("GRAY", StringComparison.OrdinalIgnoreCase) || name.Equals("GREY", StringComparison.OrdinalIgnoreCase)) return Color.Gray;
        if (name.Equals("DARKGRAY", StringComparison.OrdinalIgnoreCase) || name.Equals("DARKGREY", StringComparison.OrdinalIgnoreCase)) return new Color(255, 140, 140, 140);
        if (name.Equals("PURPLE", StringComparison.OrdinalIgnoreCase)) return Color.Purple;
        if (name.Equals("FIRE", StringComparison.OrdinalIgnoreCase)) return new Color(255, 255, 100, 30);
        if (name.Equals("ICE", StringComparison.OrdinalIgnoreCase)) return new Color(255, 160, 220, 255);
        return null;
    }

    private static Color MapColorRange(int cr) => cr switch
    {
        0 => new Color(255, 180, 60, 60),
        1 => Color.Tan,
        2 => Color.Gray,
        3 => new Color(255, 64, 224, 64),
        4 => Color.Brown,
        5 => Color.Gold,
        6 => Color.Red,
        7 => Color.Blue,
        8 => Color.Orange,
        9 => Color.White,
        10 => Color.Yellow,
        11 => Color.White,
        12 => Color.Black,
        13 => Color.LightBlue,
        14 => new Color(255, 255, 220, 180),
        15 => Color.Olive,
        16 => Color.DarkGreen,
        17 => Color.DarkRed,
        18 => new Color(255, 100, 60, 30),
        19 => Color.Purple,
        20 => new Color(255, 140, 140, 140),
        21 => Color.Cyan,
        22 => new Color(255, 160, 220, 255),
        23 => new Color(255, 255, 100, 30),
        24 => new Color(255, 80, 120, 255),
        25 => new Color(255, 64, 192, 192),
        _ => Color.White
    };
}
