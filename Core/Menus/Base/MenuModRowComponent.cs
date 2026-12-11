using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Helion.Menus.Base;

/// <summary>
/// A selectable or informational row rendered for ZDoom MENUDEF OptionMenus
/// (BuyMenu, submenus, mod settings, CVars, sliders, commands, and keybinds).
/// </summary>
public sealed class MenuModRowComponent : IMenuComponent
{
    public string Label { get; }
    public string DisplayLabel { get; }
    public string? Tooltip { get; }
    public string? CostBadge { get; }
    public Func<string>? ValueProvider { get; }
    public Func<Menu?>? Action { get; }
    public Func<Menu?>? DeleteAction { get; }
    public Action? LeftAction { get; }
    public Action? RightAction { get; }
    public Action<int>? StepAction { get; }
    public bool IsHeader { get; }
    public bool IsSectionHeader { get; }
    public bool IsDivider { get; }
    public bool IsSpacer { get; }
    public bool IsControl { get; }
    public bool IsSubmenu { get; }
    public bool IsSlider { get; }
    public double SliderStepCount { get; }
    public bool SupportsKeepOpen { get; }
    public string? RawCommand { get; }
    public bool IsSellItem { get; }
    public int XpCost { get; }
    public int PowerNodeCost { get; }
    public int KeyCost { get; }
    public int ExtraLifeCost { get; }
    public bool HasParsedCost => XpCost > 0 || PowerNodeCost > 0 || KeyCost > 0 || ExtraLifeCost > 0;

    public MenuModRowComponent(
        string label,
        Func<Menu?>? action = null,
        Func<string>? valueProvider = null,
        Action? leftAction = null,
        Action? rightAction = null,
        Func<Menu?>? deleteAction = null,
        Action<int>? stepAction = null,
        bool isHeader = false,
        bool isSectionHeader = false,
        bool isSpacer = false,
        bool isControl = false,
        bool isSubmenu = false,
        bool isSlider = false,
        double sliderStepCount = 0,
        string? tooltip = null,
        string? rawCommand = null,
        bool supportsKeepOpen = false)
    {
        Label = label;
        Tooltip = tooltip;
        RawCommand = rawCommand;
        SupportsKeepOpen = supportsKeepOpen;
        Action = action;
        DeleteAction = deleteAction;
        ValueProvider = valueProvider;
        LeftAction = leftAction;
        RightAction = rightAction;
        StepAction = stepAction;
        IsHeader = isHeader;
        IsSectionHeader = isSectionHeader;
        IsSpacer = isSpacer;
        IsControl = isControl;
        IsSubmenu = isSubmenu;
        IsSlider = isSlider;
        SliderStepCount = sliderStepCount;

        string normalized = NormalizeWhitespace(label);
        IsDivider = isHeader && IsDividerText(normalized);

        if (!isHeader && !isSpacer && !isControl && !isSubmenu && valueProvider == null &&
            TryParsePricedLabel(normalized, out string itemName, out string costBadge, out bool isSell,
                out int xpCost, out int nodeCost, out int keyCost, out int lifeCost))
        {
            DisplayLabel = itemName;
            CostBadge = costBadge;
            IsSellItem = isSell;
            XpCost = xpCost;
            PowerNodeCost = nodeCost;
            KeyCost = keyCost;
            ExtraLifeCost = lifeCost;
        }
        else
        {
            DisplayLabel = normalized;
        }
    }

    public static string NormalizeWhitespace(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        bool prevSpace = true;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\t' || c == ' ' || c == '\r' || c == '\n')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }

    private static bool IsDividerText(string text)
    {
        if (text.Length < 3)
            return false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '-' && c != '=' && c != '_' && c != ' ')
                return false;
        }

