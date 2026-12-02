using System;
using System.Collections.Generic;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.ZDoom;

/// <summary>
/// Parses standard ZDoom ALTHUDCF lumps mapping Health, Armor, Ammo, and Inventory class names to HUD icon patches
/// (e.g., `Fuel FUELA0`, `Health MEDIA0`, `%Clip CLIPA0`).
/// </summary>
public sealed class AltHudCfDefinition
{
    public Dictionary<string, string> ItemIcons { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string HealthIcon { get; private set; } = string.Empty;
    public string ArmorIcon { get; private set; } = string.Empty;

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            int line = parser.GetCurrentLine();
            string item = parser.ConsumeString();
            if (parser.IsDone() || parser.GetCurrentLine() != line)
                continue;

            string icon = parser.ConsumeString();
            while (!parser.IsDone() && parser.GetCurrentLine() == line)
                parser.ConsumeString();

            if (string.IsNullOrWhiteSpace(item) || string.IsNullOrWhiteSpace(icon))
                continue;

            // Optional '%' prefix in ALTHUDCF indicates graphic-name lookup (still stores item -> icon mapping)
            string cleanItem = item[0] == '%' ? item[1..] : item;
            if (string.IsNullOrWhiteSpace(cleanItem))
                continue;

            if (cleanItem.Equals("Health", StringComparison.OrdinalIgnoreCase))
            {
                HealthIcon = icon.Equals("0", StringComparison.Ordinal) ? string.Empty : icon;
                continue;
            }

            if (cleanItem.Equals("Armor", StringComparison.OrdinalIgnoreCase))
            {
                ArmorIcon = icon.Equals("0", StringComparison.Ordinal) ? string.Empty : icon;
                continue;
            }

            if (icon.Equals("0", StringComparison.Ordinal))
                ItemIcons.Remove(cleanItem);
            else
                ItemIcons[cleanItem] = icon;
        }
    }

    public bool TryGetIcon(string className, out string icon)
    {
        if (!string.IsNullOrEmpty(className) && ItemIcons.TryGetValue(className, out icon!))
            return true;
        icon = string.Empty;
        return false;
    }
}
