using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Helion.Audio.Sounds;
using Helion.Layer.Menus;
using Helion.Menus.Base;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Configs.Impl;
using Helion.Util.Consoles;
using Helion.Util.Loggers;
using Helion.Window;
using Helion.Window.Input;

namespace Helion.Menus.Impl;

/// <summary>
/// Generic interactive menu built dynamically from a UZDoom MENUDEF OptionMenu
/// (such as Doom EXP's BuyMenu, submenus, and DoomExpSettings).
/// </summary>
public sealed class ModOptionMenu : Menu
{
    public const int MaxVisibleRows = 16;

    private static readonly Key[] BindableKeys = BuildBindableKeys();

    private readonly MenuLayer m_parent;
    private readonly MenuDefOptionMenu m_def;
    private string? m_rebindingCommand;
    private string? m_editingTextCVar;
    private string m_editingTextBuffer = string.Empty;
    private IMenuComponent? m_sliderHoldComponent;
    private int m_sliderHoldDirection;
    private int m_sliderHoldRepeats;
    private int m_cachedXp = -1;
    private int m_cachedPowerNodes = -1;
    private int m_cachedKeys = -1;
    private int m_cachedExtraLives = -1;
    private string m_cachedResourceText = string.Empty;
    private const double StatusFeedbackDurationSeconds = 3.0;
    private string? m_statusFeedbackText;
    private bool m_statusFeedbackIsError;
    private int m_statusFeedbackRepeatCount;
    private long m_statusFeedbackTimestamp;

    public string MenuName => m_def.Name;
    public string MenuTitle { get; }
    public bool IsBuyRelatedMenu { get; }
    public int ScrollOffset { get; private set; }
    public int VisibleRowCount { get; set; } = MaxVisibleRows;
    public bool IsCapturingKey => m_rebindingCommand != null || m_editingTextCVar != null;
    public bool IsEditingText => m_editingTextCVar != null;
    public string? CapturingCommand => m_rebindingCommand;

    private static Key[] BuildBindableKeys()
    {
        var all = Enum.GetValues<Key>();
        var list = new List<Key>(all.Length);
        for (int i = 0; i < all.Length; i++)
        {
            Key k = all[i];
            if (k != Key.Unknown && k != Key.Max && k != Key.Escape)
                list.Add(k);
        }
        return list.ToArray();
    }

    public ModOptionMenu(
        MenuLayer parent,
        IWindow window,
        IConfig config,
        HelionConsole console,
        SoundManager soundManager,
        ArchiveCollection archiveCollection,
        MenuDefOptionMenu def)
        : base(window, config, console, soundManager, archiveCollection, topPixelPadding: 8)
    {
        m_parent = parent;
        m_def = def;
        MenuTitle = ResolveLabel(string.IsNullOrEmpty(def.Title) ? def.Name : def.Title);
        ArchiveCollection.Definitions.KeyConf.ApplyDefaultBinds(Config.Keys, ArchiveCollection.IsModCommandActive);

        var components = new List<IMenuComponent>();
        bool hasPricedRow = false;
        bool linksBackToBuyMenu = false;
        foreach (var item in def.Items)
        {
            string label = ResolveLabel(item.Label);
            string? tooltip = string.IsNullOrWhiteSpace(item.Tooltip) ? ResolveAutoTooltip(item.CommandOrCVar) : ResolveLabel(item.Tooltip);
            switch (item.Kind)
            {
                case MenuDefItemKind.StaticText:
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        if (components.Count > 0 && components[^1] is not MenuModRowComponent { IsSpacer: true })
                            components.Add(new MenuModRowComponent(string.Empty, isSpacer: true));
                    }
                    else
                    {
                        var headerRow = new MenuModRowComponent(label, isHeader: true, isSectionHeader: item.IsSectionHeader);
                        bool redundantDividerAfterSection = headerRow.IsDivider &&
                            components.Count > 0 &&
                            components[^1] is MenuModRowComponent { IsSectionHeader: true };
                        if (!redundantDividerAfterSection)
                            components.Add(headerRow);
                    }
                    break;

                case MenuDefItemKind.Submenu:
                {
                    string target = item.CommandOrCVar;
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => OpenSubmenu(target),
                        isSubmenu: true,
                        tooltip: tooltip));
                    break;
                }

