using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Graphics;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.ZDoom;

public enum MenuDefItemKind
{
    StaticText,
    Option,
    FlagOption,
    Slider,
    Submenu,
    Command,
    SafeCommand,
    Control,
    ColorPicker,
    TextField
}

public sealed class MenuDefItem
{
    public MenuDefItemKind Kind { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Tooltip { get; set; } = string.Empty;
    public string CommandOrCVar { get; set; } = string.Empty;
    public string OptionValuesName { get; set; } = string.Empty;
    public string ConfirmPrompt { get; set; } = string.Empty;
    public string ZeroLabel { get; set; } = string.Empty;
    public bool IsSectionHeader { get; set; }
    public int FlagBit { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double Step { get; set; }
}

public sealed class MenuDefOptionMenu
{
    public string Name { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public List<MenuDefItem> Items { get; } = [];
}

public sealed class MenuDefListMenuItem
{
    public bool IsPatch { get; set; }
    public string PatchOrText { get; set; } = string.Empty;
    public string HotKey { get; set; } = string.Empty;
    public string TargetMenu { get; set; } = string.Empty;
    public bool RequiresReadThis { get; set; }
}

public readonly record struct MenuDefStaticPatch(int X, int Y, string Patch, bool Centered);

public readonly record struct MenuDefStaticText(int X, int Y, string Text, bool Centered, string? ColorName);

public sealed class MenuDefListMenu
{
    public string Name { get; set; } = string.Empty;
    public bool IsFullReplacement { get; set; }
    public string? FontName { get; set; }
    public string? NormalColorName { get; set; }
    public string? SelectedColorName { get; set; }
    public int? PositionX { get; set; }
    public int? PositionY { get; set; }
    public int? LineSpacing { get; set; }
    public string? SelectorPatch { get; set; }
    public int SelectorOffsetX { get; set; } = -32;
    public int SelectorOffsetY { get; set; } = -5;
    public bool HasSelector { get; set; }
    public string? SizeMode { get; set; }
    public int? VirtualWidth { get; set; }
    public int? VirtualHeight { get; set; }
    public List<MenuDefStaticPatch> StaticPatches { get; } = [];
    public List<MenuDefStaticText> StaticTexts { get; } = [];
    public List<MenuDefListMenuItem> Items { get; } = [];
}

/// <summary>
/// Parses UZDoom MENUDEF lumps (ListMenu, OptionMenu, AddOptionMenu, OptionValue) so ZScript/Voxel/Doom EXP
/// menus (such as BuyMenu and DoomExpSettings) render and execute cleanly in Helion's menu UI.
/// </summary>
public sealed class MenuDefDefinition
{
    private static readonly Dictionary<string, List<(string Value, string Label)>> BuiltInOptionValues =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["OnOff"] = [("0", "Off"), ("1", "On")],
            ["OffOn"] = [("0", "On"), ("1", "Off")],
            ["YesNo"] = [("0", "No"), ("1", "Yes")],
            ["NoYes"] = [("0", "Yes"), ("1", "No")],
            ["EnabledDisabled"] = [("0", "Disabled"), ("1", "Enabled")],
            ["DisabledEnabled"] = [("0", "Enabled"), ("1", "Disabled")],
            ["TrueFalse"] = [("0", "False"), ("1", "True")],
            ["FalseTrue"] = [("0", "True"), ("1", "False")],
            ["OnOffAuto"] = [("0", "Off"), ("1", "On"), ("2", "Auto")],
            ["AutoOnOff"] = [("0", "Auto"), ("1", "On"), ("2", "Off")]
        };

    private static readonly List<(string Value, string Label)> DefaultOnOffValues = [("0", "Off"), ("1", "On")];

    public Dictionary<string, MenuDefOptionMenu> OptionMenus { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<(string Value, string Label)>> OptionValues { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<MenuDefListMenuItem>> ListMenus { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MenuDefListMenu> ListMenuDefs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ListMenuTitles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Value, string Label)> ResolveOptionValues(string valuesName)
    {
        if (!string.IsNullOrEmpty(valuesName))
        {
            if (OptionValues.TryGetValue(valuesName, out var list) && list.Count > 0)
                return list;

            if (BuiltInOptionValues.TryGetValue(valuesName, out var builtIn))
                return builtIn;
        }

        return DefaultOnOffValues;
    }

    public static Color ResolveColor(string? colorName, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(colorName))
            return fallback;

        string key = colorName.Trim().ToLowerInvariant();
        return key switch
        {
            "red" => new Color(224, 28, 24),
            "dark red" or "darkred" => new Color(168, 24, 24),
            "brick" => new Color(200, 64, 54),
            "white" => Color.White,
            "gray" or "grey" => new Color(180, 180, 180),
            "dark gray" or "dark grey" or "darkgray" or "darkgrey" => new Color(120, 120, 120),
            "black" => new Color(32, 32, 32),
            "green" => new Color(80, 224, 80),
            "dark green" or "darkgreen" => new Color(40, 148, 40),
            "olive" => new Color(168, 176, 84),
            "blue" => new Color(32, 72, 255),
            "light blue" or "lightblue" => new Color(120, 184, 255),
            "sapphire" => new Color(80, 120, 255),
            "cyan" => new Color(64, 238, 248),
            "teal" => new Color(48, 184, 184),
            "yellow" => new Color(248, 200, 48),
            "gold" => new Color(240, 198, 76),
            "orange" => new Color(248, 148, 40),
            "cream" => new Color(255, 220, 180),
            "tan" => new Color(216, 184, 136),
            "brown" or "dark brown" or "darkbrown" => new Color(156, 108, 68),
            "purple" => new Color(196, 84, 228),
            "fire" => new Color(255, 132, 36),
            "ice" => new Color(136, 212, 248),
            "untranslated" or "default" => fallback,
            _ => Zdoom.GameInfoDefinition.TryParseHexColor(key, out Color parsed) ? parsed : fallback
        };
    }

    public void PopulateMenuCVars(HashSet<string> target)
    {
        foreach (var menu in OptionMenus.Values)
        {
            foreach (var item in menu.Items)
            {
                if ((item.Kind is MenuDefItemKind.Option or MenuDefItemKind.FlagOption or MenuDefItemKind.Slider or MenuDefItemKind.ColorPicker or MenuDefItemKind.TextField) &&
                    !string.IsNullOrWhiteSpace(item.CommandOrCVar))
                {
                    target.Add(item.CommandOrCVar);
                }
            }
        }
    }

    public bool IsMenuCVar(string cvarName)
    {
        if (string.IsNullOrEmpty(cvarName) || OptionMenus.Count == 0)
            return false;

        foreach (var menu in OptionMenus.Values)
        {
            foreach (var item in menu.Items)
            {
                if ((item.Kind is MenuDefItemKind.Option or MenuDefItemKind.FlagOption or MenuDefItemKind.Slider or MenuDefItemKind.ColorPicker or MenuDefItemKind.TextField) &&
                    item.CommandOrCVar.Equals(cvarName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string kw = parser.ConsumeString();
            if (kw.Equals("ListMenu", StringComparison.OrdinalIgnoreCase) ||
                kw.Equals("AddListMenu", StringComparison.OrdinalIgnoreCase))
            {
                bool append = kw.Equals("AddListMenu", StringComparison.OrdinalIgnoreCase);
                if (parser.IsDone()) break;
                string menuName = parser.ConsumeString();
                if (!ListMenuDefs.TryGetValue(menuName, out var listDef) || !append)
                {
                    listDef = new MenuDefListMenu
                    {
                        Name = menuName,
                        IsFullReplacement = !append
                    };
                    ListMenuDefs[menuName] = listDef;
                    ListMenus[menuName] = listDef.Items;
                    if (!append)
                        ListMenuTitles.Remove(menuName);
                }
                ParseListMenuBody(parser, menuName, listDef, requiresReadThis: false);
            }
            else if (kw.Equals("OptionMenu", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("AddOptionMenu", StringComparison.OrdinalIgnoreCase))
            {
                bool append = kw.Equals("AddOptionMenu", StringComparison.OrdinalIgnoreCase);
                if (parser.IsDone()) break;
                string menuName = parser.ConsumeString();
                if (!OptionMenus.TryGetValue(menuName, out var menu) || !append)
                {
                    menu = new MenuDefOptionMenu { Name = menuName };
                    OptionMenus[menuName] = menu;
                }
                ParseOptionMenuBody(parser, menu);
            }
            else if (kw.Equals("OptionValue", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("OptionString", StringComparison.OrdinalIgnoreCase))
            {
                if (parser.IsDone()) break;
                string valName = parser.ConsumeString();
                var list = new List<(string, string)>();
                if (parser.ConsumeIf("{"))
                {
                    while (!parser.IsDone() && !parser.Peek('}'))
                    {
                        string v = parser.ConsumeString().TrimEnd(',');
                        parser.ConsumeIf(",");
                        string lbl = parser.IsDone() || parser.Peek('}') ? v : parser.ConsumeString();
                        list.Add((v, lbl));
                    }
                    parser.ConsumeIf("}");
                }
                OptionValues[valName] = list;
            }
            else if (parser.Peek('{'))
            {
                SkipBraceBlock(parser);
            }
        }
    }

    private void ParseListMenuBody(SimpleParser parser, string menuName, MenuDefListMenu listDef, bool requiresReadThis)
    {
        if (!parser.ConsumeIf("{"))
            return;

        while (!parser.IsDone() && !parser.Peek('}'))
        {
            int itemLine = parser.GetCurrentLine();
            string itemKw = parser.ConsumeString();

            if (itemKw.Equals("PatchItem", StringComparison.OrdinalIgnoreCase) ||
                itemKw.Equals("TextItem", StringComparison.OrdinalIgnoreCase))
            {
                bool isPatch = itemKw.Equals("PatchItem", StringComparison.OrdinalIgnoreCase);
                string patchOrText = ReadArg(parser, itemLine);
                string hotKey = ReadArg(parser, itemLine);
                string target = ReadArg(parser, itemLine);
                if (!string.IsNullOrEmpty(patchOrText) && !string.IsNullOrEmpty(target))
                {
                    listDef.Items.Add(new MenuDefListMenuItem
                    {
                        IsPatch = isPatch,
                        PatchOrText = patchOrText,
                        HotKey = hotKey,
                        TargetMenu = target,
                        RequiresReadThis = requiresReadThis
                    });
                }
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Font", StringComparison.OrdinalIgnoreCase))
            {
                string fontName = ReadArg(parser, itemLine);
                string normalColor = ReadArg(parser, itemLine);
                string selectedColor = ReadArg(parser, itemLine);
                if (!string.IsNullOrEmpty(fontName))
                    listDef.FontName = fontName;
                if (!string.IsNullOrEmpty(normalColor))
                    listDef.NormalColorName = normalColor;
                if (!string.IsNullOrEmpty(selectedColor))
                    listDef.SelectedColorName = selectedColor;
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Position", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseInt(ReadArg(parser, itemLine), out int px))
                    listDef.PositionX = px;
                if (TryParseInt(ReadArg(parser, itemLine), out int py))
                    listDef.PositionY = py;
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Linespacing", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseInt(ReadArg(parser, itemLine), out int spacing) && spacing > 0)
                    listDef.LineSpacing = spacing;
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Selector", StringComparison.OrdinalIgnoreCase))
            {
                string patch = ReadArg(parser, itemLine);
                int ox = TryParseInt(ReadArg(parser, itemLine), out int parsedX) ? parsedX : -32;
                int oy = TryParseInt(ReadArg(parser, itemLine), out int parsedY) ? parsedY : -5;
                if (!string.IsNullOrEmpty(patch))
                {
                    listDef.SelectorPatch = patch;
                    listDef.SelectorOffsetX = ox;
                    listDef.SelectorOffsetY = oy;
                    listDef.HasSelector = true;
                }
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Size", StringComparison.OrdinalIgnoreCase))
            {
                string first = ReadArg(parser, itemLine);
                string second = ReadArg(parser, itemLine);
                if (TryParseInt(first, out int vw) && TryParseInt(second, out int vh) && vw > 0 && vh > 0)
                {
                    listDef.VirtualWidth = vw;
                    listDef.VirtualHeight = vh;
                    listDef.SizeMode = null;
                }
                else if (!string.IsNullOrEmpty(first))
                {
                    listDef.SizeMode = first;
                    listDef.VirtualWidth = null;
                    listDef.VirtualHeight = null;
                }
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("StaticPatch", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.Equals("StaticPatchCentered", StringComparison.OrdinalIgnoreCase))
            {
                bool centered = itemKw.Equals("StaticPatchCentered", StringComparison.OrdinalIgnoreCase);
                TryParseInt(ReadArg(parser, itemLine), out int px);
                TryParseInt(ReadArg(parser, itemLine), out int py);
                string patch = ReadArg(parser, itemLine);
                string centerArg = ReadArg(parser, itemLine);
                if (!centered && (centerArg == "1" || centerArg.Equals("true", StringComparison.OrdinalIgnoreCase)))
                    centered = true;
                if (!string.IsNullOrEmpty(patch))
                    listDef.StaticPatches.Add(new MenuDefStaticPatch(px, py, patch, centered));
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("StaticText", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.Equals("StaticTextCentered", StringComparison.OrdinalIgnoreCase))
            {
                // Format: StaticText[Centered] x, y, "text" [, color]
                bool centered = itemKw.Equals("StaticTextCentered", StringComparison.OrdinalIgnoreCase);
                TryParseInt(ReadArg(parser, itemLine), out int tx);
                TryParseInt(ReadArg(parser, itemLine), out int ty);
                string text = ReadArg(parser, itemLine);
                string colorName = ReadArg(parser, itemLine);
                if (!string.IsNullOrEmpty(text))
                {
                    listDef.StaticTexts.Add(new MenuDefStaticText(tx, ty, text, centered, string.IsNullOrEmpty(colorName) ? null : colorName));
                    if (!ListMenuTitles.ContainsKey(menuName))
                        ListMenuTitles[menuName] = text;
                }
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.StartsWith("ifOption", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.StartsWith("ifGame", StringComparison.OrdinalIgnoreCase))
            {
                // Collect conditional header tokens on same line (e.g. IfGame(Doom, Strife, Chex), ifOption(SwapMenu), ifOption(ReadThis)).
                string condText = itemKw + " " + ConsumeRestOfLineText(parser, itemLine);
                bool isReadThisCond = itemKw.StartsWith("ifOption", StringComparison.OrdinalIgnoreCase) &&
                                      condText.Contains("readthis", StringComparison.OrdinalIgnoreCase);
                bool takeThen = isReadThisCond ||
                                (itemKw.StartsWith("ifGame", StringComparison.OrdinalIgnoreCase) &&
                                 condText.Contains("doom", StringComparison.OrdinalIgnoreCase));
                if (takeThen)
                    ParseListMenuBody(parser, menuName, listDef, requiresReadThis || isReadThisCond);
                else
                    SkipBraceBlock(parser);

                if (!parser.IsDone() && parser.Peek("else"))
                {
                    parser.ConsumeString();
                    if (!takeThen)
                        ParseListMenuBody(parser, menuName, listDef, requiresReadThis);
                    else
                        SkipBraceBlock(parser);
                }
            }
            else if (itemKw.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                ParseListMenuBody(parser, menuName, listDef, requiresReadThis);
            }
            else
            {
                ConsumeRestOfLine(parser, itemLine);
                if (!parser.IsDone() && parser.Peek('{'))
                    SkipBraceBlock(parser);
            }
        }
        parser.ConsumeIf("}");
    }

    private static bool TryParseInt(string s, out int value) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static void ParseOptionMenuBody(SimpleParser parser, MenuDefOptionMenu menu)
    {
        if (!parser.ConsumeIf("{"))
            return;

        while (!parser.IsDone() && !parser.Peek('}'))
        {
            int itemLine = parser.GetCurrentLine();
            string itemKw = parser.ConsumeString();
            if (itemKw.Equals("Title", StringComparison.OrdinalIgnoreCase))
            {
                if (!parser.IsDone() && !parser.Peek('}') && parser.GetCurrentLine() == itemLine)
                    menu.Title = parser.ConsumeString();
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("StaticText", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.Equals("StaticTextCentered", StringComparison.OrdinalIgnoreCase))
            {
                string label = !parser.IsDone() && !parser.Peek('}') && parser.GetCurrentLine() == itemLine ? parser.ConsumeString() : string.Empty;
                string styleArg = ReadArg(parser, itemLine);
                bool isSectionHeader = IsStaticTextHeaderStyle(styleArg);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.StaticText, Label = label, IsSectionHeader = isSectionHeader });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Option", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cvar = ReadArg(parser, itemLine);
                string values = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.Option, Label = label, CommandOrCVar = cvar, OptionValuesName = values });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("FlagOption", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cvar = ReadArg(parser, itemLine);
                string values = ReadArg(parser, itemLine);
                int.TryParse(ReadArg(parser, itemLine), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int flagBit);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.FlagOption, Label = label, CommandOrCVar = cvar, OptionValuesName = values, FlagBit = Math.Clamp(flagBit, 0, 30) });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("TextField", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cvar = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.TextField, Label = label, CommandOrCVar = cvar });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("PB_TierMarker", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.StaticText, Label = label, IsSectionHeader = true });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Slider", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.Equals("ScaleSlider", StringComparison.OrdinalIgnoreCase))
            {
                bool isScale = itemKw.Equals("ScaleSlider", StringComparison.OrdinalIgnoreCase);
                string label = ReadArg(parser, itemLine);
                string cvar = ReadArg(parser, itemLine);
                double.TryParse(ReadArg(parser, itemLine), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double min);
                double.TryParse(ReadArg(parser, itemLine), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double max);
                double.TryParse(ReadArg(parser, itemLine), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double step);
                string zeroLabel = isScale ? ReadArg(parser, itemLine) : string.Empty;
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.Slider, Label = label, CommandOrCVar = cvar, Min = min, Max = max, Step = step, ZeroLabel = zeroLabel });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("ColorPicker", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cvar = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.ColorPicker, Label = label, CommandOrCVar = cvar });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Submenu", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string target = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.Submenu, Label = label, CommandOrCVar = target });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Command", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cmd = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.Command, Label = label, CommandOrCVar = cmd });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("SafeCommand", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cmd = ReadArg(parser, itemLine);
                string prompt = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.SafeCommand, Label = label, CommandOrCVar = cmd, ConfirmPrompt = prompt });
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                string label = ReadArg(parser, itemLine);
                string cmd = ReadArg(parser, itemLine);
                menu.Items.Add(new MenuDefItem { Kind = MenuDefItemKind.Control, Label = label, CommandOrCVar = cmd });
                ConsumeRestOfLine(parser, itemLine);
            }
            else
            {
                // Generic fallback for custom ZScript OptionMenuItem* subclasses (e.g. *Option, *Slider, *Control,
                // *Command, *SafeCommand, *Submenu, *ColorPicker, *StaticText) with optional tooltip argument.
                TryParseCustomOptionMenuItem(parser, itemKw, itemLine, menu);
                if (!parser.IsDone() && parser.Peek('{'))
                    SkipBraceBlock(parser);
            }
        }
        parser.ConsumeIf("}");
    }

    private static void TryParseCustomOptionMenuItem(SimpleParser parser, string itemKw, int itemLine, MenuDefOptionMenu menu)
    {
        var args = new List<string>();
        while (!parser.IsDone() && !parser.Peek('}') && parser.GetCurrentLine() == itemLine)
        {
            string arg = ReadArg(parser, itemLine);
            if (arg.Length > 0)
                args.Add(arg);
        }

        if (args.Count == 0)
            return;

        static bool TryParseDouble(string s, out double val) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val);

        if (itemKw.EndsWith("Slider", StringComparison.OrdinalIgnoreCase) ||
            itemKw.StartsWith("Slider_", StringComparison.OrdinalIgnoreCase))
        {
            // Detect whether args are (label, tooltip, cvar, min, max, step[, ...]) or (label, cvar, min, max, step[, ...])
            int numStart = -1;
            for (int i = 2; i + 2 < args.Count; i++)
            {
                if (TryParseDouble(args[i], out _) && TryParseDouble(args[i + 1], out _) && TryParseDouble(args[i + 2], out _))
                {
                    numStart = i;
                    break;
                }
            }
            if (numStart >= 2 &&
                TryParseDouble(args[numStart], out double min) &&
                TryParseDouble(args[numStart + 1], out double max) &&
                TryParseDouble(args[numStart + 2], out double step))
            {
                string label = args[0];
                string tooltip = numStart >= 3 ? args[1] : string.Empty;
                string cvar = args[numStart - 1];
                string zeroLabel = itemKw.Contains("Scale", StringComparison.OrdinalIgnoreCase) && numStart + 3 < args.Count
                    ? args[numStart + 3]
                    : string.Empty;
                menu.Items.Add(new MenuDefItem
                {
                    Kind = MenuDefItemKind.Slider,
                    Label = label,
                    Tooltip = tooltip,
                    CommandOrCVar = cvar,
                    Min = min,
                    Max = max,
                    Step = step,
                    ZeroLabel = zeroLabel
                });
            }
            return;
        }

        if ((itemKw.EndsWith("Option", StringComparison.OrdinalIgnoreCase) ||
             itemKw.StartsWith("Option_", StringComparison.OrdinalIgnoreCase)) && args.Count >= 3)
        {
            // Prefix-style Option_* subclasses (e.g. Option_PBVP) use standard (label, cvar, values[, graycheck...]);
            // suffix-style *Option subclasses (e.g. TooltipOption) often place tooltip as arg 1.
            bool isPrefixVariant = itemKw.StartsWith("Option_", StringComparison.OrdinalIgnoreCase);
            bool hasTooltip = !isPrefixVariant && args.Count >= 4 && !TryParseDouble(args[3], out _);
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.Option,
                Label = args[0],
                Tooltip = hasTooltip ? args[1] : string.Empty,
                CommandOrCVar = hasTooltip ? args[2] : args[1],
                OptionValuesName = hasTooltip ? args[3] : args[2]
            });
            return;
        }

        if (itemKw.EndsWith("Control", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
        {
            bool hasTooltip = args.Count >= 3;
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.Control,
                Label = args[0],
                Tooltip = hasTooltip ? args[1] : string.Empty,
                CommandOrCVar = hasTooltip ? args[2] : args[1]
            });
            return;
        }

        if (itemKw.EndsWith("ColorPicker", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
        {
            bool hasTooltip = args.Count >= 3;
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.ColorPicker,
                Label = args[0],
                Tooltip = hasTooltip ? args[1] : string.Empty,
                CommandOrCVar = hasTooltip ? args[2] : args[1]
            });
            return;
        }

        if (itemKw.EndsWith("Submenu", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
        {
            bool hasTooltip = args.Count >= 3 && !TryParseDouble(args[2], out _);
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.Submenu,
                Label = args[0],
                Tooltip = hasTooltip ? args[1] : string.Empty,
                CommandOrCVar = hasTooltip ? args[2] : args[1]
            });
            return;
        }

        if (itemKw.EndsWith("SafeCommand", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
        {
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.SafeCommand,
                Label = args[0],
                CommandOrCVar = args[1],
                ConfirmPrompt = args.Count >= 3 ? args[2] : string.Empty
            });
            return;
        }

        if (itemKw.EndsWith("Command", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
        {
            bool hasTooltip = args.Count >= 3 && !TryParseDouble(args[2], out _);
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.Command,
                Label = args[0],
                Tooltip = hasTooltip ? args[1] : string.Empty,
                CommandOrCVar = hasTooltip ? args[2] : args[1]
            });
            return;
        }

        if (itemKw.Contains("StaticText", StringComparison.OrdinalIgnoreCase))
        {
            string styleArg = args.Count >= 2 ? args[1] : string.Empty;
            menu.Items.Add(new MenuDefItem
            {
                Kind = MenuDefItemKind.StaticText,
                Label = args[0],
                IsSectionHeader = IsStaticTextHeaderStyle(styleArg)
            });
        }
    }

