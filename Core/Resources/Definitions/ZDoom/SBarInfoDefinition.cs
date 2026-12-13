using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Geometry.Boxes;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Graphics.Geometry;
using Helion.Render.Common;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Render.Common.Textures;
using Helion.Resources.Archives.Entries;
using Helion.Util;
using Helion.Util.Configs.Components;
using Helion.Util.Parser;
using Helion.World;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;

namespace Helion.Resources.Definitions.ZDoom;

public enum SBarDrawKind
{
    Image,
    Number,
    MugShot,
    KeyBar,
    String,
    Bar,
    SwitchableImage,
    SelectedInventory,
    InventoryBar
}

public enum SBarConditionKind
{
    CVarInt,
    CVarBool,
    UsesAmmo,
    UsesSecondaryAmmo,
    InInventory,
    IsSelected,
    WeaponAmmo,
    IfHealth,
    IfArmor,
    InventoryBarNotVisible,
    GameMode
}

public enum SBarCompareOp
{
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual
}

public enum SBarAlign
{
    Default,
    Left,
    Center,
    Right
}

public sealed class SBarCondition
{
    public SBarConditionKind Kind;
    public bool Negated;
    public string Name = string.Empty;
    public List<string>? Names;
    public int IntValue;
    public SBarCompareOp CompareOp = SBarCompareOp.Equal;
    public bool IsPercent;

    public SBarCondition Negate() => new()
    {
        Kind = Kind,
        Negated = !Negated,
        Name = Name,
        Names = Names,
        IntValue = IntValue,
        CompareOp = CompareOp,
        IsPercent = IsPercent
    };
}

public sealed class SBarDrawCmd
{
    public SBarDrawKind Kind;
    public string ImageOrValue = string.Empty;
    public string SecondaryImageOrValue = string.Empty;
    public string FontName = string.Empty;
    public string ColorName = string.Empty;
    public string LowColorName = string.Empty;
    public int LowValue = int.MinValue;
    public string HighColorName = string.Empty;
    public int HighValue = int.MaxValue;
    public int Digits = 3;
    public int X;
    public int Y;
    public int CounterX;
    public int CounterY;
    public int Width;
    public int Height;
    public int Spacing;
    public int RowSpacing = 2;
    public int ColSpacing = 2;
    public bool Center;
    public bool CenterBottom;
    public bool ForceScale;
    public bool WhenNotZero;
    public bool DrawShadow;
    public bool FillZeros;
    public bool Vertical;
    public bool Reverse;
    public bool AlwaysShowCounter;
    public bool AlternateOnEmpty;
    public SBarAlign Alignment = SBarAlign.Default;

    // SwitchableImage condition data (keyslot, weaponslot, invulnerable, inventory items)
    public string SwitchMode = string.Empty;
    public int SwitchSlot1;
    public int SwitchSlot2;
    public string SwitchItem1 = string.Empty;
    public string SwitchItem2 = string.Empty;
    public List<string>? SwitchImages;

    // Optional alternate-on-empty sub-commands (e.g. drawselectedinventory alternateonempty { drawmugshot ... })
    public List<SBarDrawCmd>? AlternateCommands;

    // Active runtime condition stack inherited from enclosing SBARINFO conditional blocks
    public List<SBarCondition>? Conditions;

    // Convenience fields exposing the innermost ifCVarInt condition (kept for direct inspection & visor-only pass)
    public string? ConditionCVar;
    public int ConditionValue;
}

/// <summary>
/// General-purpose ZDoom/GZDoom/UZDoom SBARINFO lump parser and renderer supporting
/// `statusbar fullscreen`, `statusbar normal`, `statusbar inventory`, `statusbar inventoryfullscreen`,
/// runtime conditionals (`ifCVarInt`, `ifCVarBool`, `usesammo`, `usessecondaryammo`, `ininventory`,
/// `isselected`, `weaponammo`, `ifhealth`, `ifarmor`, `inventorybarnotvisible`, `gamemode`, `else`),
/// and standard draw commands (`drawimage`, `drawnumber`, `drawstring`, `drawbar`, `drawmugshot`,
/// `drawkeybar`, `drawswitchableimage`, `drawselectedinventory`, `drawinventorybar`).
/// </summary>
public sealed class SBarInfoDefinition
{
    private static readonly string[] s_smallIntStrings = CreateSmallIntStrings();
    private static readonly Dictionary<string, Color> s_namedColors = BuildNamedColors();

    private static string[] CreateSmallIntStrings()
    {
        var arr = new string[1000];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = i.ToString(CultureInfo.InvariantCulture);
        return arr;
    }

