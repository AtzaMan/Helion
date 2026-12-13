using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Graphics;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;
using Helion.Util.RandomGenerators;
using NLog;

namespace Helion.Resources.Definitions.ZDoom;

public sealed class DecalAnimatorDef
{
    public string Name { get; set; } = string.Empty;
    public bool HasFader { get; set; }
    public float DecayStart { get; set; }
    public float DecayTime { get; set; }

    public bool HasSlider { get; set; }
    public float SlideStart { get; set; }
    public float SlideTime { get; set; }
    public float SlideDistX { get; set; }
    public float SlideDistY { get; set; }

    public bool HasStretcher { get; set; }
    public float StretchStart { get; set; }
    public float StretchTime { get; set; }
    public float GoalX { get; set; } = 1.0f;
    public float GoalY { get; set; } = 1.0f;
    public bool HasGoalX { get; set; }
    public bool HasGoalY { get; set; }

    public bool HasColorChanger { get; set; }
    public float ColorFadeStart { get; set; }
    public float ColorFadeTime { get; set; }
    public Color ToColor { get; set; } = Color.Black;

    public List<string> CombinedNames { get; } = [];
}

public sealed class DecalEntryDef
{
    public string Name { get; set; } = string.Empty;
    public string Pic { get; set; } = string.Empty;
    public float XScale { get; set; } = 1.0f;
    public float YScale { get; set; } = 1.0f;
    public float Alpha { get; set; } = 1.0f;
    public bool IsShaded { get; set; }
    public bool UseBloodColor { get; set; }
    public Color ShadeColor { get; set; } = Color.Black;
    public bool IsAdditive { get; set; }
    public bool Fullbright { get; set; }
    public bool FlipX { get; set; }
    public bool FlipY { get; set; }
    public bool RandomFlipX { get; set; }
    public bool RandomFlipY { get; set; }
    public string? LowerDecal { get; set; }
    public string? AnimatorName { get; set; }
}

public sealed class DecalGroupDef
{
    public string Name { get; set; } = string.Empty;
    public List<(string DecalName, int Weight)> Entries { get; } = [];
}

