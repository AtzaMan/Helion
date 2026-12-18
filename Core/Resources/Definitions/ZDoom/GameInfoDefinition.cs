using System;
using System.Globalization;
using Helion.Graphics;
using Helion.Util.Extensions;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.Zdoom;

public sealed class StartupScreenInfo
{
    public string? Title { get; init; }
    public Color ForegroundColor { get; init; } = Color.White;
    public Color BackgroundColor { get; init; } = Color.Black;
    public string? StartupType { get; init; }
    public Image? StartupImage { get; init; }
    public Image? NotchImage { get; init; }

    public bool IsHexen => StartupType != null && StartupType.EqualsIgnoreCase("Hexen");
    public bool HasVisualContent => StartupImage != null || !string.IsNullOrWhiteSpace(Title);
}

/// <summary>
/// ZDOOM GAMEINFO lump (STARTUPTITLE, STARTUPCOLORS, STARTUPTYPE, NoRandomPlayerClass, etc.)
/// </summary>
/// <seealso href="https://zdoom.org/wiki/GAMEINFO"/>
public class GameInfoDefinition
{
    public string? StartupTitle { get; set; }
    public Color? StartupForegroundColor { get; set; }
    public Color? StartupBackgroundColor { get; set; }
    public string? StartupType { get; set; }
    public string? StartupSong { get; set; }
    public bool NoRandomPlayerClass { get; set; }

    public void Parse(string data)
    {
        SimpleParser parser = new();
        parser.Parse(data);

        while (!parser.IsDone())
        {
            int line = parser.GetCurrentLine();
            string item = parser.ConsumeString();

            if (item.EqualsIgnoreCase("startuptitle"))
            {
                StartupTitle = ConsumeStringValue(parser);
            }
            else if (item.EqualsIgnoreCase("startuptype"))
            {
                StartupType = ConsumeStringValue(parser);
            }
            else if (item.EqualsIgnoreCase("startupsong"))
            {
                StartupSong = ConsumeStringValue(parser);
            }
            else if (item.EqualsIgnoreCase("norandomplayerclass"))
            {
                string? val = ConsumeStringValue(parser);
                if (val != null)
                    NoRandomPlayerClass = val.EqualsIgnoreCase("true") || val == "1";
            }
            else if (item.EqualsIgnoreCase("startupcolors"))
            {
                ParseStartupColors(parser, line);
            }
            else if (!parser.IsDone() && parser.GetCurrentLine() == line)
            {
                parser.ConsumeLine();
            }
        }
    }

    private void ParseStartupColors(SimpleParser parser, int line)
    {
        try
        {
            if (!parser.ConsumeIf("="))
                return;
            if (parser.IsDone() || parser.GetCurrentLine() != line)
                return;

            string fgRaw = parser.ConsumeString().TrimEnd(',');
            if (TryParseHexColor(fgRaw, out Color fg))
                StartupForegroundColor = fg;

            parser.ConsumeIf(",");
            if (!parser.IsDone() && parser.GetCurrentLine() == line)
            {
                string bgRaw = parser.ConsumeString().TrimEnd(',');
                if (TryParseHexColor(bgRaw, out Color bg))
                    StartupBackgroundColor = bg;
            }
        }
        catch
        {
            // Ignore malformed startupcolors lines
        }
    }

    public static bool TryParseHexColor(string? text, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string s = text.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            color = Color.FromInts(255, r, g, b);
            return true;
        }

        if (s.Contains(' '))
        {
            string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 &&
                byte.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                byte.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                byte.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
            {
                color = Color.FromInts(255, r, g, b);
                return true;
            }
        }

        return false;
    }

    private static string? ConsumeStringValue(SimpleParser parser)
    {
        try
        {
            parser.ConsumeString("=");
            return parser.ConsumeString();
        }
        catch
        {
            return null;
        }
    }
}
