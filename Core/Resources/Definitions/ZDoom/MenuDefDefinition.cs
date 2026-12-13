using System;
using System.Collections.Generic;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.ZDoom;

public enum MenuDefItemKind
{
    StaticText,
    Option,
    Slider,
    Submenu,
    Command,
    SafeCommand,
    Control,
    ColorPicker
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
}

/// <summary>
/// Parses UZDoom MENUDEF lumps (ListMenu, OptionMenu, AddOptionMenu, OptionValue) so ZScript/Voxel/Doom EXP
/// menus (such as BuyMenu and DoomExpSettings) render and execute cleanly in Helion's menu UI.
/// </summary>
public sealed class MenuDefDefinition
{
    public Dictionary<string, MenuDefOptionMenu> OptionMenus { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<(string Value, string Label)>> OptionValues { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<MenuDefListMenuItem>> ListMenus { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ListMenuTitles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void PopulateMenuCVars(HashSet<string> target)
    {
        foreach (var menu in OptionMenus.Values)
        {
            foreach (var item in menu.Items)
            {
                if ((item.Kind is MenuDefItemKind.Option or MenuDefItemKind.Slider or MenuDefItemKind.ColorPicker) &&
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
                if ((item.Kind is MenuDefItemKind.Option or MenuDefItemKind.Slider or MenuDefItemKind.ColorPicker) &&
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
                if (!ListMenus.TryGetValue(menuName, out var list) || !append)
                {
                    list = [];
                    ListMenus[menuName] = list;
                    if (!append)
                        ListMenuTitles.Remove(menuName);
                }
                ParseListMenuBody(parser, menuName, list);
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

    private void ParseListMenuBody(SimpleParser parser, string menuName, List<MenuDefListMenuItem> items)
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
                    items.Add(new MenuDefListMenuItem
                    {
                        IsPatch = isPatch,
                        PatchOrText = patchOrText,
                        HotKey = hotKey,
                        TargetMenu = target
                    });
                }
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.Equals("StaticText", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.Equals("StaticTextCentered", StringComparison.OrdinalIgnoreCase))
            {
                // Format: StaticText[Centered] x, y, "text" [, color]
                _ = ReadArg(parser, itemLine);
                _ = ReadArg(parser, itemLine);
                string text = ReadArg(parser, itemLine);
                if (!string.IsNullOrEmpty(text) && !ListMenuTitles.ContainsKey(menuName))
                    ListMenuTitles[menuName] = text;
                ConsumeRestOfLine(parser, itemLine);
            }
            else if (itemKw.StartsWith("ifOption", StringComparison.OrdinalIgnoreCase) ||
                     itemKw.StartsWith("ifGame", StringComparison.OrdinalIgnoreCase))
            {
                // Collect conditional header tokens on same line (e.g. IfGame(Doom, Strife, Chex));
                // for IfOption(SwapMenu), default is false so the else branch is taken.
                string condText = itemKw + " " + ConsumeRestOfLineText(parser, itemLine);
                bool takeThen = itemKw.StartsWith("ifGame", StringComparison.OrdinalIgnoreCase) &&
                                condText.Contains("doom", StringComparison.OrdinalIgnoreCase);
                if (takeThen)
                    ParseListMenuBody(parser, menuName, items);
                else
                    SkipBraceBlock(parser);

                if (!parser.IsDone() && parser.Peek("else"))
                {
                    parser.ConsumeString();
                    if (!takeThen)
                        ParseListMenuBody(parser, menuName, items);
                    else
                        SkipBraceBlock(parser);
                }
            }
            else if (itemKw.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                ParseListMenuBody(parser, menuName, items);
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

        if (itemKw.EndsWith("Slider", StringComparison.OrdinalIgnoreCase))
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

        if (itemKw.EndsWith("Option", StringComparison.OrdinalIgnoreCase) && args.Count >= 3)
        {
            // Custom *Option widgets with 4+ args often place a tooltip as arg 1: (label, tooltip, cvar, values)
            bool hasTooltip = args.Count >= 4 && !TryParseDouble(args[3], out _);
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