    private static Dictionary<string, Color> BuildNamedColors() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["BRICK"] = new Color(255, 180, 60, 60),
        ["TAN"] = Color.Tan,
        ["GRAY"] = Color.Gray,
        ["GREY"] = Color.Gray,
        ["GREEN"] = new Color(255, 64, 224, 64),
        ["BROWN"] = Color.Brown,
        ["GOLD"] = Color.Gold,
        ["RED"] = Color.Red,
        ["BLUE"] = Color.Blue,
        ["ORANGE"] = Color.Orange,
        ["WHITE"] = Color.White,
        ["YELLOW"] = Color.Yellow,
        ["UNTRANSLATED"] = Color.White,
        ["BLACK"] = Color.Black,
        ["LIGHTBLUE"] = Color.LightBlue,
        ["CREAM"] = new Color(255, 255, 220, 180),
        ["OLIVE"] = Color.Olive,
        ["DARKGREEN"] = Color.DarkGreen,
        ["DARKRED"] = Color.DarkRed,
        ["DARKBROWN"] = new Color(255, 100, 60, 30),
        ["PURPLE"] = Color.Purple,
        ["DARKGRAY"] = new Color(255, 140, 140, 140),
        ["DARKGREY"] = new Color(255, 140, 140, 140),
        ["CYAN"] = Color.Cyan,
        ["ICE"] = new Color(255, 160, 220, 255),
        ["FIRE"] = new Color(255, 255, 100, 30),
        ["SAPPHIRE"] = new Color(255, 80, 120, 255),
        ["TEAL"] = new Color(255, 64, 192, 192)
    };

    private static string IntToCachedString(int value) =>
        (uint)value < (uint)s_smallIntStrings.Length ? s_smallIntStrings[value] : value.ToString(CultureInfo.InvariantCulture);

    public List<SBarDrawCmd> FullscreenCommands { get; } = [];
    public List<SBarDrawCmd> NormalCommands { get; } = [];
    public List<SBarDrawCmd> InventoryCommands { get; } = [];
    public List<SBarDrawCmd> InventoryFullscreenCommands { get; } = [];

    public int Height { get; private set; } = 32;
    public int ResolutionWidth { get; private set; }
    public int ResolutionHeight { get; private set; }
    public bool MonospaceFonts { get; private set; }
    public char MonospaceChar { get; private set; } = '0';
    public bool FullscreenOffsets { get; private set; }

    public bool HasFullscreen => FullscreenCommands.Count > 0;
    private HudOccupiedRegions m_lastOccupiedRegions;
    public HudOccupiedRegions LastOccupiedRegions => m_lastOccupiedRegions;
    public bool LastRenderedVisorOverlay { get; private set; }
    public bool HasNormal => NormalCommands.Count > 0;
    public bool HasInventoryBar => InventoryCommands.Count > 0 || InventoryFullscreenCommands.Count > 0;

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string kw = parser.ConsumeString();
            if (kw.Equals("height", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ReadStatementTokens(parser);
                if (tokens.Count >= 1)
                {
                    int h = ParseInt(tokens[0], 32);
                    if (h >= 0 && h <= 200)
                        Height = h;
                }
            }
            else if (kw.Equals("resolution", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ReadStatementTokens(parser);
                if (tokens.Count >= 2)
                {
                    int rw = ParseInt(tokens[0]);
                    int rh = ParseInt(tokens[1]);
                    if (rw > 0 && rh > 0)
                    {
                        ResolutionWidth = rw;
                        ResolutionHeight = rh;
                    }
                }
            }
            else if (kw.Equals("monospacefonts", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ReadStatementTokens(parser);
                if (tokens.Count >= 1)
                    MonospaceFonts = tokens[0].Equals("true", StringComparison.OrdinalIgnoreCase) || tokens[0] == "1";
                if (tokens.Count >= 2 && tokens[1].Length > 0)
                    MonospaceChar = tokens[1][0];
            }
            else if (kw.Equals("statusbar", StringComparison.OrdinalIgnoreCase))
            {
                if (parser.IsDone()) break;
                string barType = parser.ConsumeString().TrimEnd(',');
                bool hasFullscreenOffsets = false;
                while (!parser.IsDone() && !parser.Peek('{'))
                {
                    string flag = parser.ConsumeString().TrimEnd(',');
                    if (flag.Equals("fullscreenoffsets", StringComparison.OrdinalIgnoreCase))
                        hasFullscreenOffsets = true;
                }

                var condStack = new List<SBarCondition>();
                if (barType.Equals("fullscreen", StringComparison.OrdinalIgnoreCase))
                {
                    FullscreenCommands.Clear();
                    FullscreenOffsets = hasFullscreenOffsets;
                    ParseBlock(parser, FullscreenCommands, condStack);
                }
                else if (barType.Equals("normal", StringComparison.OrdinalIgnoreCase))
                {
                    NormalCommands.Clear();
                    ParseBlock(parser, NormalCommands, condStack);
                }
                else if (barType.Equals("inventory", StringComparison.OrdinalIgnoreCase))
                {
                    InventoryCommands.Clear();
                    ParseBlock(parser, InventoryCommands, condStack);
                }
                else if (barType.Equals("inventoryfullscreen", StringComparison.OrdinalIgnoreCase))
                {
                    InventoryFullscreenCommands.Clear();
                    ParseBlock(parser, InventoryFullscreenCommands, condStack);
                }
                else
                {
                    SkipBraceBlock(parser);
                }
            }
            else if (parser.Peek('{'))
            {
                SkipBraceBlock(parser);
            }
            else
            {
                // Skip other top-level directives (base, interpolatehealth, completeborder, mugshot, etc.)
                while (!parser.IsDone() && !parser.Peek(';') && !parser.Peek('{'))
                    parser.ConsumeString();
                if (!parser.IsDone() && parser.Peek('{'))
                    SkipBraceBlock(parser);
                else
                    parser.ConsumeIf(";");
            }
        }
    }

    private static void ParseBlock(SimpleParser parser, List<SBarDrawCmd> output, List<SBarCondition> condStack)
    {
        if (!parser.ConsumeIf("{"))
            return;

        SBarCondition? lastCondition = null;
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string kw = parser.ConsumeString();
            if (kw.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                if (lastCondition != null)
                {
                    var negated = lastCondition.Negate();
                    condStack.Add(negated);
                    ParseBlock(parser, output, condStack);
                    condStack.RemoveAt(condStack.Count - 1);
                    lastCondition = null;
                }
                else
                {
                    SkipBraceBlock(parser);
                }
                continue;
            }

            if (TryParseConditionHeader(parser, kw, out var cond))
            {
                condStack.Add(cond);
                ParseBlock(parser, output, condStack);
                condStack.RemoveAt(condStack.Count - 1);
                lastCondition = cond;
                continue;
            }

            lastCondition = null;

            if (kw.Equals("drawimage", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawImage(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawnumber", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawNumber(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawstring", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawString(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawbar", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawBar(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawmugshot", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ReadStatementTokens(parser);
                if (tokens.Count >= 3)
                {
                    var cmd = CreateCommand(SBarDrawKind.MugShot, condStack);
                    cmd.X = ParseInt(tokens[^2]);
                    cmd.Y = ParseInt(tokens[^1]);
                    output.Add(cmd);
                }
            }
            else if (kw.Equals("drawkeybar", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawKeyBar(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawswitchableimage", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawSwitchableImage(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawselectedinventory", StringComparison.OrdinalIgnoreCase))
            {
                var cmd = ParseDrawSelectedInventory(parser, condStack);
                if (cmd != null)
                    output.Add(cmd);
            }
            else if (kw.Equals("drawinventorybar", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ReadStatementTokens(parser);
                var cmd = CreateCommand(SBarDrawKind.InventoryBar, condStack);
                if (tokens.Count >= 2)
                {
                    // Last two numeric tokens are usually X, Y
                    for (int i = tokens.Count - 1; i >= 1; i--)
                    {
                        if (TryParseInt(tokens[i], out int y) && TryParseInt(tokens[i - 1], out int x))
                        {
                            cmd.X = x;
                            cmd.Y = y;
                            break;
                        }
                    }
                }
                output.Add(cmd);
            }
            else
            {
                // Skip unknown statement or block cleanly
                while (!parser.IsDone() && !parser.Peek(';') && !parser.Peek('{') && !parser.Peek('}'))
                    parser.ConsumeString();
                if (!parser.IsDone() && parser.Peek('{'))
                    SkipBraceBlock(parser);
                else
                    parser.ConsumeIf(";");
            }
        }
        parser.ConsumeIf("}");
    }

    private static bool TryParseConditionHeader(SimpleParser parser, string kw, out SBarCondition cond)
    {
        cond = null!;
        if (kw.Equals("ifCVarInt", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            bool negated = false;
            int idx = 0;
            if (idx < args.Count && args[idx].Equals("not", StringComparison.OrdinalIgnoreCase))
            {
                negated = true;
                idx++;
            }
            string cvar = idx < args.Count ? args[idx++] : string.Empty;
            int val = idx < args.Count ? ParseInt(args[idx++], 1) : 1;
            var op = SBarCompareOp.Equal;
            if (idx < args.Count)
            {
                op = args[idx] switch
                {
                    "!=" => SBarCompareOp.NotEqual,
                    "<" => SBarCompareOp.Less,
                    "<=" => SBarCompareOp.LessOrEqual,
                    ">" => SBarCompareOp.Greater,
                    ">=" => SBarCompareOp.GreaterOrEqual,
                    _ => SBarCompareOp.Equal
                };
            }
            cond = new SBarCondition { Kind = SBarConditionKind.CVarInt, Negated = negated, Name = cvar, IntValue = val, CompareOp = op };
            return true;
        }

        if (kw.Equals("ifCVarBool", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            bool negated = false;
            int idx = 0;
            if (idx < args.Count && args[idx].Equals("not", StringComparison.OrdinalIgnoreCase))
            {
                negated = true;
                idx++;
            }
            string cvar = idx < args.Count ? args[idx] : string.Empty;
            cond = new SBarCondition { Kind = SBarConditionKind.CVarBool, Negated = negated, Name = cvar };
            return true;
        }

        if (kw.Equals("usesammo", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            cond = new SBarCondition { Kind = SBarConditionKind.UsesAmmo, Negated = ContainsToken(args, "not") };
            return true;
        }

        if (kw.Equals("usessecondaryammo", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            cond = new SBarCondition { Kind = SBarConditionKind.UsesSecondaryAmmo, Negated = ContainsToken(args, "not") };
            return true;
        }

        if (kw.Equals("inventorybarnotvisible", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            cond = new SBarCondition { Kind = SBarConditionKind.InventoryBarNotVisible, Negated = ContainsToken(args, "not") };
            return true;
        }

        if (kw.Equals("gamemode", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            cond = new SBarCondition { Kind = SBarConditionKind.GameMode, Names = args };
            return true;
        }

        if (kw.Equals("ininventory", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            bool negated = false;
            int idx = 0;
            if (idx < args.Count && args[idx].Equals("not", StringComparison.OrdinalIgnoreCase))
            {
                negated = true;
                idx++;
            }
            string item = idx < args.Count ? args[idx++] : string.Empty;
            int amt = idx < args.Count ? ParseInt(args[idx], 1) : 1;
            cond = new SBarCondition { Kind = SBarConditionKind.InInventory, Negated = negated, Name = item, IntValue = Math.Max(1, amt) };
            return true;
        }

        if (kw.Equals("isselected", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            bool negated = false;
            if (args.Count > 0 && args[0].Equals("not", StringComparison.OrdinalIgnoreCase))
            {
                negated = true;
                args.RemoveAt(0);
            }
            cond = new SBarCondition { Kind = SBarConditionKind.IsSelected, Negated = negated, Names = args };
            return true;
        }

        if (kw.Equals("weaponammo", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            bool negated = false;
            if (args.Count > 0 && args[0].Equals("not", StringComparison.OrdinalIgnoreCase))
            {
                negated = true;
                args.RemoveAt(0);
            }
            cond = new SBarCondition { Kind = SBarConditionKind.WeaponAmmo, Negated = negated, Names = args };
            return true;
        }

        if (kw.Equals("ifhealth", StringComparison.OrdinalIgnoreCase) || kw.Equals("ifarmor", StringComparison.OrdinalIgnoreCase))
        {
            var args = ReadHeaderTokens(parser);
            bool negated = false;
            int idx = 0;
            if (idx < args.Count && args[idx].Equals("not", StringComparison.OrdinalIgnoreCase))
            {
                negated = true;
                idx++;
            }
            int threshold = 0;
            bool isPercent = false;
            if (idx < args.Count)
            {
                string valTok = args[idx++];
                if (valTok.EndsWith('%'))
                {
                    isPercent = true;
                    valTok = valTok[..^1];
                }
                threshold = ParseInt(valTok);
            }
            if (idx < args.Count && args[idx] == "%")
                isPercent = true;

            cond = new SBarCondition
            {
                Kind = kw.Equals("ifhealth", StringComparison.OrdinalIgnoreCase) ? SBarConditionKind.IfHealth : SBarConditionKind.IfArmor,
                Negated = negated,
                IntValue = threshold,
                IsPercent = isPercent
            };
            return true;
        }

        return false;
    }

    private static SBarDrawCmd CreateCommand(SBarDrawKind kind, List<SBarCondition> condStack)
    {
        var cmd = new SBarDrawCmd { Kind = kind };
        if (condStack.Count > 0)
        {
            cmd.Conditions = [.. condStack];
            for (int i = condStack.Count - 1; i >= 0; i--)
            {
                if (condStack[i].Kind == SBarConditionKind.CVarInt && !condStack[i].Negated && condStack[i].CompareOp == SBarCompareOp.Equal)
                {
                    cmd.ConditionCVar = condStack[i].Name;
                    cmd.ConditionValue = condStack[i].IntValue;
                    break;
                }
            }
        }
        return cmd;
    }

    private static SBarDrawCmd? ParseDrawImage(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = ReadStatementTokens(parser);
        if (tokens.Count < 3)
            return null;

        int idx = 0;
        if (tokens[idx].Equals("translatable", StringComparison.OrdinalIgnoreCase))
            idx++;
        if (idx + 2 >= tokens.Count)
            return null;

        var cmd = CreateCommand(SBarDrawKind.Image, condStack);
        cmd.ImageOrValue = tokens[idx++];
        cmd.X = ParseInt(tokens[idx++]);
        cmd.Y = ParseInt(tokens[idx++]);

        for (; idx < tokens.Count; idx++)
        {
            string t = tokens[idx];
            if (t.Equals("centerbottom", StringComparison.OrdinalIgnoreCase))
                cmd.CenterBottom = true;
            else if (t.Equals("center", StringComparison.OrdinalIgnoreCase))
                cmd.Center = true;
            else if (t.Equals("forcescale", StringComparison.OrdinalIgnoreCase))
                cmd.ForceScale = true;
            else if (TryParseInt(t, out int num))
            {
                if (cmd.Width == 0) cmd.Width = num;
                else if (cmd.Height == 0) cmd.Height = num;
            }
        }
        return cmd;
    }

    private static SBarDrawCmd? ParseDrawNumber(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = ReadStatementTokens(parser);
        if (tokens.Count < 6)
            return null;

        var cmd = CreateCommand(SBarDrawKind.Number, condStack);
        cmd.Digits = Math.Max(1, ParseInt(tokens[0], 3));
        cmd.FontName = tokens[1];
        cmd.ColorName = tokens[2];
        cmd.ImageOrValue = tokens[3];

        int idx = 4;
        // Handle 2-token value expressions: `ammo <type>`, `ammocapacity <type>`, `globalvar <n>`, `globalarray <n>`
        if ((cmd.ImageOrValue.Equals("ammo", StringComparison.OrdinalIgnoreCase) ||
             cmd.ImageOrValue.Equals("ammocapacity", StringComparison.OrdinalIgnoreCase) ||
             cmd.ImageOrValue.Equals("globalvar", StringComparison.OrdinalIgnoreCase) ||
             cmd.ImageOrValue.Equals("globalarray", StringComparison.OrdinalIgnoreCase)) &&
            idx < tokens.Count)
        {
            cmd.SecondaryImageOrValue = tokens[idx++];
        }

        // Parse optional flags before X, Y coordinates
        while (idx < tokens.Count && !TryParseInt(tokens[idx], out _))
        {
            string flag = tokens[idx++];
            if (flag.Equals("whennotzero", StringComparison.OrdinalIgnoreCase))
                cmd.WhenNotZero = true;
            else if (flag.Equals("drawshadow", StringComparison.OrdinalIgnoreCase))
            {
                cmd.DrawShadow = true;
                // Optional drawshadow(x, y) parameters
                if (idx < tokens.Count && tokens[idx] == "(")
                    SkipParenGroup(tokens, ref idx);
            }
            else if (flag.Equals("fillzeros", StringComparison.OrdinalIgnoreCase))
                cmd.FillZeros = true;
            else if (flag.Equals("alignment", StringComparison.OrdinalIgnoreCase))
            {
                if (idx < tokens.Count && tokens[idx] == "(") idx++;
                if (idx < tokens.Count)
                {
                    string a = tokens[idx++].Trim('(', ')');
                    if (a.Equals("left", StringComparison.OrdinalIgnoreCase)) cmd.Alignment = SBarAlign.Left;
                    else if (a.Equals("center", StringComparison.OrdinalIgnoreCase)) cmd.Alignment = SBarAlign.Center;
                    else if (a.Equals("right", StringComparison.OrdinalIgnoreCase)) cmd.Alignment = SBarAlign.Right;
                }
                if (idx < tokens.Count && tokens[idx] == ")") idx++;
            }
            else if (flag.Equals("interpolate", StringComparison.OrdinalIgnoreCase) && idx < tokens.Count && tokens[idx] == "(")
            {
                SkipParenGroup(tokens, ref idx);
            }
        }

        if (idx + 1 < tokens.Count)
        {
            cmd.X = ParseInt(tokens[idx++]);
            cmd.Y = ParseInt(tokens[idx++]);
        }

        if (idx < tokens.Count && TryParseInt(tokens[idx], out int spacing))
        {
            cmd.Spacing = spacing;
            idx++;
        }

        if (idx + 1 < tokens.Count && TryParseInt(tokens[idx + 1], out int lowVal))
        {
            cmd.LowColorName = tokens[idx];
            cmd.LowValue = lowVal;
            idx += 2;
        }

        if (idx + 1 < tokens.Count && TryParseInt(tokens[idx + 1], out int highVal))
        {
            cmd.HighColorName = tokens[idx];
            cmd.HighValue = highVal;
        }

        return cmd;
    }

    private static SBarDrawCmd? ParseDrawString(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = ReadStatementTokens(parser);
        if (tokens.Count < 5)
            return null;

        var cmd = CreateCommand(SBarDrawKind.String, condStack);
        cmd.FontName = tokens[0];
        cmd.ColorName = tokens[1];
        cmd.ImageOrValue = tokens[2];
        cmd.X = ParseInt(tokens[3]);
        cmd.Y = ParseInt(tokens[4]);

        for (int i = 5; i < tokens.Count; i++)
        {
            string t = tokens[i];
            if (t.Equals("drawshadow", StringComparison.OrdinalIgnoreCase))
                cmd.DrawShadow = true;
            else if (t.Equals("alignment", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                string a = tokens[++i].Trim('(', ')');
                if (a.Equals("left", StringComparison.OrdinalIgnoreCase)) cmd.Alignment = SBarAlign.Left;
                else if (a.Equals("center", StringComparison.OrdinalIgnoreCase)) cmd.Alignment = SBarAlign.Center;
                else if (a.Equals("right", StringComparison.OrdinalIgnoreCase)) cmd.Alignment = SBarAlign.Right;
            }
        }
        return cmd;
    }

    private static SBarDrawCmd? ParseDrawBar(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = ReadStatementTokens(parser);
        if (tokens.Count < 6)
            return null;

        var cmd = CreateCommand(SBarDrawKind.Bar, condStack);
        cmd.ImageOrValue = tokens[0];          // foreground (full) image
        cmd.SecondaryImageOrValue = tokens[1]; // background (empty) image
        string valExpr = tokens[2];
        int idx = 3;
        if (valExpr.Equals("ammo", StringComparison.OrdinalIgnoreCase) && idx < tokens.Count)
            valExpr = "ammo:" + tokens[idx++];
        cmd.FontName = valExpr; // reuse FontName slot to hold bar value expression

        while (idx < tokens.Count && !TryParseInt(tokens[idx], out _))
        {
            string flag = tokens[idx++];
            if (flag.Equals("vertical", StringComparison.OrdinalIgnoreCase))
                cmd.Vertical = true;
            else if (flag.Equals("reverse", StringComparison.OrdinalIgnoreCase))
                cmd.Reverse = true;
            else if (flag.Equals("interpolate", StringComparison.OrdinalIgnoreCase) && idx < tokens.Count && tokens[idx] == "(")
                SkipParenGroup(tokens, ref idx);
        }

        if (idx + 1 < tokens.Count)
        {
            cmd.X = ParseInt(tokens[idx++]);
            cmd.Y = ParseInt(tokens[idx++]);
        }
        return cmd;
    }

    private static SBarDrawCmd? ParseDrawKeyBar(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = ReadStatementTokens(parser);
        var cmd = CreateCommand(SBarDrawKind.KeyBar, condStack);
        cmd.Digits = tokens.Count > 0 ? Math.Max(1, ParseInt(tokens[0], 6)) : 6;

        int idx = 1;
        while (idx < tokens.Count)
        {
            string t = tokens[idx];
            if (t.Equals("vertical", StringComparison.OrdinalIgnoreCase))
            {
                cmd.Vertical = true;
                idx++;
            }
            else if (t.Equals("horizontal", StringComparison.OrdinalIgnoreCase))
            {
                cmd.Vertical = false;
                idx++;
            }
            else if (t.Equals("reverserows", StringComparison.OrdinalIgnoreCase))
            {
                cmd.Reverse = true;
                idx++;
            }
            else if (t.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                idx++;
            }
            else if (TryParseInt(t, out int x) && idx + 1 < tokens.Count && TryParseInt(tokens[idx + 1], out int y))
            {
                // Skip optional numeric row-size before x, y if followed by 2+ ints
                if (idx + 2 < tokens.Count && TryParseInt(tokens[idx + 2], out int nextY) &&
                    !tokens[idx - 1].Equals("auto", StringComparison.OrdinalIgnoreCase) &&
                    (idx + 3 >= tokens.Count || !TryParseInt(tokens[idx + 3], out _)))
                {
                    cmd.X = y;
                    cmd.Y = nextY;
                    idx += 3;
                }
                else
                {
                    cmd.X = x;
                    cmd.Y = y;
                    idx += 2;
                    if (idx < tokens.Count && TryParseInt(tokens[idx], out int rowSp))
                    {
                        cmd.RowSpacing = rowSp;
                        idx++;
                    }
                    if (idx < tokens.Count && TryParseInt(tokens[idx], out int colSp))
                    {
                        cmd.ColSpacing = colSp;
                        idx++;
                    }
                }
                break;
            }
            else
            {
                idx++;
            }
        }
        return cmd;
    }

    private static SBarDrawCmd? ParseDrawSwitchableImage(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = ReadStatementTokens(parser);
        if (tokens.Count < 5)
            return null;

        var cmd = CreateCommand(SBarDrawKind.SwitchableImage, condStack);
        int idx = 0;

        if (tokens[idx].Equals("keyslot", StringComparison.OrdinalIgnoreCase))
        {
            cmd.SwitchMode = "keyslot";
            idx++;
            if (idx < tokens.Count)
                cmd.SwitchSlot1 = ParseInt(tokens[idx++]);
            if (idx < tokens.Count && (tokens[idx] == "&&" || tokens[idx] == "&"))
            {
                idx++;
                if (idx < tokens.Count && tokens[idx] == "&") idx++;
                if (idx < tokens.Count)
                    cmd.SwitchSlot2 = ParseInt(tokens[idx++]);
            }
        }
        else if (tokens[idx].Equals("weaponslot", StringComparison.OrdinalIgnoreCase))
        {
            cmd.SwitchMode = "weaponslot";
            idx++;
            if (idx < tokens.Count)
                cmd.SwitchSlot1 = ParseInt(tokens[idx++]);
        }
        else if (tokens[idx].Equals("invulnerable", StringComparison.OrdinalIgnoreCase))
        {
            cmd.SwitchMode = "invulnerable";
            idx++;
        }
        else
        {
            cmd.SwitchMode = "item";
            cmd.SwitchItem1 = tokens[idx++];
            if (idx < tokens.Count && (tokens[idx] == "&&" || tokens[idx] == "&"))
            {
                idx++;
                if (idx < tokens.Count && tokens[idx] == "&") idx++;
                if (idx < tokens.Count)
                    cmd.SwitchItem2 = tokens[idx++];
            }
        }

        // Collect image names up to the numeric X, Y coordinates
        var images = new List<string>(4);
        while (idx < tokens.Count && !TryParseInt(tokens[idx], out _))
            images.Add(tokens[idx++]);

        cmd.SwitchImages = images;
        if (idx + 1 < tokens.Count)
        {
            cmd.X = ParseInt(tokens[idx++]);
            cmd.Y = ParseInt(tokens[idx++]);
        }

        for (; idx < tokens.Count; idx++)
        {
            if (tokens[idx].Equals("center", StringComparison.OrdinalIgnoreCase))
                cmd.Center = true;
            else if (tokens[idx].Equals("centerbottom", StringComparison.OrdinalIgnoreCase))
                cmd.CenterBottom = true;
        }

        return images.Count >= 2 ? cmd : null;
    }

    private static SBarDrawCmd? ParseDrawSelectedInventory(SimpleParser parser, List<SBarCondition> condStack)
    {
        var tokens = new List<string>();
        while (!parser.IsDone() && !parser.Peek(';') && !parser.Peek('{') && !parser.Peek('}'))
        {
            if (parser.ConsumeIf(","))
                continue;
            string t = parser.ConsumeString().TrimEnd(',');
            if (!string.IsNullOrEmpty(t))
                tokens.Add(t);
        }

        var cmd = CreateCommand(SBarDrawKind.SelectedInventory, condStack);
        int idx = 0;
        while (idx < tokens.Count)
        {
            string t = tokens[idx];
            if (t.Equals("centerbottom", StringComparison.OrdinalIgnoreCase)) { cmd.CenterBottom = true; idx++; }
            else if (t.Equals("center", StringComparison.OrdinalIgnoreCase)) { cmd.Center = true; idx++; }
            else if (t.Equals("drawshadow", StringComparison.OrdinalIgnoreCase)) { cmd.DrawShadow = true; idx++; }
            else if (t.Equals("alwaysshowcounter", StringComparison.OrdinalIgnoreCase)) { cmd.AlwaysShowCounter = true; idx++; }
            else if (t.Equals("alternateonempty", StringComparison.OrdinalIgnoreCase)) { cmd.AlternateOnEmpty = true; idx++; }
            else if (t.Equals("artiflash", StringComparison.OrdinalIgnoreCase) || t.Equals("itemflash", StringComparison.OrdinalIgnoreCase)) { idx++; }
            else break;
        }

        if (idx < tokens.Count)
            cmd.FontName = tokens[idx++];
        if (idx + 1 < tokens.Count)
        {
            cmd.X = ParseInt(tokens[idx++]);
            cmd.Y = ParseInt(tokens[idx++]);
        }
        if (idx + 1 < tokens.Count && TryParseInt(tokens[idx], out int cx) && TryParseInt(tokens[idx + 1], out int cy))
        {
            cmd.CounterX = cx;
            cmd.CounterY = cy;
            idx += 2;
        }
        else
        {
            cmd.CounterX = cmd.X + 30;
            cmd.CounterY = cmd.Y + 24;
        }
        if (idx < tokens.Count)
            cmd.ColorName = tokens[idx];

        if (!parser.IsDone() && parser.Peek('{'))
        {
            cmd.AlternateCommands = [];
            ParseBlock(parser, cmd.AlternateCommands, []);
        }
        else
        {
            parser.ConsumeIf(";");
        }
        return cmd;
    }

    private static List<string> ReadHeaderTokens(SimpleParser parser)
    {
        var list = new List<string>();
        while (!parser.IsDone() && !parser.Peek('{') && !parser.Peek(';') && !parser.Peek('}'))
        {
            if (parser.ConsumeIf(","))
                continue;
            string t = parser.ConsumeString().TrimEnd(',');
            if (!string.IsNullOrEmpty(t))
                list.Add(t);
        }
        return list;
    }

    private static List<string> ReadStatementTokens(SimpleParser parser)
    {
        var list = new List<string>();
        while (!parser.IsDone() && !parser.Peek(';') && !parser.Peek('}'))
        {
            if (parser.ConsumeIf(","))
                continue;
            string t = parser.ConsumeString().TrimEnd(',');
            if (!string.IsNullOrEmpty(t))
                list.Add(t);
        }
        parser.ConsumeIf(";");
        return list;
    }

    private static void SkipParenGroup(List<string> tokens, ref int idx)
    {
        if (idx < tokens.Count && tokens[idx] == "(")
        {
            idx++;
            while (idx < tokens.Count && tokens[idx] != ")")
                idx++;
            if (idx < tokens.Count && tokens[idx] == ")")
                idx++;
        }
    }

    private static bool ContainsToken(List<string> list, string target)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Equals(target, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool TryParseInt(string s, out int v) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);

    private static int ParseInt(string s, int fallback = 0) =>
        TryParseInt(s, out int v) ? v : fallback;

    private static void SkipBraceBlock(SimpleParser parser)
    {
        if (!parser.ConsumeIf("{")) return;
        int depth = 1;
        while (!parser.IsDone() && depth > 0)
        {
            string t = parser.ConsumeString();
            if (t == "{") depth++;
            else if (t == "}") depth--;
        }
    }

    public void RenderVisorOnly(
        IHudRenderContext hud,
        IWorld world,
        Player player,
        double hudScale,
        bool includeMugShot = true,
        int viewHeight = -1)
    {
        int w = hud.Dimension.Width;
        int h = hud.Dimension.Height;
        int drawH = (viewHeight > 0 && viewHeight < h) ? viewHeight : h;
        LastRenderedVisorOverlay = false;
        double scale = ResolveScale(hudScale, w, drawH);

        int overlayW = ResolutionWidth;
        int overlayH = ResolutionHeight;

        for (int i = 0; i < FullscreenCommands.Count; i++)
        {
            var cmd = FullscreenCommands[i];
            if (cmd.ConditionCVar == null || !EvaluateConditions(cmd, world, player))
                continue;

            if (cmd.Kind == SBarDrawKind.Image && cmd.ForceScale && cmd.X == 0 && cmd.Y == 0 && cmd.Width >= 320 && cmd.Height >= 200)
            {
                overlayW = cmd.Width;
                overlayH = cmd.Height;
                RenderImageFullscreen(hud, world, player, cmd, w, drawH, scale, recordBounds: false);
            }
            else if (includeMugShot && cmd.Kind == SBarDrawKind.MugShot)
            {
                RenderMugShotFullscreen(hud, player, cmd, w, drawH, scale, overlayW, overlayH, recordBounds: false);
            }
        }
    }

    public void RenderFullscreen(IHudRenderContext hud, IWorld world, Player player, double hudScale = 0)
    {
        int w = hud.Dimension.Width;
        int h = hud.Dimension.Height;
        m_lastOccupiedRegions = HudOccupiedRegions.Empty(h);
        LastRenderedVisorOverlay = false;

        if (!FullscreenOffsets)
        {
            int virtW = ResolutionWidth > 0 ? ResolutionWidth : 320;
            int virtH = ResolutionHeight > 0 ? ResolutionHeight : 200;
            hud.PushVirtualDimension((virtW, virtH), ResolutionScale.Center, Constants.DoomVirtualAspectRatio);
            try
            {
                ExecuteCommandListNormal(FullscreenCommands, hud, world, player, virtW);
            }
            finally
            {
                hud.PopVirtualDimension();
            }
            return;
        }

        double scale = ResolveScale(hudScale, w, h);

        int overlayW = ResolutionWidth;
        int overlayH = ResolutionHeight;

        ExecuteCommandListFullscreen(FullscreenCommands, hud, world, player, w, h, scale, ref overlayW, ref overlayH);
    }

    public void RenderNormal(IHudRenderContext hud, IWorld world, Player player)
    {
        if (NormalCommands.Count == 0)
            return;

        int screenW = hud.Dimension.Width;
        int screenH = hud.Dimension.Height;
        int virtW = ResolutionWidth > 0 ? ResolutionWidth : 320;
        int virtH = ResolutionHeight > 0 ? ResolutionHeight : 200;

        // Classic Doom 4:3 pixel-aspect-ratio virtual mapping centered horizontally
        double viewWidth = screenH * Constants.DoomVirtualAspectRatio;
        double scaleX = viewWidth / virtW;
        double scaleY = screenH / (double)virtH;
        double ofsX = (screenW - virtW * scaleX) * 0.5;

        // Fill widescreen side gutters behind the status bar band using BorderFlat
        if (ofsX > 0.5 && Height > 0)
        {
            int barTop = Math.Clamp((int)Math.Floor((virtH - Height) * scaleY), 0, screenH);
            int leftW = (int)Math.Ceiling(ofsX);
            int rightX = (int)Math.Floor(screenW - ofsX);
            string borderFlat = !string.IsNullOrEmpty(world.GameInfo.BorderFlat) ? world.GameInfo.BorderFlat : "GRNROCK";
            if (hud.Textures.TryGet(borderFlat, out var flatHandle, ResourceNamespace.Flats) ||
                hud.Textures.TryGet(borderFlat, out flatHandle, ResourceNamespace.Undefined))
            {
                int tileW = Math.Max(16, (int)Math.Round(flatHandle.Dimension.Width * scaleX));
                int tileH = Math.Max(16, (int)Math.Round(flatHandle.Dimension.Height * scaleY));
                for (int ty = barTop; ty < screenH; ty += tileH)
                {
                    for (int tx = 0; tx < leftW; tx += tileW)
                        hud.Image(borderFlat, new HudBox((tx, ty), (Math.Min(leftW, tx + tileW), Math.Min(screenH, ty + tileH))), resourceNamespace: ResourceNamespace.Flats);
                    for (int tx = rightX; tx < screenW; tx += tileW)
                        hud.Image(borderFlat, new HudBox((tx, ty), (Math.Min(screenW, tx + tileW), Math.Min(screenH, ty + tileH))), resourceNamespace: ResourceNamespace.Flats);
                }
            }
            else
            {
                hud.FillBox(new HudBox((0, barTop), (leftW, screenH)), Color.Black);
                hud.FillBox(new HudBox((rightX, barTop), (screenW, screenH)), Color.Black);
            }
        }

        // Render all status bar graphics and text in the same 4:3 Doom virtual coordinate space
        // so text glyphs receive the exact same horizontal aspect scaling as STBAR/STARMS patches.
        hud.PushVirtualDimension((virtW, virtH), ResolutionScale.Center, Constants.DoomVirtualAspectRatio);
        try
        {
            ExecuteCommandListNormal(NormalCommands, hud, world, player, virtW);
        }
        finally
        {
            hud.PopVirtualDimension();
        }
    }

    private void ExecuteCommandListFullscreen(
        List<SBarDrawCmd> commands, IHudRenderContext hud, IWorld world, Player player,
        int w, int h, double scale, ref int overlayW, ref int overlayH)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (!EvaluateConditions(cmd, world, player))
                continue;

            switch (cmd.Kind)
            {
                case SBarDrawKind.Image:
                    if (cmd.ForceScale && cmd.X == 0 && cmd.Y == 0 && cmd.Width >= 320 && cmd.Height >= 200)
                    {
                        overlayW = cmd.Width;
                        overlayH = cmd.Height;
                    }
                    RenderImageFullscreen(hud, world, player, cmd, w, h, scale);
                    break;
                case SBarDrawKind.Number:
                    RenderNumberFullscreen(hud, world, player, cmd, w, h, scale);
                    break;
                case SBarDrawKind.String:
                    RenderStringFullscreen(hud, world, player, cmd, w, h, scale);
                    break;
                case SBarDrawKind.Bar:
                    RenderBarFullscreen(hud, world, player, cmd, w, h, scale);
                    break;
                case SBarDrawKind.MugShot:
                    RenderMugShotFullscreen(hud, player, cmd, w, h, scale, overlayW, overlayH);
                    break;
                case SBarDrawKind.KeyBar:
                    RenderKeysFullscreen(hud, player, cmd, w, h, scale);
                    break;
                case SBarDrawKind.SwitchableImage:
                    RenderSwitchableImageFullscreen(hud, world, player, cmd, w, h, scale);
                    break;
                case SBarDrawKind.SelectedInventory:
                    if (cmd.AlternateOnEmpty && cmd.AlternateCommands != null)
                        ExecuteCommandListFullscreen(cmd.AlternateCommands, hud, world, player, w, h, scale, ref overlayW, ref overlayH);
                    break;
            }
        }
    }

    private static void ExecuteCommandListNormal(
        List<SBarDrawCmd> commands, IHudRenderContext hud, IWorld world, Player player, int virtW)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (!EvaluateConditions(cmd, world, player))
                continue;

            switch (cmd.Kind)
            {
                case SBarDrawKind.Image:
                    RenderImageNormal(hud, world, player, cmd, virtW);
                    break;
                case SBarDrawKind.Number:
                    RenderNumberNormal(hud, world, player, cmd);
                    break;
                case SBarDrawKind.String:
                    RenderStringNormal(hud, world, player, cmd);
                    break;
                case SBarDrawKind.Bar:
                    RenderBarNormal(hud, world, player, cmd);
                    break;
                case SBarDrawKind.MugShot:
                    RenderMugShotNormal(hud, player, cmd);
                    break;
                case SBarDrawKind.SwitchableImage:
                    RenderSwitchableImageNormal(hud, player, cmd);
                    break;
                case SBarDrawKind.SelectedInventory:
                    if (cmd.AlternateOnEmpty && cmd.AlternateCommands != null)
                        ExecuteCommandListNormal(cmd.AlternateCommands, hud, world, player, virtW);
                    break;
            }
        }
    }

    public static bool EvaluateConditions(SBarDrawCmd cmd, IWorld world, Player player)
    {
        if (cmd.Conditions == null || cmd.Conditions.Count == 0)
            return true;

        for (int i = 0; i < cmd.Conditions.Count; i++)
        {
            if (!EvaluateSingleCondition(cmd.Conditions[i], world, player))
                return false;
        }
        return true;
    }

    private static bool EvaluateSingleCondition(SBarCondition cond, IWorld world, Player player)
    {
        bool result = cond.Kind switch
        {
            SBarConditionKind.CVarInt => CompareInt(ReadCVarInt(world, cond.Name), cond.IntValue, cond.CompareOp),
            SBarConditionKind.CVarBool => ReadCVarInt(world, cond.Name) != 0,
            SBarConditionKind.UsesAmmo => !string.IsNullOrEmpty(GetPrimaryAmmoType(player)),
            SBarConditionKind.UsesSecondaryAmmo => !string.IsNullOrEmpty(GetSecondaryAmmoType(player)),
            SBarConditionKind.InventoryBarNotVisible => true,
            SBarConditionKind.InInventory => player.Inventory.Amount(cond.Name) >= cond.IntValue,
            SBarConditionKind.IsSelected => CheckSelectedWeapon(player, cond.Names),
            SBarConditionKind.WeaponAmmo => CheckWeaponAmmo(player, cond.Names),
            SBarConditionKind.IfHealth => CheckThreshold(player.Health, Math.Max(1, player.Properties.Health), cond.IntValue, cond.IsPercent),
            SBarConditionKind.IfArmor => CheckThreshold(player.Armor, 100, cond.IntValue, cond.IsPercent),
            SBarConditionKind.GameMode => CheckGameMode(cond.Names),
            _ => true
        };
        return cond.Negated ? !result : result;
    }

    private static bool CompareInt(int actual, int expected, SBarCompareOp op) => op switch
    {
        SBarCompareOp.NotEqual => actual != expected,
        SBarCompareOp.Less => actual < expected,
        SBarCompareOp.LessOrEqual => actual <= expected,
        SBarCompareOp.Greater => actual > expected,
        SBarCompareOp.GreaterOrEqual => actual >= expected,
        _ => actual == expected
    };

    private static bool CheckThreshold(int value, int maxVal, int threshold, bool isPercent) =>
        isPercent ? (value * 100 >= threshold * maxVal) : (value >= threshold);

    private static bool CheckSelectedWeapon(Player player, List<string>? names)
    {
        if (player.Weapon == null || names == null)
            return false;
        string wName = player.Weapon.Definition.Name;
        for (int i = 0; i < names.Count; i++)
            if (wName.Equals(names[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool CheckWeaponAmmo(Player player, List<string>? names)
    {
        if (names == null)
            return false;
        string a1 = GetPrimaryAmmoType(player);
        string a2 = GetSecondaryAmmoType(player);
        for (int i = 0; i < names.Count; i++)
        {
            if ((!string.IsNullOrEmpty(a1) && a1.Equals(names[i], StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(a2) && a2.Equals(names[i], StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static bool CheckGameMode(List<string>? modes)
    {
        if (modes == null || modes.Count == 0)
            return true;
        for (int i = 0; i < modes.Count; i++)
        {
            if (modes[i].Equals("singleplayer", StringComparison.OrdinalIgnoreCase) ||
                modes[i].Equals("cooperative", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static double ResolveScale(double hudScale, int screenW, int screenH)
    {
        if (hudScale > 0.01)
            return Math.Clamp(hudScale, 0.5, 10.0);
        return HudView.CalculateAutoScale(screenW, screenH);
    }

    private static int ReadCVarInt(IWorld world, string cvarName)
    {
        if (world.ZScriptRuntime != null && world.ZScriptRuntime.TryGetCVar(cvarName, out var cvar))
            return cvar.IntValue;

        if (world.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(cvarName, out var entry))
        {
            string val = WorldBase.ResolveCVarInfoValue(world, entry);
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                return iv;
            if (val.Equals("true", StringComparison.OrdinalIgnoreCase))
                return 1;
        }

        return 0;
    }

    private static string GetPrimaryAmmoType(Player player)
    {
        var weapon = player.Weapon;
        if (weapon == null)
            return string.Empty;
        if (weapon.AmmoDefinition != null)
            return weapon.AmmoDefinition.Name;
        var props = weapon.Definition.Properties.Weapons;
        if (!string.IsNullOrEmpty(props.AmmoType))
            return props.AmmoType;
        return props.AmmoType1;
    }

    private static string GetSecondaryAmmoType(Player player)
    {
        var weapon = player.Weapon;
        if (weapon == null)
            return string.Empty;
        string secondary = weapon.Definition.Properties.Weapons.AmmoType2;
        if (string.IsNullOrEmpty(secondary))
            return string.Empty;
        // ZDoom SBARINFO `usessecondaryammo` is false when Ammo2 == Ammo1
        string primary = GetPrimaryAmmoType(player);
        if (secondary.Equals(primary, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return secondary;
    }

    public static string ResolveAmmoIcon(IWorld world, string ammoType)
    {
        if (string.IsNullOrEmpty(ammoType))
            return string.Empty;

        // 1. Standard ZDoom ALTHUDCF icon override (e.g. Fuel -> FUELA0, BFGAM_xp -> BCAMA0)
        if (world.ArchiveCollection.Definitions.AltHudCf.TryGetIcon(ammoType, out string altIcon) &&
            !string.IsNullOrEmpty(altIcon))
            return altIcon;

        // 2. Actor Inventory.Icon from DECORATE / ZScript definition
        var ammoDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition(ammoType);
        if (ammoDef != null)
        {
            if (world.ArchiveCollection.Definitions.AltHudCf.TryGetIcon(ammoDef.Name, out string defAltIcon) &&
                !string.IsNullOrEmpty(defAltIcon))
                return defAltIcon;
            if (!string.IsNullOrEmpty(ammoDef.Properties.Inventory.Icon))
                return ammoDef.Properties.Inventory.Icon;
        }

        // 3. Vanilla Doom base ammo fallbacks
        return MapStandardAmmoIcon(ammoType);
    }

    private static string ResolveImageName(IWorld world, Player player, string rawName)
    {
        if (rawName.Equals("nullimage", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        if (rawName.Equals("armoricon", StringComparison.OrdinalIgnoreCase))
        {
            if (player.Armor <= 0)
                return string.Empty;
            string? icon = player.ArmorProperties?.Inventory.Icon;
            if (!string.IsNullOrEmpty(icon))
                return icon;
            if (!string.IsNullOrEmpty(world.ArchiveCollection.Definitions.AltHudCf.ArmorIcon))
                return world.ArchiveCollection.Definitions.AltHudCf.ArmorIcon;
            return player.Armor > 100 ? "ARM2A0" : "ARM1A0";
        }

        if (rawName.Equals("ammoicon1", StringComparison.OrdinalIgnoreCase))
            return ResolveAmmoIcon(world, GetPrimaryAmmoType(player));

        if (rawName.Equals("ammoicon2", StringComparison.OrdinalIgnoreCase))
            return ResolveAmmoIcon(world, GetSecondaryAmmoType(player));

        if (rawName.Equals("weaponicon", StringComparison.OrdinalIgnoreCase))
            return player.Weapon?.Definition.Properties.Inventory.Icon ?? string.Empty;

        return rawName;
    }

    private void RenderImageFullscreen(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale, bool recordBounds = true)
    {
        string imgName = ResolveImageName(world, player, cmd.ImageOrValue);
        if (string.IsNullOrEmpty(imgName) || !hud.Textures.TryGet(imgName, out var handle, ResourceNamespace.Undefined))
            return;

        // Fullscreen visor/overlay image (e.g. `drawimage "hudhelm0", 0, 0, none, 640, 360, forcescale`)
        if (cmd.ForceScale && cmd.X == 0 && cmd.Y == 0 && cmd.Width >= 320 && cmd.Height >= 200)
        {
            LastRenderedVisorOverlay = true;
            hud.Image(imgName, new HudBox((0, 0), (screenW, screenH)), resourceNamespace: ResourceNamespace.Undefined);
            return;
        }

        int drawW = Math.Max(1, (int)Math.Round((cmd.Width > 0 ? cmd.Width : handle.Dimension.Width) * scale));
        int drawH = Math.Max(1, (int)Math.Round((cmd.Height > 0 ? cmd.Height : handle.Dimension.Height) * scale));
        int px = cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale);
        int py = cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale);

        if (cmd.Center)
        {
            px -= drawW / 2;
            py -= drawH / 2;
        }
        else if (cmd.CenterBottom)
        {
            px -= drawW / 2;
            py -= drawH;
        }
        else if (handle.Offset.X != 0 || handle.Offset.Y != 0)
        {
            var offset = RenderDimensions.TranslateDoomOffset(handle.Offset);
            double oxScale = handle.Dimension.Width > 0 ? drawW / (double)handle.Dimension.Width : scale;
            double oyScale = handle.Dimension.Height > 0 ? drawH / (double)handle.Dimension.Height : scale;
            px += (int)Math.Round(offset.X * oxScale);
            py += (int)Math.Round(offset.Y * oyScale);
        }

        hud.Image(imgName, new HudBox((px, py), (px + drawW, py + drawH)),
            resourceNamespace: ResourceNamespace.Undefined);
        if (recordBounds)
            m_lastOccupiedRegions.RecordCorner(screenW, screenH, px, py, px + drawW, py + drawH);
    }

    private static void RenderImageNormal(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, int virtW)
    {
        string imgName = ResolveImageName(world, player, cmd.ImageOrValue);
        if (string.IsNullOrEmpty(imgName) || !hud.Textures.TryGet(imgName, out var handle, ResourceNamespace.Undefined))
            return;

        int srcW = Math.Max(1, cmd.Width > 0 ? cmd.Width : handle.LogicalDimension.Width);
        int srcH = Math.Max(1, cmd.Height > 0 ? cmd.Height : handle.LogicalDimension.Height);
        int vx = cmd.X;
        int vy = cmd.Y;

        // Widescreen STBAR graphics (> virtW at x == 0 without explicit horizontal offset) center around the 320px virtual viewport
        if (cmd.X == 0 && !cmd.Center && !cmd.CenterBottom && srcW > virtW && handle.Offset.X == 0)
        {
            vx = (virtW - srcW) / 2;
            if (handle.Offset.Y != 0)
                vy += RenderDimensions.TranslateDoomOffset(handle.Offset).Y;
        }
        else if (cmd.Center)
        {
            vx -= srcW / 2;
            vy -= srcH / 2;
        }
        else if (cmd.CenterBottom)
        {
            vx -= srcW / 2;
            vy -= srcH;
        }
        else if (handle.Offset.X != 0 || handle.Offset.Y != 0)
        {
            var offset = RenderDimensions.TranslateDoomOffset(handle.Offset);
            double oxScale = handle.Dimension.Width > 0 ? srcW / (double)handle.Dimension.Width : 1.0;
            double oyScale = handle.Dimension.Height > 0 ? srcH / (double)handle.Dimension.Height : 1.0;
            vx += (int)Math.Round(offset.X * oxScale);
            vy += (int)Math.Round(offset.Y * oyScale);
        }

        hud.Image(imgName, new HudBox((vx, vy), (vx + srcW, vy + srcH)), resourceNamespace: ResourceNamespace.Undefined);
    }

    private void RenderMugShotFullscreen(IHudRenderContext hud, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale, int overlayW, int overlayH, bool recordBounds = true)
    {
        if (!TryGetMugShotPatch(hud, player, cmd.ImageOrValue, out string patch, out var handle))
            return;

        var offset = RenderDimensions.TranslateDoomOffset(handle.Offset);

        // Scale mugshot in the active SBARINFO resolution / fullscreen overlay coordinate space when declared
        int px, py, drawW, drawH;
        if (overlayW > 0 && overlayH > 0 && (ResolutionWidth > 0 || cmd.X >= 320 || cmd.Y >= 200))
        {
            double vx = screenW / (double)overlayW;
            double vy = screenH / (double)overlayH;
            double vs = Math.Min(vx, vy);
            drawW = Math.Max(8, (int)Math.Round(handle.Dimension.Width * vs));
            drawH = Math.Max(8, (int)Math.Round(handle.Dimension.Height * vs));
            px = (int)Math.Round(cmd.X * vx + offset.X * vs);
            py = (int)Math.Round(cmd.Y * vy + offset.Y * vs);
        }
        else
        {
            drawW = Math.Max(8, (int)Math.Round(handle.Dimension.Width * scale));
            drawH = Math.Max(8, (int)Math.Round(handle.Dimension.Height * scale));
            px = (cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale)) + (int)Math.Round(offset.X * scale);
            py = (cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale)) + (int)Math.Round(offset.Y * scale);
        }

        px = Math.Clamp(px, 0, Math.Max(0, screenW - drawW));
        py = Math.Clamp(py, 0, Math.Max(0, screenH - drawH));
        hud.Image(patch, new HudBox((px, py), (px + drawW, py + drawH)), resourceNamespace: ResourceNamespace.Undefined);
        if (recordBounds)
            m_lastOccupiedRegions.RecordCorner(screenW, screenH, px, py, px + drawW, py + drawH);
    }

    private static void RenderMugShotNormal(IHudRenderContext hud, Player player, SBarDrawCmd cmd)
    {
        if (!TryGetMugShotPatch(hud, player, cmd.ImageOrValue, out string patch, out var handle))
            return;

        int drawW = Math.Max(1, handle.LogicalDimension.Width);
        int drawH = Math.Max(1, handle.LogicalDimension.Height);
        // Apply Doom patch / PNG grAb offsets (matching GZDoom DSBarInfo::DrawGraphic and SBARDEF DrawFace)
        // so mugshots (e.g. vanilla 24x29 offset (-5,-2) or 28x32 grAb (-3,-2)) center cleanly in the STBAR frame.
        var offset = RenderDimensions.TranslateDoomOffset(handle.Offset);
        int vx = cmd.X + offset.X;
        int vy = cmd.Y + offset.Y;
        hud.Image(patch, new HudBox((vx, vy), (vx + drawW, vy + drawH)), resourceNamespace: ResourceNamespace.Undefined);
    }

    private static bool TryGetMugShotPatch(IHudRenderContext hud, Player player, string? facePrefix, out string patch, out IRenderableTextureHandle handle)
    {
        string basePatch = player.StatusBar.GetFacePatch();
        if (string.IsNullOrEmpty(basePatch))
        {
            if (player.Health <= 0)
                basePatch = "STFDEAD0";
            else if (player.IsInvulnerable)
                basePatch = "STFGOD0";
            else
            {
                int pain = player.Health >= 80 ? 0
                    : player.Health >= 60 ? 1
                    : player.Health >= 40 ? 2
                    : player.Health >= 20 ? 3
                    : 4;
                basePatch = player.DamageCount > 0 ? $"STFOUCH{pain}" : $"STFST{pain}1";
            }
        }

        if (!string.IsNullOrEmpty(facePrefix) &&
            !facePrefix.Equals("STF", StringComparison.OrdinalIgnoreCase) &&
            basePatch.Length > 3 &&
            basePatch.StartsWith("STF", StringComparison.OrdinalIgnoreCase))
        {
            string customPatch = facePrefix + basePatch[3..];
            if (hud.Textures.TryGet(customPatch, out handle!, ResourceNamespace.Undefined))
            {
                patch = customPatch;
                return true;
            }
        }

        patch = basePatch;
        if (hud.Textures.TryGet(patch, out handle!, ResourceNamespace.Undefined))
            return true;
        if (hud.Textures.TryGet("STFST01", out handle!, ResourceNamespace.Undefined))
        {
            patch = "STFST01";
            return true;
        }
        return false;
    }

    private static bool TryEvaluateNumberValue(IWorld world, Player player, string expr, string subArg, out int value, out int maxValue)
    {
        value = 0;
        maxValue = 100;

        if (expr.Equals("health", StringComparison.OrdinalIgnoreCase))
        {
            value = Math.Max(0, player.Health);
            maxValue = Math.Max(1, player.Properties.Health);
            return true;
        }
        if (expr.Equals("armor", StringComparison.OrdinalIgnoreCase))
        {
            value = Math.Max(0, player.Armor);
            maxValue = 100;
            return true;
        }
        if (expr.Equals("ammo1", StringComparison.OrdinalIgnoreCase))
        {
            string ammoType = GetPrimaryAmmoType(player);
            if (string.IsNullOrEmpty(ammoType))
                return false;
            value = player.Inventory.Amount(ammoType);
            maxValue = Math.Max(1, GetAmmoCapacity(world, player, ammoType));
            return true;
        }
        if (expr.Equals("ammo2", StringComparison.OrdinalIgnoreCase))
        {
            string ammoType2 = GetSecondaryAmmoType(player);
            if (string.IsNullOrEmpty(ammoType2))
                return false;
            value = player.Inventory.Amount(ammoType2);
            maxValue = Math.Max(1, GetAmmoCapacity(world, player, ammoType2));
            return true;
        }
        if (expr.Equals("ammo1capacity", StringComparison.OrdinalIgnoreCase))
        {
            string ammoType = GetPrimaryAmmoType(player);
            if (string.IsNullOrEmpty(ammoType))
                return false;
            value = GetAmmoCapacity(world, player, ammoType);
            maxValue = Math.Max(1, value);
            return true;
        }
        if (expr.Equals("ammo2capacity", StringComparison.OrdinalIgnoreCase))
        {
            string ammoType2 = GetSecondaryAmmoType(player);
            if (string.IsNullOrEmpty(ammoType2))
                return false;
            value = GetAmmoCapacity(world, player, ammoType2);
            maxValue = Math.Max(1, value);
            return true;
        }
        if (expr.Equals("ammo", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(subArg))
        {
            value = player.Inventory.Amount(subArg);
            maxValue = Math.Max(1, GetAmmoCapacity(world, player, subArg));
            return true;
        }
        if (expr.Equals("ammocapacity", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(subArg))
        {
            value = GetAmmoCapacity(world, player, subArg);
            maxValue = Math.Max(1, value);
            return true;
        }
        if (expr.Equals("kills", StringComparison.OrdinalIgnoreCase))
        {
            value = world.LevelStats.KillCount;
            maxValue = Math.Max(1, world.LevelStats.TotalMonsters);
            return true;
        }
        if (expr.Equals("monsters", StringComparison.OrdinalIgnoreCase))
        {
            value = world.LevelStats.TotalMonsters;
            maxValue = Math.Max(1, value);
            return true;
        }
        if (expr.Equals("items", StringComparison.OrdinalIgnoreCase))
        {
            value = world.LevelStats.ItemCount;
            maxValue = Math.Max(1, world.LevelStats.TotalItems);
            return true;
        }
        if (expr.Equals("totalitems", StringComparison.OrdinalIgnoreCase))
        {
            value = world.LevelStats.TotalItems;
            maxValue = Math.Max(1, value);
            return true;
        }
        if (expr.Equals("secrets", StringComparison.OrdinalIgnoreCase))
        {
            value = world.LevelStats.SecretCount;
            maxValue = Math.Max(1, world.LevelStats.TotalSecrets);
            return true;
        }
        if (expr.Equals("totalsecrets", StringComparison.OrdinalIgnoreCase))
        {
            value = world.LevelStats.TotalSecrets;
            maxValue = Math.Max(1, value);
            return true;
        }
        if (expr.Equals("frags", StringComparison.OrdinalIgnoreCase))
        {
            value = 0;
            return true;
        }
        if (expr.Equals("airtime", StringComparison.OrdinalIgnoreCase))
        {
            value = Math.Max(0, player.AirTicks / (int)Constants.TicksPerSecond);
            maxValue = 10;
            return true;
        }

        // Generic inventory item count (standard SBARINFO `<classname>` syntax)
        if (!string.IsNullOrEmpty(expr) && world.EntityManager.DefinitionComposer.GetByName(expr) is { } itemDef)
        {
            value = player.Inventory.Amount(itemDef.Name);
            maxValue = Math.Max(1, itemDef.Properties.Inventory.MaxAmount);
            return true;
        }

        return false;
    }

    private static int GetAmmoCapacity(IWorld world, Player player, string ammoName)
    {
        var ammoDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition(ammoName);
        if (ammoDef == null)
            return 0;
        return player.GetAmmoCapacity(ammoDef);
    }

    private static (string FontName, int BaseHeight, bool SuppressTint) ResolveSBarFont(IHudRenderContext hud, string requestedFont, string colorName = "")
    {
        if (!string.IsNullOrEmpty(requestedFont))
        {
            var custom = hud.ArchiveCollection.GetFont(requestedFont);
            if (custom != null && custom.MaxHeight > 0)
                return (custom.Name, custom.LogicalMaxHeight, false);

            if (requestedFont.Equals("HUDFONT_DOOM", StringComparison.OrdinalIgnoreCase) ||
                requestedFont.Equals("BIGFONT", StringComparison.OrdinalIgnoreCase))
            {
                int h = hud.GetFontMaxHeight(Constants.Fonts.LargeHud);
                return (Constants.Fonts.LargeHud, h > 0 ? h : 16, false);
            }

            if (requestedFont.Equals("INDEXFONT", StringComparison.OrdinalIgnoreCase) ||
                requestedFont.Equals("INDEXFONT_DOOM", StringComparison.OrdinalIgnoreCase))
            {
                // Authentic Doom status-bar index font uses 4x6 STYSNUM* (HudYellowNumbers) / STGNUM* (HudGrayNumbers)
                // rather than 7x8 STCFN* SmallFont so 3-digit ammo columns fit cleanly inside STBAR's 6px row grid.
                bool useYellow = string.IsNullOrEmpty(colorName) ||
                                 colorName.Equals("untranslated", StringComparison.OrdinalIgnoreCase) ||
                                 colorName.Equals("gold", StringComparison.OrdinalIgnoreCase) ||
                                 colorName.Equals("yellow", StringComparison.OrdinalIgnoreCase);

                if (useYellow && hud.ArchiveCollection.GetFont("HudYellowNumbers") != null)
                {
                    int yh = hud.GetFontMaxHeight("HudYellowNumbers");
                    return ("HudYellowNumbers", yh > 0 ? yh : 6, true);
                }

                if (hud.ArchiveCollection.GetFont("HudGrayNumbers") != null)
                {
                    int gh = hud.GetFontMaxHeight("HudGrayNumbers");
                    return ("HudGrayNumbers", gh > 0 ? gh : 6, false);
                }

                return (Constants.Fonts.SmallGrayFixedWidthNumbers, 6, false);
            }

            if (requestedFont.Equals("CONFONT", StringComparison.OrdinalIgnoreCase))
                return (Constants.Fonts.Console, 8, false);

            if (requestedFont.Equals("SMALLFONT", StringComparison.OrdinalIgnoreCase))
                return (Constants.Fonts.SmallGray, 8, false);
        }

        return (Constants.Fonts.LargeHud, 16, false);
    }

    private static string ResolveNumberColorName(SBarDrawCmd cmd, int value)
    {
        if (!string.IsNullOrEmpty(cmd.LowColorName) && value <= cmd.LowValue)
            return cmd.LowColorName;
        if (!string.IsNullOrEmpty(cmd.HighColorName) && value >= cmd.HighValue)
            return cmd.HighColorName;
        return cmd.ColorName;
    }

    private static Color MapColor(string name) =>
        !string.IsNullOrEmpty(name) && s_namedColors.TryGetValue(name, out var c) ? c : Color.White;

    private static string FormatSBarNumber(int value, SBarDrawCmd cmd)
    {
        string raw = IntToCachedString(value);
        if (cmd.FillZeros && raw.Length < cmd.Digits)
            return raw.PadLeft(cmd.Digits, '0');
        return raw;
    }

    private static int FitNumberFontSize(
        IHudRenderContext hud,
        string text,
        string fontName,
        int baseFontSize,
        int minFontSize,
        int maxSlotWidth,
        out Helion.Geometry.Dimension origDim,
        out Helion.Geometry.Dimension fitDim)
    {
        origDim = hud.MeasureText(text, fontName, baseFontSize);
        fitDim = origDim;
        if (maxSlotWidth <= 0 || origDim.Width <= maxSlotWidth || baseFontSize <= minFontSize)
            return baseFontSize;

        int fontSize = Math.Max(minFontSize, (int)Math.Floor(baseFontSize * (maxSlotWidth / (double)origDim.Width)));
        fitDim = hud.MeasureText(text, fontName, fontSize);
        while (fontSize > minFontSize && fitDim.Width > maxSlotWidth)
        {
            fontSize--;
            fitDim = hud.MeasureText(text, fontName, fontSize);
        }
        return fontSize;
    }

    private static int MeasureDigitSlotWidth(IHudRenderContext hud, string fontName, int fontSize, int digits)
    {
        if (digits <= 0)
            return 0;
        int len = Math.Min(digits, 16);
        Span<char> sample = stackalloc char[len];
        sample.Fill('0');
        return hud.MeasureText(sample, fontName, fontSize).Width;
    }

    private void RenderNumberFullscreen(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale)
    {
        if (!TryEvaluateNumberValue(world, player, cmd.ImageOrValue, cmd.SecondaryImageOrValue, out int value, out _))
            return;
        if (cmd.WhenNotZero && value == 0)
            return;

        string text = FormatSBarNumber(value, cmd);
        string colorName = ResolveNumberColorName(cmd, value);
        var (fontName, baseH, suppressTint) = ResolveSBarFont(hud, cmd.FontName, colorName);
        int baseFontSize = Math.Max(7, (int)Math.Round(baseH * scale));
        int anchorX = cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale);

        int maxSlotWidth = 0;
        if (cmd.Digits > 0 && text.Length > cmd.Digits && cmd.X > 0 && cmd.Alignment == SBarAlign.Right)
        {
            int digitSlotW = MeasureDigitSlotWidth(hud, fontName, baseFontSize, cmd.Digits);
            int leftClearanceW = (int)Math.Round(anchorX * 0.68);
            maxSlotWidth = Math.Max(digitSlotW, leftClearanceW);
        }

        int fontSize = FitNumberFontSize(hud, text, fontName, baseFontSize, 7, maxSlotWidth, out var origDim, out var dim);

        int px = cmd.Alignment switch
        {
            SBarAlign.Left => anchorX,
            SBarAlign.Center => anchorX - dim.Width / 2,
            _ => anchorX - dim.Width // SBARINFO drawnumber defaults to right-aligned at X
        };
        int basePy = cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale);
        int py = basePy + (origDim.Height - dim.Height) / 2;
        px = Math.Clamp(px, 4, Math.Max(4, screenW - dim.Width - 4));
        py = Math.Clamp(py, 4, Math.Max(4, screenH - dim.Height - 4));

        Color color = suppressTint ? Color.White : MapColor(colorName);
        if (cmd.DrawShadow)
        {
            int shadowOfs = Math.Max(1, (int)Math.Round(scale * 0.75));
            hud.Text(text, fontName, fontSize, (px + shadowOfs, py + shadowOfs), color: Color.Black, alpha: 0.7f);
        }
        hud.Text(text, fontName, fontSize, (px, py), color: color);
        m_lastOccupiedRegions.RecordCorner(screenW, screenH, px, py, px + Math.Max(1, dim.Width), py + Math.Max(1, dim.Height));
    }

    private static void RenderNumberNormal(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd)
    {
        if (!TryEvaluateNumberValue(world, player, cmd.ImageOrValue, cmd.SecondaryImageOrValue, out int value, out _))
            return;
        if (cmd.WhenNotZero && value == 0)
            return;

        string text = FormatSBarNumber(value, cmd);
        string colorName = ResolveNumberColorName(cmd, value);
        var (fontName, baseH, suppressTint) = ResolveSBarFont(hud, cmd.FontName, colorName);
        int baseFontSize = Math.Max(4, baseH);

        int maxSlotWidth = 0;
        if (cmd.Digits > 0)
        {
            // Small INDEXFONT columns on classic 320px STBAR already fit up to 5 digits (20px at 4px/digit);
            // large HUDFONT_DOOM boxes fit their declared digit count and auto-fit cleanly on 4+ digits.
            int effectiveSlotDigits = baseFontSize < 10 ? Math.Max(cmd.Digits, 5) : cmd.Digits;
            if (text.Length > effectiveSlotDigits)
                maxSlotWidth = MeasureDigitSlotWidth(hud, fontName, baseFontSize, effectiveSlotDigits);
        }

        int fontSize = FitNumberFontSize(hud, text, fontName, baseFontSize, 4, maxSlotWidth, out var origDim, out var dim);

        int px = cmd.Alignment switch
        {
            SBarAlign.Left => cmd.X,
            SBarAlign.Center => cmd.X - dim.Width / 2,
            _ => cmd.X - dim.Width
        };
        int py = cmd.Y + (origDim.Height - dim.Height) / 2;

        Color color = suppressTint ? Color.White : MapColor(colorName);
        if (cmd.DrawShadow)
            hud.Text(text, fontName, fontSize, (px + 1, py + 1), color: Color.Black, alpha: 0.7f);
        hud.Text(text, fontName, fontSize, (px, py), color: color);
    }

    private static string ResolveStringValue(IWorld world, Player player, string expr)
    {
        if (expr.Equals("levelname", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrEmpty(world.MapInfo.NiceName) ? world.MapInfo.NiceName : world.MapInfo.MapName;
        if (expr.Equals("levellump", StringComparison.OrdinalIgnoreCase))
            return world.MapInfo.MapName;
        if (expr.Equals("playername", StringComparison.OrdinalIgnoreCase))
            return player.Definition.Properties.Player.DisplayName.Length > 0 ? player.Definition.Properties.Player.DisplayName : "Player";
        if (expr.Equals("weaponname", StringComparison.OrdinalIgnoreCase))
            return player.Weapon?.Definition.Properties.Tag ?? player.Weapon?.Definition.Name ?? string.Empty;
        return expr;
    }

    private void RenderStringFullscreen(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale)
    {
        string text = ResolveStringValue(world, player, cmd.ImageOrValue);
        if (string.IsNullOrEmpty(text))
            return;

        var (fontName, baseH, suppressTint) = ResolveSBarFont(hud, cmd.FontName, cmd.ColorName);
        int fontSize = Math.Max(7, (int)Math.Round(baseH * scale));
        var dim = hud.MeasureText(text, fontName, fontSize);

        int anchorX = cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale);
        int px = cmd.Alignment switch
        {
            SBarAlign.Left => anchorX,
            SBarAlign.Center => anchorX - dim.Width / 2,
            _ => anchorX - dim.Width
        };
        int py = cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale);
        Color color = suppressTint ? Color.White : MapColor(cmd.ColorName);
        if (cmd.DrawShadow)
        {
            int s = Math.Max(1, (int)Math.Round(scale * 0.75));
            hud.Text(text, fontName, fontSize, (px + s, py + s), color: Color.Black, alpha: 0.7f);
        }
        hud.Text(text, fontName, fontSize, (px, py), color: color);
        m_lastOccupiedRegions.RecordCorner(screenW, screenH, px, py, px + Math.Max(1, dim.Width), py + Math.Max(1, dim.Height));
    }

    private static void RenderStringNormal(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd)
    {
        string text = ResolveStringValue(world, player, cmd.ImageOrValue);
        if (string.IsNullOrEmpty(text))
            return;

        var (fontName, baseH, suppressTint) = ResolveSBarFont(hud, cmd.FontName, cmd.ColorName);
        int fontSize = Math.Max(4, baseH);
        var dim = hud.MeasureText(text, fontName, fontSize);

        int px = cmd.Alignment switch
        {
            SBarAlign.Left => cmd.X,
            SBarAlign.Center => cmd.X - dim.Width / 2,
            _ => cmd.X - dim.Width
        };
        int py = cmd.Y;
        Color color = suppressTint ? Color.White : MapColor(cmd.ColorName);
        if (cmd.DrawShadow)
            hud.Text(text, fontName, fontSize, (px + 1, py + 1), color: Color.Black, alpha: 0.7f);
        hud.Text(text, fontName, fontSize, (px, py), color: color);
    }

    private static double EvaluateBarFraction(IWorld world, Player player, string expr)
    {
        string key = expr;
        string sub = string.Empty;
        if (expr.StartsWith("ammo:", StringComparison.OrdinalIgnoreCase))
        {
            key = "ammo";
            sub = expr[5..];
        }
        if (!TryEvaluateNumberValue(world, player, key, sub, out int val, out int maxVal))
            return 0.0;
        return Math.Clamp(val / (double)Math.Max(1, maxVal), 0.0, 1.0);
    }

    private void RenderBarFullscreen(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale)
    {
        if (!hud.Textures.TryGet(cmd.ImageOrValue, out var fullHandle, ResourceNamespace.Undefined))
            return;

        int drawW = Math.Max(1, (int)Math.Round(fullHandle.Dimension.Width * scale));
        int drawH = Math.Max(1, (int)Math.Round(fullHandle.Dimension.Height * scale));
        int px = cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale);
        int py = cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale);
        RenderBarBox(hud, world, player, cmd, fullHandle, px, py, drawW, drawH);
        m_lastOccupiedRegions.RecordCorner(screenW, screenH, px, py, px + drawW, py + drawH);
    }

    private static void RenderBarNormal(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd)
    {
        if (!hud.Textures.TryGet(cmd.ImageOrValue, out var fullHandle, ResourceNamespace.Undefined))
            return;

        int drawW = Math.Max(1, fullHandle.Dimension.Width);
        int drawH = Math.Max(1, fullHandle.Dimension.Height);
        RenderBarBox(hud, world, player, cmd, fullHandle, cmd.X, cmd.Y, drawW, drawH);
    }

    private static void RenderBarBox(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, IRenderableTextureHandle fullHandle, int px, int py, int drawW, int drawH)
    {
        if (!string.IsNullOrEmpty(cmd.SecondaryImageOrValue) &&
            !cmd.SecondaryImageOrValue.Equals("nullimage", StringComparison.OrdinalIgnoreCase) &&
            hud.Textures.TryGet(cmd.SecondaryImageOrValue, out _, ResourceNamespace.Undefined))
        {
            hud.Image(cmd.SecondaryImageOrValue, new HudBox((px, py), (px + drawW, py + drawH)), resourceNamespace: ResourceNamespace.Undefined);
        }

        double frac = EvaluateBarFraction(world, player, cmd.FontName);
        if (frac <= 0.001)
            return;

        int imgW = fullHandle.Dimension.Width;
        int imgH = fullHandle.Dimension.Height;
        if (!cmd.Vertical)
        {
            int fillW = Math.Max(1, (int)Math.Round(drawW * frac));
            int srcW = Math.Max(1, (int)Math.Round(imgW * frac));
            if (cmd.Reverse)
                hud.Image(cmd.ImageOrValue, new HudBox((px + drawW - fillW, py), (px + drawW, py + drawH)),
                    resourceNamespace: ResourceNamespace.Undefined, crop: new ImageBox2I((imgW - srcW, 0), (imgW, imgH)));
            else
                hud.Image(cmd.ImageOrValue, new HudBox((px, py), (px + fillW, py + drawH)),
                    resourceNamespace: ResourceNamespace.Undefined, crop: new ImageBox2I((0, 0), (srcW, imgH)));
        }
        else
        {
            int fillH = Math.Max(1, (int)Math.Round(drawH * frac));
            int srcH = Math.Max(1, (int)Math.Round(imgH * frac));
            if (cmd.Reverse)
                hud.Image(cmd.ImageOrValue, new HudBox((px, py), (px + drawW, py + fillH)),
                    resourceNamespace: ResourceNamespace.Undefined, crop: new ImageBox2I((0, 0), (imgW, srcH)));
            else
                hud.Image(cmd.ImageOrValue, new HudBox((px, py + drawH - fillH), (px + drawW, py + drawH)),
                    resourceNamespace: ResourceNamespace.Undefined, crop: new ImageBox2I((0, imgH - srcH), (imgW, imgH)));
        }
    }

    private static string EvaluateSwitchableImage(Player player, SBarDrawCmd cmd)
    {
        var imgs = cmd.SwitchImages;
        if (imgs == null || imgs.Count < 2)
            return string.Empty;

        if (cmd.SwitchMode == "keyslot")
        {
            bool k1 = HasKeySlot(player, cmd.SwitchSlot1);
            if (cmd.SwitchSlot2 > 0 && imgs.Count >= 4)
            {
                bool k2 = HasKeySlot(player, cmd.SwitchSlot2);
                if (k1 && k2) return imgs[3];
                if (k2) return imgs[2];
                if (k1) return imgs[1];
                return imgs[0];
            }
            return k1 ? imgs[1] : imgs[0];
        }

        if (cmd.SwitchMode == "weaponslot")
            return player.Inventory.Weapons.HasWeaponSlot(cmd.SwitchSlot1) ? imgs[1] : imgs[0];

        if (cmd.SwitchMode == "invulnerable")
            return player.IsInvulnerable ? imgs[1] : imgs[0];

        bool h1 = !string.IsNullOrEmpty(cmd.SwitchItem1) && player.Inventory.HasItem(cmd.SwitchItem1);
        if (!string.IsNullOrEmpty(cmd.SwitchItem2) && imgs.Count >= 4)
        {
            bool h2 = player.Inventory.HasItem(cmd.SwitchItem2);
            if (h1 && h2) return imgs[3];
            if (h2) return imgs[2];
            if (h1) return imgs[1];
            return imgs[0];
        }
        return h1 ? imgs[1] : imgs[0];
    }

    private static bool HasKeySlot(Player player, int slot) => slot switch
    {
        1 => player.Inventory.HasItem("RedCard"),
        2 => player.Inventory.HasItem("BlueCard"),
        3 => player.Inventory.HasItem("YellowCard"),
        4 => player.Inventory.HasItem("RedSkull"),
        5 => player.Inventory.HasItem("BlueSkull"),
        6 => player.Inventory.HasItem("YellowSkull"),
        _ => false
    };

    private void RenderSwitchableImageFullscreen(IHudRenderContext hud, IWorld world, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale)
    {
        string chosen = EvaluateSwitchableImage(player, cmd);
        if (string.IsNullOrEmpty(chosen) || chosen.Equals("nullimage", StringComparison.OrdinalIgnoreCase))
            return;
        if (!hud.Textures.TryGet(chosen, out var handle, ResourceNamespace.Undefined))
            return;

        int drawW = Math.Max(1, (int)Math.Round(handle.Dimension.Width * scale));
        int drawH = Math.Max(1, (int)Math.Round(handle.Dimension.Height * scale));
        int px = cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale);
        int py = cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale);
        if (cmd.Center) { px -= drawW / 2; py -= drawH / 2; }
        else if (cmd.CenterBottom) { px -= drawW / 2; py -= drawH; }
        else if (handle.Offset.X != 0 || handle.Offset.Y != 0)
        {
            var offset = RenderDimensions.TranslateDoomOffset(handle.Offset);
            px += (int)Math.Round(offset.X * scale);
            py += (int)Math.Round(offset.Y * scale);
        }
        hud.Image(chosen, new HudBox((px, py), (px + drawW, py + drawH)), resourceNamespace: ResourceNamespace.Undefined);
        m_lastOccupiedRegions.RecordCorner(screenW, screenH, px, py, px + drawW, py + drawH);
    }

    private static void RenderSwitchableImageNormal(IHudRenderContext hud, Player player, SBarDrawCmd cmd)
    {
        string chosen = EvaluateSwitchableImage(player, cmd);
        if (string.IsNullOrEmpty(chosen) || chosen.Equals("nullimage", StringComparison.OrdinalIgnoreCase))
            return;
        if (!hud.Textures.TryGet(chosen, out var handle, ResourceNamespace.Undefined))
            return;

        int srcW = Math.Max(1, handle.Dimension.Width);
        int srcH = Math.Max(1, handle.Dimension.Height);
        int vx = cmd.X;
        int vy = cmd.Y;
        if (cmd.Center) { vx -= srcW / 2; vy -= srcH / 2; }
        else if (cmd.CenterBottom) { vx -= srcW / 2; vy -= srcH; }
        else if (handle.Offset.X != 0 || handle.Offset.Y != 0)
        {
            var offset = RenderDimensions.TranslateDoomOffset(handle.Offset);
            vx += offset.X;
            vy += offset.Y;
        }
        hud.Image(chosen, new HudBox((vx, vy), (vx + srcW, vy + srcH)), resourceNamespace: ResourceNamespace.Undefined);
    }

    private void RenderKeysFullscreen(IHudRenderContext hud, Player player, SBarDrawCmd cmd, int screenW, int screenH, double scale)
    {
        int startX = cmd.X < 0 ? screenW + (int)Math.Round(cmd.X * scale) : (int)Math.Round(cmd.X * scale);
        int startY = cmd.Y < 0 ? screenH + (int)Math.Round(cmd.Y * scale) : (int)Math.Round(cmd.Y * scale);
        int stepGap = Math.Max(2, (int)Math.Round(Math.Max(2, cmd.ColSpacing) * scale));
        int curX = startX;
        int curY = startY;
        int drawn = 0;

        foreach (var item in player.Inventory.GetInventoryItems())
        {
            if (drawn >= cmd.Digits)
                break;
            if (!item.Definition.IsType(Inventory.KeyClassName))
                continue;
            string icon = item.Definition.Properties.Inventory.Icon;
            if (string.IsNullOrEmpty(icon))
                icon = MapKeyIcon(item.Definition.Name);
            if (string.IsNullOrEmpty(icon) || !hud.Textures.TryGet(icon, out var handle, ResourceNamespace.Undefined))
                continue;

            int w = Math.Max(6, (int)Math.Round(handle.Dimension.Width * scale));
            int h = Math.Max(6, (int)Math.Round(handle.Dimension.Height * scale));
            int drawX = cmd.X < 0 ? Math.Min(curX, screenW - w - (int)Math.Round(4 * scale)) : curX;
            int drawY = Math.Clamp(curY, 0, Math.Max(0, screenH - h));
            hud.Image(icon, new HudBox((drawX, drawY), (drawX + w, drawY + h)), resourceNamespace: ResourceNamespace.Undefined);
            m_lastOccupiedRegions.RecordCorner(screenW, screenH, drawX, drawY, drawX + w, drawY + h);

            if (cmd.Vertical)
                curY += h + stepGap;
            else
                curX += cmd.Reverse ? -(w + stepGap) : (w + stepGap);
            drawn++;
        }
    }

    private static string MapKeyIcon(string keyName) => keyName.ToUpperInvariant() switch
    {
        "BLUECARD" => "STKEYS0",
        "YELLOWCARD" => "STKEYS1",
        "REDCARD" => "STKEYS2",
        "BLUESKULL" => "STKEYS3",
        "YELLOWSKULL" => "STKEYS4",
        "REDSKULL" => "STKEYS5",
        _ => string.Empty
    };

    private static string MapStandardAmmoIcon(string ammoType)
    {
        if (ammoType.Equals("Clip", StringComparison.OrdinalIgnoreCase)) return "CLIPA0";
        if (ammoType.Equals("Shell", StringComparison.OrdinalIgnoreCase)) return "SHELA0";
        if (ammoType.Equals("RocketAmmo", StringComparison.OrdinalIgnoreCase)) return "ROCKA0";
        if (ammoType.Equals("Cell", StringComparison.OrdinalIgnoreCase)) return "CELLA0";
        return string.Empty;
    }
}