/// <summary>
/// Parses ZDoom/GZDoom DECALDEF lumps (decal, decalgroup, fader, slider, stretcher, colorchanger, combiner, generator).
/// </summary>
public sealed class DecalDefDefinition
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public Dictionary<string, DecalEntryDef> Decals { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DecalGroupDef> Groups { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DecalAnimatorDef> Animators { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Generators { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasAnyDecals => Decals.Count > 0 || Groups.Count > 0;

    public void Parse(Entry entry)
    {
        try
        {
            Parse(entry.ReadDataAsString(), entry.Path.FullPath);
        }
        catch (Exception ex)
        {
            Log.Warn("Failed to parse DECALDEF '{0}': {1}", entry.Path.FullPath, ex.Message);
        }
    }

    public void Parse(string text, string sourceName = "DECALDEF")
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string kw = parser.ConsumeString();
            switch (kw.ToLowerInvariant())
            {
                case "decal":
                    ParseDecal(parser);
                    break;
                case "decalgroup":
                    ParseDecalGroup(parser);
                    break;
                case "fader":
                    ParseFader(parser);
                    break;
                case "slider":
                    ParseSlider(parser);
                    break;
                case "stretcher":
                    ParseStretcher(parser);
                    break;
                case "colorchanger":
                    ParseColorChanger(parser);
                    break;
                case "combiner":
                    ParseCombiner(parser);
                    break;
                case "generator":
                    if (!parser.IsDone())
                    {
                        string actorName = parser.ConsumeString();
                        if (!parser.IsDone())
                            Generators[actorName] = parser.ConsumeString();
                    }
                    break;
            }
        }
    }

    public DecalEntryDef? Resolve(string name, IRandom random, int depth = 0)
    {
        if (string.IsNullOrWhiteSpace(name) || depth > 8 || name.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Groups.TryGetValue(name, out var group) && group.Entries.Count > 0)
        {
            int totalWeight = 0;
            for (int i = 0; i < group.Entries.Count; i++)
                totalWeight += Math.Max(1, group.Entries[i].Weight);

            int pick = random.NextByte() * totalWeight / 256;
            int accum = 0;
            for (int i = 0; i < group.Entries.Count; i++)
            {
                accum += Math.Max(1, group.Entries[i].Weight);
                if (pick < accum)
                    return Resolve(group.Entries[i].DecalName, random, depth + 1);
            }
            return Resolve(group.Entries[^1].DecalName, random, depth + 1);
        }

        return Decals.TryGetValue(name, out var def) ? def : null;
    }

    public DecalAnimatorDef? ResolveAnimator(string? name)
    {
        if (string.IsNullOrEmpty(name) || !Animators.TryGetValue(name, out var anim))
            return null;

        if (anim.CombinedNames.Count == 0)
            return anim;

        // Flatten combiner references into a single effective animator
        var merged = new DecalAnimatorDef { Name = anim.Name };
        MergeInto(merged, anim, 0);
        return merged;
    }

    private void MergeInto(DecalAnimatorDef dst, DecalAnimatorDef src, int depth)
    {
        if (depth > 4)
            return;

        if (src.HasFader)
        {
            dst.HasFader = true;
            dst.DecayStart = src.DecayStart;
            dst.DecayTime = src.DecayTime;
        }
        if (src.HasSlider)
        {
            dst.HasSlider = true;
            dst.SlideStart = src.SlideStart;
            dst.SlideTime = src.SlideTime;
            dst.SlideDistX = src.SlideDistX;
            dst.SlideDistY = src.SlideDistY;
        }
        if (src.HasStretcher)
        {
            dst.HasStretcher = true;
            dst.StretchStart = src.StretchStart;
            dst.StretchTime = src.StretchTime;
            if (src.HasGoalX) { dst.GoalX = src.GoalX; dst.HasGoalX = true; }
            if (src.HasGoalY) { dst.GoalY = src.GoalY; dst.HasGoalY = true; }
        }
        if (src.HasColorChanger)
        {
            dst.HasColorChanger = true;
            dst.ColorFadeStart = src.ColorFadeStart;
            dst.ColorFadeTime = src.ColorFadeTime;
            dst.ToColor = src.ToColor;
        }

        for (int i = 0; i < src.CombinedNames.Count; i++)
        {
            if (Animators.TryGetValue(src.CombinedNames[i], out var child))
                MergeInto(dst, child, depth + 1);
        }
    }

    private void ParseDecal(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        // Optional numeric decal ID before '{'
        if (!parser.IsDone() && !parser.Peek('{'))
            parser.ConsumeString();
        if (!parser.ConsumeIf("{"))
            return;

        var def = new DecalEntryDef { Name = name };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            switch (prop.ToLowerInvariant())
            {
                case "pic":
                    if (!parser.IsDone()) def.Pic = parser.ConsumeString();
                    break;
                case "shade":
                    if (!parser.IsDone())
                    {
                        string colorStr = parser.ConsumeString();
                        def.IsShaded = true;
                        if (colorStr.Equals("BloodDefault", StringComparison.OrdinalIgnoreCase))
                            def.UseBloodColor = true;
                        else
                            def.ShadeColor = ParseShadeColor(colorStr);
                    }
                    break;
                case "x-scale":
                    if (!parser.IsDone()) def.XScale = ParseFloat(parser.ConsumeString(), 1.0f);
                    break;
                case "y-scale":
                    if (!parser.IsDone()) def.YScale = ParseFloat(parser.ConsumeString(), 1.0f);
                    break;
                case "translucent":
                    if (!parser.IsDone()) def.Alpha = Math.Clamp(ParseFloat(parser.ConsumeString(), 1.0f), 0f, 1f);
                    break;
                case "add":
                    def.IsAdditive = true;
                    if (!parser.IsDone() && float.TryParse(parser.PeekString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float addAlpha))
                    {
                        parser.ConsumeString();
                        def.Alpha = Math.Clamp(addAlpha, 0f, 1f);
                    }
                    break;
                case "fullbright":
                    def.Fullbright = true;
                    break;
                case "flipx":
                    def.FlipX = true;
                    break;
                case "flipy":
                    def.FlipY = true;
                    break;
                case "randomflipx":
                    def.RandomFlipX = true;
                    break;
                case "randomflipy":
                    def.RandomFlipY = true;
                    break;
                case "lowerdecal":
                    if (!parser.IsDone()) def.LowerDecal = parser.ConsumeString();
                    break;
                case "animator":
                    if (!parser.IsDone()) def.AnimatorName = parser.ConsumeString();
                    break;
                case "solid":
                case "opaque":
                case "fuzzy":
                    break;
            }
        }
        parser.ConsumeIf("}");

        if (!string.IsNullOrEmpty(def.Pic))
            Decals[def.Name] = def;
    }

    private void ParseDecalGroup(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.IsDone() && !parser.Peek('{'))
            parser.ConsumeString();
        if (!parser.ConsumeIf("{"))
            return;

        var group = new DecalGroupDef { Name = name };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string member = parser.ConsumeString();
            int weight = 1;
            if (!parser.IsDone() && !parser.Peek('}') && int.TryParse(parser.PeekString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w))
            {
                parser.ConsumeString();
                weight = Math.Max(1, w);
            }
            group.Entries.Add((member, weight));
        }
        parser.ConsumeIf("}");

        if (group.Entries.Count > 0)
            Groups[group.Name] = group;
    }

    private void ParseFader(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var anim = new DecalAnimatorDef { Name = name, HasFader = true };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            if (prop.Equals("DecayStart", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.DecayStart = ParseFloat(parser.ConsumeString(), 0f);
            else if (prop.Equals("DecayTime", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.DecayTime = ParseFloat(parser.ConsumeString(), 1f);
        }
        parser.ConsumeIf("}");
        Animators[name] = anim;
    }

    private void ParseSlider(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var anim = new DecalAnimatorDef { Name = name, HasSlider = true };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            if (prop.Equals("SlideStart", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.SlideStart = ParseFloat(parser.ConsumeString(), 0f);
            else if (prop.Equals("SlideTime", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.SlideTime = ParseFloat(parser.ConsumeString(), 1f);
            else if (prop.Equals("DistX", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.SlideDistX = ParseFloat(parser.ConsumeString(), 0f);
            else if (prop.Equals("DistY", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.SlideDistY = ParseFloat(parser.ConsumeString(), 0f);
        }
        parser.ConsumeIf("}");
        Animators[name] = anim;
    }

    private void ParseStretcher(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var anim = new DecalAnimatorDef { Name = name, HasStretcher = true };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            if (prop.Equals("StretchStart", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.StretchStart = ParseFloat(parser.ConsumeString(), 0f);
            else if (prop.Equals("StretchTime", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.StretchTime = ParseFloat(parser.ConsumeString(), 1f);
            else if (prop.Equals("GoalX", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
            {
                anim.GoalX = ParseFloat(parser.ConsumeString(), 1f);
                anim.HasGoalX = true;
            }
            else if (prop.Equals("GoalY", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
            {
                anim.GoalY = ParseFloat(parser.ConsumeString(), 1f);
                anim.HasGoalY = true;
            }
        }
        parser.ConsumeIf("}");
        Animators[name] = anim;
    }

    private void ParseColorChanger(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var anim = new DecalAnimatorDef { Name = name, HasColorChanger = true };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            if (prop.Equals("FadeStart", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.ColorFadeStart = ParseFloat(parser.ConsumeString(), 0f);
            else if (prop.Equals("FadeTime", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.ColorFadeTime = ParseFloat(parser.ConsumeString(), 1f);
            else if (prop.Equals("ToColor", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
                anim.ToColor = ParseShadeColor(parser.ConsumeString());
        }
        parser.ConsumeIf("}");
        Animators[name] = anim;
    }

    private void ParseCombiner(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var anim = new DecalAnimatorDef { Name = name };
        while (!parser.IsDone() && !parser.Peek('}'))
            anim.CombinedNames.Add(parser.ConsumeString());
        parser.ConsumeIf("}");
        Animators[name] = anim;
    }

    public static Color ParseShadeColor(string text)
    {
        string trimmed = text.Trim().TrimStart('#');
        if (trimmed.Length == 6 &&
            int.TryParse(trimmed.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r6) &&
            int.TryParse(trimmed.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g6) &&
            int.TryParse(trimmed.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b6))
        {
            return Color.FromInts(255, r6, g6, b6);
        }

        string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
            int.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
        {
            return Color.FromInts(255, Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
        }

        var known = System.Drawing.Color.FromName(trimmed);
        if (known.IsKnownColor)
            return Color.FromInts(255, known.R, known.G, known.B);

        return Color.Black;
    }

    private static float ParseFloat(string s, float fallback) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
}