    private static bool IsStaticTextHeaderStyle(string styleArg)
    {
        if (string.IsNullOrWhiteSpace(styleArg))
            return false;

        return styleArg == "1" ||
               styleArg.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               styleArg.Equals("Yellow", StringComparison.OrdinalIgnoreCase) ||
               styleArg.Equals("Gold", StringComparison.OrdinalIgnoreCase) ||
               styleArg.Equals("Red", StringComparison.OrdinalIgnoreCase) ||
               styleArg.Equals("Orange", StringComparison.OrdinalIgnoreCase) ||
               styleArg.Equals("Brick", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadArg(SimpleParser parser, int itemLine)
    {
        if (parser.IsDone() || parser.Peek('}') || parser.GetCurrentLine() != itemLine)
            return string.Empty;
        parser.ConsumeIf(",");
        if (parser.IsDone() || parser.Peek('}') || parser.GetCurrentLine() != itemLine)
            return string.Empty;
        return parser.ConsumeString().TrimEnd(',');
    }

    private static void ConsumeRestOfLine(SimpleParser parser, int itemLine)
    {
        while (!parser.IsDone() && !parser.Peek('}') && parser.GetCurrentLine() == itemLine)
            parser.ConsumeString();
    }

    private static string ConsumeRestOfLineText(SimpleParser parser, int itemLine)
    {
        System.Text.StringBuilder sb = new();
        while (!parser.IsDone() && !parser.Peek('}') && parser.GetCurrentLine() == itemLine)
        {
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(parser.ConsumeString());
        }
        return sb.ToString();
    }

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
}