        return true;
    }

    /// <summary>
    /// Parses Doom EXP / ZDoom store labels such as:
    ///   ">>> 5000 Xp + 5 Power Nodes <<< - [ Doom Blade Waveslash ]"
    ///   ">>> Sell Key <<< - [ +3 Power Nodes ]"
    ///   "1000 Xp - Chainsaw"
    ///   "3 Keys + 10000 Xp + 10 Power Nodes - Keep Rocketlauncher"
    /// into a clean item name and formatted cost badge with extracted currency requirements.
    /// </summary>
    public static bool TryParsePricedLabel(
        string normalizedLabel,
        out string itemName,
        out string costBadge,
        out bool isSell,
        out int xpCost,
        out int powerNodeCost,
        out int keyCost,
        out int extraLifeCost)
    {
        itemName = string.Empty;
        costBadge = string.Empty;
        isSell = false;
        xpCost = 0;
        powerNodeCost = 0;
        keyCost = 0;
        extraLifeCost = 0;

        if (string.IsNullOrEmpty(normalizedLabel))
            return false;

        string rawCost;
        string rawItem;

        // Pattern 1: ">>> <cost> <<< - [ <item> ]"
        if (normalizedLabel.StartsWith(">>>", StringComparison.Ordinal))
        {
            int endArrows = normalizedLabel.IndexOf("<<<", 3, StringComparison.Ordinal);
            if (endArrows <= 3)
                return false;

            rawCost = normalizedLabel[3..endArrows].Trim();
            string remainder = normalizedLabel[(endArrows + 3)..].Trim();
            if (remainder.StartsWith('-'))
                remainder = remainder[1..].Trim();

            if (remainder.StartsWith('[') && remainder.EndsWith(']') && remainder.Length >= 2)
                rawItem = remainder[1..^1].Trim();
            else
                rawItem = remainder;

            if (string.IsNullOrEmpty(rawCost) || string.IsNullOrEmpty(rawItem))
                return false;
        }
        else
        {
            // Pattern 2: "<cost> - <item>" where <cost> begins with a number or "Sell " and contains a currency keyword.
            int sep = normalizedLabel.IndexOf(" - ", StringComparison.Ordinal);
            if (sep <= 0 || sep + 3 >= normalizedLabel.Length)
                return false;

            rawCost = normalizedLabel[..sep].Trim();
            rawItem = normalizedLabel[(sep + 3)..].Trim();
            if (string.IsNullOrEmpty(rawCost) || string.IsNullOrEmpty(rawItem))
                return false;

            bool looksLikeCostStart = char.IsDigit(rawCost[0]) ||
                                      rawCost.StartsWith("Sell ", StringComparison.OrdinalIgnoreCase);
            if (!looksLikeCostStart || !ContainsCurrencyKeyword(rawCost))
                return false;
        }

        itemName = NormalizeWhitespace(rawItem);
        if (string.IsNullOrEmpty(itemName))
            return false;

        costBadge = ParseAndFormatCost(rawCost, out isSell, out xpCost, out powerNodeCost, out keyCost, out extraLifeCost);
        return !string.IsNullOrEmpty(costBadge);
    }

    private static bool ContainsCurrencyKeyword(string text) =>
        text.Contains("xp", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("power node", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("key", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("extra life", StringComparison.OrdinalIgnoreCase);

    private static string ParseAndFormatCost(
        string rawCost,
        out bool isSell,
        out int xpCost,
        out int powerNodeCost,
        out int keyCost,
        out int extraLifeCost)
    {
        isSell = rawCost.StartsWith("Sell ", StringComparison.OrdinalIgnoreCase);
        xpCost = 0;
        powerNodeCost = 0;
        keyCost = 0;
        extraLifeCost = 0;

        string[] parts = rawCost.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var formattedParts = new List<string>(parts.Length);

        for (int i = 0; i < parts.Length; i++)
        {
            string part = NormalizeWhitespace(parts[i]);
            if (string.IsNullOrEmpty(part))
                continue;

            bool partSell = part.StartsWith("Sell ", StringComparison.OrdinalIgnoreCase);
            if (partSell)
                isSell = true;

            string body = partSell ? part[5..].Trim() : part;
            string prefix = partSell ? "Sell " : string.Empty;

            if (TryReadLeadingInt(body, out int amount, out string unit))
            {
                if (unit.Equals("xp", StringComparison.OrdinalIgnoreCase))
                {
                    xpCost += amount;
                    formattedParts.Add($"{prefix}{amount.ToString("N0", CultureInfo.InvariantCulture)} XP");
                }
                else if (unit.StartsWith("power node", StringComparison.OrdinalIgnoreCase))
                {
                    powerNodeCost += amount;
                    formattedParts.Add($"{prefix}{amount.ToString("N0", CultureInfo.InvariantCulture)} {(amount == 1 ? "Power Node" : "Power Nodes")}");
                }
                else if (unit.StartsWith("key", StringComparison.OrdinalIgnoreCase))
                {
                    keyCost += amount;
                    formattedParts.Add($"{prefix}{amount.ToString("N0", CultureInfo.InvariantCulture)} {(amount == 1 ? "Key" : "Keys")}");
                }
                else if (unit.StartsWith("extra li", StringComparison.OrdinalIgnoreCase))
                {
                    extraLifeCost += amount;
                    formattedParts.Add($"{prefix}{amount.ToString("N0", CultureInfo.InvariantCulture)} {(amount == 1 ? "Extra Life" : "Extra Lives")}");
                }
                else
                {
                    formattedParts.Add(part);
                }
            }
            else if (partSell && body.Equals("Key", StringComparison.OrdinalIgnoreCase))
            {
                keyCost += 1;
                formattedParts.Add("Sell Key");
            }
            else if (partSell && body.Equals("Extra Life", StringComparison.OrdinalIgnoreCase))
            {
                extraLifeCost += 1;
                formattedParts.Add("Sell Extra Life");
            }
            else if (partSell && body.StartsWith("Power Node", StringComparison.OrdinalIgnoreCase))
            {
                powerNodeCost += 1;
                formattedParts.Add("Sell Power Node");
            }
            else
            {
                formattedParts.Add(part);
            }
        }

        return string.Join(" + ", formattedParts);
    }

    private static bool TryReadLeadingInt(string text, out int value, out string remainder)
    {
        value = 0;
        remainder = string.Empty;
        if (string.IsNullOrEmpty(text) || !char.IsDigit(text[0]))
            return false;

        int end = 0;
        while (end < text.Length && char.IsDigit(text[end]))
            end++;

        if (!int.TryParse(text.AsSpan(0, end), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return false;

        remainder = text[end..].Trim();
        return remainder.Length > 0;
    }
}
