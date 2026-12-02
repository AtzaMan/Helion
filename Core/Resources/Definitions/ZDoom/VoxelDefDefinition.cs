using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Resources.Archives.Entries;
using NLog;

namespace Helion.Resources.Definitions.ZDoom;

public readonly record struct VoxelSpriteBinding(string Sprite, int? Frame);

/// <summary>
/// Single parsed VOXELDEF rule binding one or more sprite/frame specs to a KVX voxel resource
/// with UZDoom-compatible transform, spin, palette, and pitch/roll flags (ported from voxeldef.cpp).
/// </summary>
public sealed class VoxelDefEntry
{
    public List<VoxelSpriteBinding> Bindings { get; } = [];
    public string VoxelName { get; set; } = string.Empty;
    public double Scale { get; set; } = 1.0;
    public int PlacedSpin { get; set; }
    public int DroppedSpin { get; set; }
    /// <summary>
    /// Stored with UZDoom's +90 degree base offset already applied (default 90.0; AngleOffset = X stores X + 90.0).
    /// </summary>
    public double AngleOffsetDegrees { get; set; } = 90.0;
    public double XOffset { get; set; }
    public double YOffset { get; set; }
    public double ZOffset { get; set; }
    public bool OverridePalette { get; set; }
    public bool PitchFromMomentum { get; set; }
    public bool UseActorPitch { get; set; }
    public bool UseActorRoll { get; set; }
}

/// <summary>
/// Parses UZDoom VOXELDEF lumps (ported from E:\source\repos\UZDoom\src\r_data\voxeldef.cpp).
/// </summary>
public sealed class VoxelDefDefinition
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public List<VoxelDefEntry> Entries { get; } = [];

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString(), entry.Path.FullPath);

    public void Parse(string text, string sourceName = "VOXELDEF")
    {
        var tokens = Tokenize(text);
        int i = 0;

        while (i < tokens.Count)
        {
            var rule = new VoxelDefEntry();

            // Read 1..N sprite identifiers (4-char = all frames, 5-char = single frame) up to '='
            while (i < tokens.Count && tokens[i] != "=")
            {
                string spec = tokens[i++];
                if (spec == "{" || spec == "}")
                    break;

                if (spec.Length == 4)
                {
                    rule.Bindings.Add(new VoxelSpriteBinding(spec.ToUpperInvariant(), null));
                }
                else if (spec.Length >= 5)
                {
                    int frame = char.ToUpperInvariant(spec[4]) - 'A';
                    if (frame >= 0 && frame < 29)
                        rule.Bindings.Add(new VoxelSpriteBinding(spec.Substring(0, 4).ToUpperInvariant(), frame));
                }
            }

            if (i >= tokens.Count || tokens[i] != "=")
                break;
            i++; // consume '='

            if (i >= tokens.Count)
                break;

            rule.VoxelName = tokens[i++];

            // Optional { ... } option block
            if (i < tokens.Count && tokens[i] == "{")
            {
                i++; // consume '{'
                while (i < tokens.Count && tokens[i] != "}")
                {
                    string opt = tokens[i++];
                    switch (opt.ToLowerInvariant())
                    {
                        case "scale":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadDouble(tokens, ref i, out double scale))
                                rule.Scale = scale;
                            break;

                        case "spin":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadInt(tokens, ref i, out int spin))
                            {
                                rule.PlacedSpin = spin;
                                rule.DroppedSpin = spin;
                            }
                            break;

                        case "placedspin":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadInt(tokens, ref i, out int pspin))
                                rule.PlacedSpin = pspin;
                            break;

                        case "droppedspin":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadInt(tokens, ref i, out int dspin))
                                rule.DroppedSpin = dspin;
                            break;

                        case "angleoffset":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadDouble(tokens, ref i, out double deg))
                                rule.AngleOffsetDegrees = deg + 90.0;
                            break;

                        case "xoffset":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadDouble(tokens, ref i, out double xo))
                                rule.XOffset = xo;
                            break;

                        case "yoffset":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadDouble(tokens, ref i, out double yo))
                                rule.YOffset = yo;
                            break;

                        case "zoffset":
                            ConsumeOptionalEquals(tokens, ref i);
                            if (TryReadDouble(tokens, ref i, out double zo))
                                rule.ZOffset = zo;
                            break;

                        case "overridepalette":
                            rule.OverridePalette = true;
                            break;

                        case "pitchfrommomentum":
                            rule.PitchFromMomentum = true;
                            break;

                        case "useactorpitch":
                            rule.UseActorPitch = true;
                            break;

                        case "useactorroll":
                            rule.UseActorRoll = true;
                            break;

                        default:
                            Log.Debug($"VOXELDEF ({sourceName}): ignoring unknown option '{opt}'.");
                            if (i < tokens.Count && tokens[i] == "=")
                            {
                                i++;
                                if (i < tokens.Count && tokens[i] != "}")
                                    i++;
                            }
                            break;
                    }
                }

                if (i < tokens.Count && tokens[i] == "}")
                    i++; // consume '}'
            }

            if (rule.Bindings.Count > 0)
                Entries.Add(rule);
        }
    }

    private static void ConsumeOptionalEquals(List<string> tokens, ref int i)
    {
        if (i < tokens.Count && tokens[i] == "=")
            i++;
    }

    private static bool TryReadDouble(List<string> tokens, ref int i, out double value)
    {
        value = 0;
        if (i >= tokens.Count || tokens[i] == "}")
            return false;
        return double.TryParse(tokens[i++], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadInt(List<string> tokens, ref int i, out int value)
    {
        value = 0;
        if (i >= tokens.Count || tokens[i] == "}")
            return false;
        if (int.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            i++;
            return true;
        }
        if (double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
        {
            i++;
            value = (int)Math.Round(dv);
            return true;
        }
        i++;
        return false;
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>(256);
        int i = 0;
        int len = text.Length;

        while (i < len)
        {
            char c = text[i];

            // Whitespace & optional commas/semicolons
            if (char.IsWhiteSpace(c) || c == ',' || c == ';')
            {
                i++;
                continue;
            }

            // Line comments // or #
            if ((c == '/' && i + 1 < len && text[i + 1] == '/') || c == '#')
            {
                while (i < len && text[i] != '\n')
                    i++;
                continue;
            }

            // Block comments /* ... */
            if (c == '/' && i + 1 < len && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/'))
                    i++;
                i = Math.Min(len, i + 2);
                continue;
            }

            // Single-character punctuation tokens
            if (c == '=' || c == '{' || c == '}')
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }

            // Quoted string
            if (c == '"')
            {
                i++;
                int start = i;
                while (i < len && text[i] != '"')
                    i++;
                tokens.Add(text.Substring(start, i - start));
                if (i < len && text[i] == '"')
                    i++;
                continue;
            }

            // Unquoted identifier / number / path
            int tokStart = i;
            while (i < len)
            {
                char ch = text[i];
                if (char.IsWhiteSpace(ch) || ch == '=' || ch == '{' || ch == '}' || ch == ',' || ch == ';' || ch == '"')
                    break;
                if (ch == '/' && i + 1 < len && (text[i + 1] == '/' || text[i + 1] == '*'))
                    break;
                i++;
            }

            if (i > tokStart)
                tokens.Add(text.Substring(tokStart, i - tokStart));
        }

        return tokens;
    }
}