                case MenuDefItemKind.Command:
                case MenuDefItemKind.SafeCommand:
                {
                    string cmd = item.CommandOrCVar;
                    if (cmd.Contains("BuyMenu", StringComparison.OrdinalIgnoreCase))
                        linksBackToBuyMenu = true;
                    bool supportsKeepOpen = CommandSupportsKeepOpen(ArchiveCollection.Definitions.KeyConf, cmd);
                    var row = new MenuModRowComponent(
                        label,
                        action: () => ExecuteCommand(cmd),
                        tooltip: tooltip,
                        rawCommand: cmd,
                        supportsKeepOpen: supportsKeepOpen);
                    if (row.CostBadge != null)
                        hasPricedRow = true;
                    components.Add(row);
                    break;
                }

                case MenuDefItemKind.Option:
                {
                    string cvarName = item.CommandOrCVar;
                    string optValuesName = item.OptionValuesName;
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => { StepOption(cvarName, optValuesName, +1); return null; },
                        valueProvider: () => FormatOptionValue(cvarName, optValuesName),
                        leftAction: () => StepOption(cvarName, optValuesName, -1),
                        rightAction: () => StepOption(cvarName, optValuesName, +1),
                        tooltip: tooltip));
                    break;
                }

                case MenuDefItemKind.FlagOption:
                {
                    string cvarName = item.CommandOrCVar;
                    string optValuesName = item.OptionValuesName;
                    int flagBit = item.FlagBit;
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => { ToggleFlagOption(cvarName, flagBit); return null; },
                        valueProvider: () => FormatFlagOptionValue(cvarName, optValuesName, flagBit),
                        leftAction: () => ToggleFlagOption(cvarName, flagBit),
                        rightAction: () => ToggleFlagOption(cvarName, flagBit),
                        tooltip: tooltip));
                    break;
                }

                case MenuDefItemKind.TextField:
                {
                    string cvarName = item.CommandOrCVar;
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => { BeginTextEdit(cvarName); return null; },
                        valueProvider: () => FormatTextFieldValue(cvarName),
                        deleteAction: () => { ResetTextFieldToDefault(cvarName); return null; },
                        tooltip: tooltip));
                    break;
                }

                case MenuDefItemKind.Slider:
                {
                    string cvarName = item.CommandOrCVar;
                    double min = item.Min;
                    double max = item.Max;
                    double step = Math.Abs(item.Step) > 1e-9 ? Math.Abs(item.Step) : 1.0;
                    double stepCount = max > min ? (max - min) / step : 0;
                    string zeroLabel = string.IsNullOrEmpty(item.ZeroLabel) ? string.Empty : ResolveLabel(item.ZeroLabel);
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => { StepSlider(cvarName, min, max, step); return null; },
                        valueProvider: () => FormatSliderValue(cvarName, min, zeroLabel),
                        leftAction: () => StepSlider(cvarName, min, max, -step),
                        rightAction: () => StepSlider(cvarName, min, max, +step),
                        stepAction: steps => StepSlider(cvarName, min, max, steps * step),
                        isSlider: true,
                        sliderStepCount: stepCount,
                        tooltip: tooltip));
                    break;
                }

                case MenuDefItemKind.ColorPicker:
                {
                    string cvarName = item.CommandOrCVar;
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => { StepColorPicker(cvarName, +1); return null; },
                        valueProvider: () => FormatColorPickerValue(cvarName),
                        leftAction: () => StepColorPicker(cvarName, -1),
                        rightAction: () => StepColorPicker(cvarName, +1),
                        tooltip: tooltip));
                    break;
                }

                case MenuDefItemKind.Control:
                {
                    string cmd = item.CommandOrCVar;
                    components.Add(new MenuModRowComponent(
                        label,
                        action: () => { BeginRebind(cmd); return null; },
                        valueProvider: () => FormatControlBinding(cmd),
                        deleteAction: () => { ClearControlBinding(cmd); return null; },
                        isControl: true,
                        tooltip: tooltip));
                    break;
                }
            }
        }

        while (components.Count > 0 && components[^1] is MenuModRowComponent { IsSpacer: true })
            components.RemoveAt(components.Count - 1);

        if (components.Count == 0)
            components.Add(new MenuModRowComponent("(Empty Menu)", isHeader: true));

        IsBuyRelatedMenu = def.Name.Equals("BuyMenu", StringComparison.OrdinalIgnoreCase) ||
                           hasPricedRow ||
                           linksBackToBuyMenu;

        Components = Components.AddRange(components);
        SetToFirstActiveComponent();
        EnsureSelectedVisible();
    }

    public override void HandleInput(IConsumableInput input)
    {
        if (m_editingTextCVar != null)
        {
            HandleTextEditInput(input);
            input.ConsumeAll();
            return;
        }

        if (m_rebindingCommand != null)
        {
            HandleKeyCaptureInput(input);
            input.ConsumeAll();
            return;
        }

        if (CurrentComponent is MenuModRowComponent row)
        {
            bool anyLeftDown = input.Manager.IsKeyDown(Key.Left) || input.Manager.IsKeyDown(Key.DPadLeft);
            bool anyRightDown = input.Manager.IsKeyDown(Key.Right) || input.Manager.IsKeyDown(Key.DPadRight);
            if ((!anyLeftDown && !anyRightDown) || !ReferenceEquals(m_sliderHoldComponent, row))
                ResetSliderHold();

            bool leftFresh = input.Manager.IsKeyPressed(Key.Left) || input.Manager.IsKeyPressed(Key.DPadLeft);
            bool rightFresh = input.Manager.IsKeyPressed(Key.Right) || input.Manager.IsKeyPressed(Key.DPadRight);

            bool left = row.LeftAction != null &&
                        (input.ConsumePressOrContinuousHold(Key.Left) || input.ConsumePressOrContinuousHold(Key.DPadLeft));
            bool right = row.RightAction != null &&
                         (input.ConsumePressOrContinuousHold(Key.Right) || input.ConsumePressOrContinuousHold(Key.DPadRight));

            if (left || right)
            {
                int dir = left ? -1 : 1;
                bool fresh = left ? leftFresh : rightFresh;
                if (fresh || !ReferenceEquals(m_sliderHoldComponent, row) || m_sliderHoldDirection != dir)
                {
                    m_sliderHoldComponent = row;
                    m_sliderHoldDirection = dir;
                    m_sliderHoldRepeats = 0;
                }
                else
                {
                    m_sliderHoldRepeats++;
                }

                SoundManager.PlayStaticSound(Constants.MenuSounds.Change);
                if (row.StepAction != null)
                {
                    bool shiftHeld = input.Manager.IsKeyDown(Key.ShiftLeft) || input.Manager.IsKeyDown(Key.ShiftRight);
                    int mult = ComputeSliderStepMultiplier(row.SliderStepCount, m_sliderHoldRepeats, shiftHeld);
                    row.StepAction(dir * mult);
                }
                else if (left && row.LeftAction != null)
                {
                    row.LeftAction();
                }
                else if (right && row.RightAction != null)
                {
                    row.RightAction();
                }
            }
            else if (row.DeleteAction != null &&
                     ((row.IsControl && input.ConsumeKeyPressed(Key.Backspace)) ||
                      input.ConsumeKeyPressed(Key.Delete)))
            {
                row.DeleteAction();
            }
        }
        else
        {
            ResetSliderHold();
        }

        if (input.ConsumePressOrMenuHold(Key.PageUp))
            MoveSelectionBy(-Math.Max(1, VisibleRowCount / 2));
        else if (input.ConsumePressOrMenuHold(Key.PageDown))
            MoveSelectionBy(Math.Max(1, VisibleRowCount / 2));

        int scroll = input.ConsumeScroll();
        if (scroll != 0)
            ScrollBy(-scroll * 3);

        EnsureSelectedVisible();
    }

    private void MoveSelectionBy(int delta)
    {
        if (delta < 0)
        {
            for (int i = 0; i < -delta; i++)
                MoveToPreviousComponent();
        }
        else
        {
            for (int i = 0; i < delta; i++)
                MoveToNextComponent();
        }
    }

    private void ScrollBy(int delta)
    {
        int visible = Math.Max(1, VisibleRowCount);
        int maxScroll = Math.Max(0, Components.Count - visible);
        if (maxScroll == 0)
            return;

        ScrollOffset = Math.Clamp(ScrollOffset + delta, 0, maxScroll);
        if (ComponentIndex.HasValue && (ComponentIndex.Value < ScrollOffset || ComponentIndex.Value >= ScrollOffset + visible))
        {
            int target = Math.Clamp(ComponentIndex.Value, ScrollOffset, Math.Min(Components.Count - 1, ScrollOffset + visible - 1));
            for (int offset = 0; offset < visible; offset++)
            {
                int idx = delta > 0 ? ScrollOffset + offset : Math.Min(Components.Count - 1, ScrollOffset + visible - 1 - offset);
                if (idx >= 0 && idx < Components.Count && Components[idx].HasAction)
                {
                    SetComponentIndex(idx);
                    return;
                }
            }

            if (Components[target].HasAction)
                SetComponentIndex(target);
        }
    }

    public bool TryGetPlayerResources(out int xp, out int powerNodes, out int keys, out int extraLives)
    {
        xp = 0;
        powerNodes = 0;
        keys = 0;
        extraLives = 0;

        var world = m_parent.Manager.WorldLayer?.World;
        if (world == null)
            return false;

        var composer = world.EntityManager.DefinitionComposer;
        if (composer.GetByName("PointDummy") == null && composer.GetByName("WeaponToken") == null)
            return false;

        var inv = world.Player.Inventory;
        xp = inv.Amount("PointDummy");
        powerNodes = inv.Amount("WeaponToken");
        keys = inv.Amount("LootboxKey");
        extraLives = inv.Amount("ExtraLife");
        return true;
    }

    public string? GetFormattedResourceSummary()
    {
        if (!IsBuyRelatedMenu || !TryGetPlayerResources(out int xp, out int powerNodes, out int keys, out int extraLives))
            return null;

        if (xp != m_cachedXp || powerNodes != m_cachedPowerNodes || keys != m_cachedKeys || extraLives != m_cachedExtraLives)
        {
            m_cachedXp = xp;
            m_cachedPowerNodes = powerNodes;
            m_cachedKeys = keys;
            m_cachedExtraLives = extraLives;

            string xpStr = xp.ToString("N0", CultureInfo.InvariantCulture);
            m_cachedResourceText = extraLives > 0
                ? $"XP: {xpStr}   |   Power Nodes: {powerNodes}   |   Keys: {keys}   |   Extra Lives: {extraLives}"
                : $"XP: {xpStr}   |   Power Nodes: {powerNodes}   |   Keys: {keys}";
        }

        return m_cachedResourceText;
    }

    public bool? CanAfford(MenuModRowComponent row)
    {
        if (!row.HasParsedCost || !TryGetPlayerResources(out int xp, out int powerNodes, out int keys, out int extraLives))
            return null;

        return xp >= row.XpCost &&
               powerNodes >= row.PowerNodeCost &&
               keys >= row.KeyCost &&
               extraLives >= row.ExtraLifeCost;
    }

    public void BeginRebind(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return;
        m_rebindingCommand = command;
    }

    private void HandleKeyCaptureInput(IConsumableInput input)
    {
        if (input.ConsumeKeyPressed(Key.Escape))
        {
            m_rebindingCommand = null;
            SoundManager.PlayStaticSound(Constants.MenuSounds.Clear);
            return;
        }

        if (!TryConsumeAnyBindableKey(input, out Key pressedKey))
            return;

        ApplyControlBinding(m_rebindingCommand!, pressedKey);
        m_rebindingCommand = null;
        SoundManager.PlayStaticSound(Constants.MenuSounds.Choose);
    }

    private static bool TryConsumeAnyBindableKey(IConsumableInput input, out Key key)
    {
        for (int i = 0; i < BindableKeys.Length; i++)
        {
            key = BindableKeys[i];
            if (input.ConsumeKeyPressed(key))
                return true;
        }

        int scroll = input.ConsumeScroll();
        if (scroll != 0)
        {
            key = scroll < 0 ? Key.MouseWheelDown : Key.MouseWheelUp;
            return true;
        }

        key = Key.Unknown;
        return false;
    }

    public void ApplyControlBinding(string command, Key key)
    {
        if (key == Key.Unknown || key == Key.Escape || string.IsNullOrWhiteSpace(command))
            return;

        // Remove previous binding(s) for this mod control command so rebinding replaces the key cleanly.
        var mapping = Config.Keys.GetKeyMapping();
        var oldKeysForCommand = new List<Key>();
        var conflictingCommands = new List<string>();
        for (int i = 0; i < mapping.Count; i++)
        {
            var item = mapping[i];
            if (item.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
            {
                oldKeysForCommand.Add(item.Key);
            }
            else if (item.Key == key && !item.Command.StartsWith("AutoMap", StringComparison.OrdinalIgnoreCase))
            {
                conflictingCommands.Add(item.Command);
            }
        }

        for (int i = 0; i < oldKeysForCommand.Count; i++)
            Config.Keys.Remove(oldKeysForCommand[i], command);

        for (int i = 0; i < conflictingCommands.Count; i++)
            Config.Keys.Remove(key, conflictingCommands[i]);

        Config.Keys.Add(key, command);
        WriteConfigFile();
    }

    public void ClearControlBinding(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return;

        var mapping = Config.Keys.GetKeyMapping();
        var keysToRemove = new List<Key>();
        for (int i = 0; i < mapping.Count; i++)
        {
            if (mapping[i].Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                keysToRemove.Add(mapping[i].Key);
        }

        for (int i = 0; i < keysToRemove.Count; i++)
            Config.Keys.Remove(keysToRemove[i], command);

        if (keysToRemove.Count > 0)
        {
            SoundManager.PlayStaticSound(Constants.MenuSounds.Change);
            WriteConfigFile();
        }
    }

    private string FormatControlBinding(string command)
    {
        if (m_rebindingCommand != null && m_rebindingCommand.Equals(command, StringComparison.OrdinalIgnoreCase))
            return "Press a key...";

        var mapping = Config.Keys.GetEffectiveKeyMapping();
        List<string>? bound = null;
        for (int i = 0; i < mapping.Count; i++)
        {
            if (mapping[i].Command.Equals(command, StringComparison.OrdinalIgnoreCase))
            {
                bound ??= [];
                string keyText = FormatKeyDisplayName(mapping[i].Key);
                if (!bound.Contains(keyText))
                    bound.Add(keyText);
            }
        }

        return bound == null || bound.Count == 0 ? "None" : string.Join(", ", bound);
    }

    private static string FormatKeyDisplayName(Key key) => key switch
    {
        Key.Zero => "0",
        Key.One => "1",
        Key.Two => "2",
        Key.Three => "3",
        Key.Four => "4",
        Key.Five => "5",
        Key.Six => "6",
        Key.Seven => "7",
        Key.Eight => "8",
        Key.Nine => "9",
        Key.MouseLeft => "Mouse1",
        Key.MouseRight => "Mouse2",
        Key.MouseMiddle => "Mouse3",
        Key.MouseCustom1 => "Mouse4",
        Key.MouseCustom2 => "Mouse5",
        Key.MouseWheelUp => "MWheelUp",
        Key.MouseWheelDown => "MWheelDn",
        Key.ControlLeft => "LCtrl",
        Key.ControlRight => "RCtrl",
        Key.ShiftLeft => "LShift",
        Key.ShiftRight => "RShift",
        Key.AltLeft => "LAlt",
        Key.AltRight => "RAlt",
        _ => key.ToString()
    };

    private void WriteConfigFile()
    {
        if (Config is FileConfig fileConfig && !fileConfig.Write())
            HelionLog.Error("Unable to write mod menu changes to the config file.");
    }

    public void EnsureSelectedVisible()
    {
        int visible = Math.Max(1, VisibleRowCount);
        if (ComponentIndex == null)
            return;

        int idx = ComponentIndex.Value;
        if (idx < ScrollOffset)
            ScrollOffset = idx;
        else if (idx >= ScrollOffset + visible)
            ScrollOffset = idx - visible + 1;

        int maxScroll = Math.Max(0, Components.Count - visible);
        ScrollOffset = Math.Clamp(ScrollOffset, 0, maxScroll);
    }

    private ModOptionMenu? OpenSubmenu(string target)
    {
        if (ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue(target, out var subDef))
            return new ModOptionMenu(m_parent, Window, Config, Console, SoundManager, ArchiveCollection, subDef);
        return null;
    }

    public static bool CommandSupportsKeepOpen(KeyConfDefinition keyConf, string rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return false;

        var expanded = keyConf.ExpandCommands(rawCommand);
        bool hasCloseMenu = false;
        bool hasOtherAction = false;
        for (int i = 0; i < expanded.Count; i++)
        {
            string cmd = expanded[i];
            if (string.IsNullOrWhiteSpace(cmd))
                continue;

            int space = cmd.IndexOf(' ');
            string verb = space >= 0 ? cmd[..space] : cmd;
            if (verb.Equals("CloseMenu", StringComparison.OrdinalIgnoreCase))
                hasCloseMenu = true;
            else if (!verb.Equals("wait", StringComparison.OrdinalIgnoreCase))
                hasOtherAction = true;
        }

        return hasCloseMenu && hasOtherAction;
    }

    public void SetStatusFeedback(string message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        long now = Stopwatch.GetTimestamp();
        bool stillActive = m_statusFeedbackText != null &&
                           (now - m_statusFeedbackTimestamp) < StatusFeedbackDurationSeconds * Stopwatch.Frequency;
        if (stillActive &&
            m_statusFeedbackIsError == isError &&
            string.Equals(m_statusFeedbackText, message, StringComparison.Ordinal))
        {
            m_statusFeedbackRepeatCount++;
        }
        else
        {
            m_statusFeedbackText = message;
            m_statusFeedbackIsError = isError;
            m_statusFeedbackRepeatCount = 1;
        }

        m_statusFeedbackTimestamp = now;
    }

    public bool TryGetActiveStatusFeedback(out string message, out bool isError)
    {
        if (m_statusFeedbackText != null)
        {
            double elapsedSeconds = (Stopwatch.GetTimestamp() - m_statusFeedbackTimestamp) / (double)Stopwatch.Frequency;
            if (elapsedSeconds < StatusFeedbackDurationSeconds)
            {
                message = m_statusFeedbackRepeatCount > 1
                    ? $"{m_statusFeedbackText} (x{m_statusFeedbackRepeatCount})"
                    : m_statusFeedbackText;
                isError = m_statusFeedbackIsError;
                return true;
            }

            m_statusFeedbackText = null;
            m_statusFeedbackRepeatCount = 0;
        }

        message = string.Empty;
        isError = false;
        return false;
    }

    public Menu? ExecuteCommand(string rawCommand, bool keepOpen = false)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return null;

        m_parent.ExecuteModCommand(rawCommand, keepOpen, this);
        return null;
    }

    private string ResolveLabel(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string text = raw;
        if (raw.StartsWith('$'))
        {
            string looked = ArchiveCollection.Language.GetMessage(raw);
            text = !string.IsNullOrEmpty(looked) ? looked : raw[1..];
        }

        return SanitizeMenuLabel(text);
    }

    private string? ResolveAutoTooltip(string commandOrCVar)
    {
        if (string.IsNullOrWhiteSpace(commandOrCVar))
            return null;

        string key = "$TIP_" + commandOrCVar.Trim().Replace(' ', '_');
        string looked = ArchiveCollection.Language.GetMessage(key);
        if (string.IsNullOrEmpty(looked))
            return null;

        string sanitized = SanitizeMenuLabel(looked);
        return string.IsNullOrEmpty(sanitized) ? null : sanitized;
    }

    public static string SanitizeMenuLabel(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new System.Text.StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if ((c == '\\' && i + 1 < raw.Length && (raw[i + 1] == 'c' || raw[i + 1] == 'C')) || c == '\x1c')
            {
                int next = c == '\\' ? i + 2 : i + 1;
                if (next < raw.Length && raw[next] == '[')
                {
                    int close = raw.IndexOf(']', next + 1);
                    if (close >= 0)
                    {
                        i = close;
                        continue;
                    }
                }
                if (next < raw.Length)
                {
                    i = next;
                    continue;
                }
            }
            if (c == '\r' || c == '\n')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
                continue;
            }
            if (c == '↳' || c == '→')
            {
                sb.Append("> ");
                continue;
            }
            if (c >= 0x20 && c <= 0x7E)
                sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    private void BeginTextEdit(string cvarName)
    {
        m_editingTextCVar = cvarName;
        m_editingTextBuffer = GetCVarString(cvarName);
        if (m_editingTextBuffer == "0" &&
            (!ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(cvarName, out var entry) || entry.DefaultValue.Length == 0))
            m_editingTextBuffer = string.Empty;
        SoundManager.PlayStaticSound(Constants.MenuSounds.Choose);
    }

    private void HandleTextEditInput(IConsumableInput input)
    {
        if (input.ConsumeKeyPressed(Key.Escape))
        {
            m_editingTextCVar = null;
            SoundManager.PlayStaticSound(Constants.MenuSounds.Backup);
            return;
        }

        if (input.ConsumeKeyPressed(Key.Enter))
        {
            string target = m_editingTextCVar!;
            m_editingTextCVar = null;
            string committed = m_editingTextBuffer;
            if (committed.Length == 0 &&
                ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(target, out var cvarEntry) &&
                cvarEntry.DefaultValue.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                committed = cvarEntry.DefaultValue;
            }
            SetCVarString(target, committed);
            SoundManager.PlayStaticSound(Constants.MenuSounds.Choose);
            return;
        }

        if (input.ConsumePressOrMenuHold(Key.Backspace))
        {
            if (m_editingTextBuffer.Length > 0)
                m_editingTextBuffer = m_editingTextBuffer[..^1];
        }

        var typed = input.ConsumeTypedCharacters();
        if (!typed.IsEmpty)
        {
            for (int i = 0; i < typed.Length; i++)
            {
                char ch = typed[i];
                if (ch >= 0x20 && ch <= 0x7E && m_editingTextBuffer.Length < 48)
                    m_editingTextBuffer += ch;
            }
        }
    }

    private void ResetTextFieldToDefault(string cvarName)
    {
        string defaultValue = string.Empty;
        if (ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(cvarName, out var entry))
            defaultValue = entry.DefaultValue;
        SetCVarString(cvarName, defaultValue);
        SoundManager.PlayStaticSound(Constants.MenuSounds.Change);
    }

    private string FormatTextFieldValue(string cvarName)
    {
        if (m_editingTextCVar != null && m_editingTextCVar.Equals(cvarName, StringComparison.OrdinalIgnoreCase))
            return m_editingTextBuffer + "_";

        string raw = GetCVarString(cvarName);
        return string.IsNullOrEmpty(raw) ? "(empty)" : raw;
    }

    private string FormatFlagOptionValue(string cvarName, string valuesName, int flagBit)
    {
        int mask = 1 << Math.Clamp(flagBit, 0, 30);
        int currentInt = 0;
        if (double.TryParse(GetCVarString(cvarName), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            currentInt = (int)Math.Round(d);

        bool isSet = (currentInt & mask) != 0;
        string targetVal = isSet ? "1" : "0";
        var choices = GetOptionChoices(valuesName);
        foreach (var (val, lbl) in choices)
        {
            if (ValuesMatch(targetVal, val))
                return ResolveLabel(lbl);
        }

        return isSet ? "On" : "Off";
    }

    private void ToggleFlagOption(string cvarName, int flagBit)
    {
        int mask = 1 << Math.Clamp(flagBit, 0, 30);
        int currentInt = 0;
        if (double.TryParse(GetCVarString(cvarName), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            currentInt = (int)Math.Round(d);

        int nextInt = currentInt ^ mask;
        SetCVarString(cvarName, nextInt.ToString(CultureInfo.InvariantCulture));
    }

    private string GetCVarString(string name)
    {
        var world = m_parent.Manager.WorldLayer?.World;
        var rt = world?.ZScriptRuntime;
        if (rt != null)
        {
            var cv = rt.GetCVar(name);
            if (cv != null)
                return cv.StringValue;
        }

        if (Config.TryGetSavedCVarValue(name, out string savedValue))
            return savedValue;

        if (ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(name, out var entry))
            return entry.DefaultValue;

        if (World.WorldBase.TryGetBuiltInCVarDefault(name, out string builtInDefault))
            return builtInDefault;

        return "0";
    }

    private void SetCVarString(string name, string value)
    {
        var world = m_parent.Manager.WorldLayer?.World;
        var rt = world?.ZScriptRuntime;
        if (rt != null)
        {
            var cv = rt.GetCVar(name);
            if (cv != null)
                cv.SetString(value);
            else
                rt.SetOrCreateCVar(name, CVarInfoType.String, value);
        }

        Config.SetSavedCVarValue(name, value);
        world?.OnModCVarChanged(name);

        WriteConfigFile();
    }

    private List<(string Value, string Label)> GetOptionChoices(string valuesName) =>
        ArchiveCollection.Definitions.MenuDef.ResolveOptionValues(valuesName);

    private string FormatOptionValue(string cvarName, string valuesName)
    {
        string current = GetCVarString(cvarName);
        var choices = GetOptionChoices(valuesName);

        foreach (var (val, lbl) in choices)
        {
            if (ValuesMatch(current, val))
                return ResolveLabel(lbl);
        }

        return current;
    }

    private void StepOption(string cvarName, string valuesName, int delta)
    {
        string current = GetCVarString(cvarName);
        var choices = GetOptionChoices(valuesName);
        if (choices.Count == 0)
            return;

        int idx = 0;
        for (int i = 0; i < choices.Count; i++)
        {
            if (ValuesMatch(current, choices[i].Value))
            {
                idx = i;
                break;
            }
        }

        int next = (idx + delta) % choices.Count;
        if (next < 0) next += choices.Count;
        SetCVarString(cvarName, choices[next].Value);
    }

    private static readonly (string Hex, string Label)[] ColorPickerPresets =
    [
        ("ff ff ff", "White (#FFFFFF)"),
        ("ff f0 c8", "Warm White (#FFF0C8)"),
        ("b8 dc ff", "Cool Blue (#B8DCFF)"),
        ("ff d0 50", "Gold (#FFD050)"),
        ("ff 90 30", "Amber (#FF9030)"),
        ("ff 40 40", "Red (#FF4040)"),
        ("40 ff 60", "Green (#40FF60)"),
        ("40 ff ff", "Cyan (#40FFFF)"),
        ("c0 60 ff", "Purple (#C060FF)")
    ];

    private string FormatColorPickerValue(string cvarName)
    {
        string raw = GetCVarString(cvarName).Trim();
        string norm = NormalizeHexColor(raw);
        for (int i = 0; i < ColorPickerPresets.Length; i++)
        {
            if (NormalizeHexColor(ColorPickerPresets[i].Hex) == norm)
                return ColorPickerPresets[i].Label;
        }
        return string.IsNullOrEmpty(raw) ? "White (#FFFFFF)" : $"#{norm}";
    }

    private void StepColorPicker(string cvarName, int delta)
    {
        string norm = NormalizeHexColor(GetCVarString(cvarName));
        int idx = 0;
        for (int i = 0; i < ColorPickerPresets.Length; i++)
        {
            if (NormalizeHexColor(ColorPickerPresets[i].Hex) == norm)
            {
                idx = i;
                break;
            }
        }
        int next = (idx + delta) % ColorPickerPresets.Length;
        if (next < 0) next += ColorPickerPresets.Length;
        SetCVarString(cvarName, ColorPickerPresets[next].Hex);
    }

    private static string NormalizeHexColor(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "FFFFFF";
        Span<char> buf = stackalloc char[6];
        int len = 0;
        for (int i = 0; i < raw.Length && len < 6; i++)
        {
            char c = raw[i];
            if (Uri.IsHexDigit(c))
                buf[len++] = char.ToUpperInvariant(c);
        }
        return len == 6 ? new string(buf) : raw.Trim().ToUpperInvariant();
    }

    private string FormatSliderValue(string cvarName, double min = 0, string zeroLabel = "")
    {
        string raw = GetCVarString(cvarName);
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            if (!string.IsNullOrEmpty(zeroLabel) && Math.Abs(v - min) < 1e-4)
                return zeroLabel;
            return Math.Abs(v - Math.Round(v)) < 1e-4 ? ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) : v.ToString("0.##", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    private void ResetSliderHold()
    {
        m_sliderHoldComponent = null;
        m_sliderHoldDirection = 0;
        m_sliderHoldRepeats = 0;
    }

    public static int ComputeSliderStepMultiplier(double totalSteps, int holdRepeats, bool shiftHeld)
    {
        if (shiftHeld)
        {
            if (totalSteps >= 500)
                return RoundToNearestFive(Math.Clamp((int)Math.Round(totalSteps / 40.0), 15, 50));
            if (totalSteps >= 100)
                return 10;
            return totalSteps >= 20 ? 5 : 2;
        }

        if (holdRepeats <= 0 || totalSteps < 50)
            return 1;

        // Keep initial hold repeats fine-grained for single-point adjustments, then accelerate smoothly
        // proportionally to slider range so wide sliders (e.g. 0..1920) traverse comfortably in ~2 seconds.
        if (holdRepeats <= 4)
            return 1;

        if (totalSteps >= 500)
        {
            if (holdRepeats <= 14)
                return 5;
            if (holdRepeats <= 29)
                return 15;
            return RoundToNearestFive(Math.Clamp((int)Math.Round(totalSteps / 40.0), 25, 50));
        }

        if (totalSteps >= 100)
        {
            if (holdRepeats <= 14)
                return 2;
            if (holdRepeats <= 29)
                return 5;
            return 10;
        }

        return holdRepeats <= 14 ? 1 : 2;
    }

    private static int RoundToNearestFive(int value) => Math.Max(5, ((value + 2) / 5) * 5);

    private void StepSlider(string cvarName, double min, double max, double delta)
    {
        double cur = 0;
        if (double.TryParse(GetCVarString(cvarName), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            cur = parsed;

        double next = Math.Clamp(Math.Round((cur + delta) * 1000.0) / 1000.0, min, max);
        SetCVarString(cvarName, next.ToString(CultureInfo.InvariantCulture));
    }

    private static bool ValuesMatch(string a, string b)
    {
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
            return true;
        if (bool.TryParse(a, out bool ba))
            a = ba ? "1" : "0";
        if (bool.TryParse(b, out bool bb))
            b = bb ? "1" : "0";
        if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double da) &&
            double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double db))
            return Math.Abs(da - db) < 1e-6;
        return a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }
}
