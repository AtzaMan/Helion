using System;
using System.Collections.Generic;
using System.Linq;
using Helion.Audio.Sounds;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Menus.Impl;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util.Configs;
using Helion.Util.Configs.Extensions;
using Helion.Util.Configs.Impl;
using Helion.Util.Configs.Options;
using Helion.Util.Extensions;
using Helion.Window;
using Helion.Window.Input;
using NLog;
using static Helion.Util.Constants;

namespace Helion.Layer.Options.Sections;

public class KeyBindingSection : IOptionSection
{
    private const string Font = Fonts.Options;

    struct CommandKeys
    {
        public readonly string Command;
        public readonly string Name;
        public readonly List<Key> Keys;

        public CommandKeys(string command, string name)
        {
            Command = command;
            Name = name;
            Keys = new List<Key>();
        }

        public CommandKeys(string command, string name, List<Key> keys)
        {
            Command = command;
            Name = name;
            Keys = keys;
        }
    }

    private sealed class CommandGroup(string title)
    {
        public string Title { get; } = title;
        public List<CommandKeys> Commands { get; } = [];
    }

    public event EventHandler<LockEvent>? OnLockChanged;
    public event EventHandler<RowEvent>? OnRowChanged;
    public event EventHandler<string>? OnError;
    public int OffsetY { get; set; }

    public OptionSectionType OptionType => OptionSectionType.Keys;
    public string Title => "Keys";
    public bool CurrentlyBinding => m_updatingKeyBinding;
    private readonly Key[] AllKeys = Enum.GetValues<Key>();
    private readonly IConfig m_config;
    private readonly ArchiveCollection? m_archiveCollection;
    private readonly Func<string, bool>? m_isCommandActive;
    private readonly BoxList m_menuPositionList = new();
    private readonly SoundManager m_soundManager;
    private readonly List<CommandGroup> m_groups = [];
    private readonly List<CommandKeys> m_commandToKeys = new();
    private readonly Dictionary<string, int> m_commandToIndex = new(StringComparer.OrdinalIgnoreCase);
    private Vec2I m_mousePos;
    private int m_renderHeight;
    private (int, int) m_selectedRender;
    private int m_currentRow;
    private int m_lastY;
    private bool m_updatingKeyBinding;
    private bool m_updateRow;
    private bool m_updateMouse;
    private bool m_configUpdated;

    public KeyBindingSection(
        IConfig config,
        SoundManager soundManager,
        ArchiveCollection? archiveCollection = null,
        Func<string, bool>? isCommandActive = null)
    {
        m_config = config;
        m_soundManager = soundManager;
        m_archiveCollection = archiveCollection;
        m_isCommandActive = isCommandActive ?? (archiveCollection != null ? archiveCollection.IsModCommandActive : null);
        m_configUpdated = true;
    }

    public IReadOnlyList<(string Group, string Label, string Command, IReadOnlyList<Key> Keys)> GetDisplayEntries()
    {
        CheckForConfigUpdates();
        var entries = new List<(string, string, string, IReadOnlyList<Key>)>(m_commandToKeys.Count);
        for (int g = 0; g < m_groups.Count; g++)
        {
            var group = m_groups[g];
            for (int i = 0; i < group.Commands.Count; i++)
            {
                var cmd = group.Commands[i];
                entries.Add((group.Title, cmd.Name, cmd.Command, cmd.Keys));
            }
        }
        return entries;
    }

    public void OnShow()
    {
        OnRowChanged?.Invoke(this, new(m_currentRow, string.Empty));
        m_configUpdated = true;
        CheckForConfigUpdates();
    }

    public void ResetSelection() => m_currentRow = 0;

    public bool OnClickableItem(Vec2I mousePosition) =>
        m_menuPositionList.GetIndex(mousePosition, out _);

    private string ResolveLanguageLabel(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string text = raw;
        if (raw.StartsWith('$') && m_archiveCollection != null)
        {
            string looked = m_archiveCollection.Language.GetMessage(raw);
            text = !string.IsNullOrEmpty(looked) ? looked : raw[1..];
        }

        string sanitized = ModOptionMenu.SanitizeMenuLabel(text);
        return string.IsNullOrEmpty(sanitized) ? raw : sanitized;
    }

    private static bool KeySectionsContainCommand(KeyConfDefinition? keyConf, string command)
    {
        if (keyConf == null)
            return false;

        for (int s = 0; s < keyConf.KeySections.Count; s++)
        {
            var keys = keyConf.KeySections[s].Keys;
            for (int k = 0; k < keys.Count; k++)
            {
                if (keys[k].Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private void AddCommandToGroup(CommandGroup group, string command, string label)
    {
        if (string.IsNullOrWhiteSpace(command) || m_commandToIndex.ContainsKey(command))
            return;

        var entry = new CommandKeys(command, label);
        m_commandToIndex[command] = m_commandToKeys.Count;
        m_commandToKeys.Add(entry);
        group.Commands.Add(entry);
    }

    private void MapCommands()
    {
        m_groups.Clear();
        m_commandToKeys.Clear();
        m_commandToIndex.Clear();

        var keyConf = m_archiveCollection?.Definitions.KeyConf;
        bool hasZDoomModControls = keyConf != null &&
            (keyConf.KeySections.Count > 0 || keyConf.Aliases.Count > 0 || keyConf.DefaultBinds.Count > 0);

        // Standard Helion control groups (always shown, even when unbound)
        foreach (var (groupName, groupCommands) in CommandsByGroup)
        {
            var group = new CommandGroup(groupName);
            for (int i = 0; i < groupCommands.Length; i++)
            {
                string cmd = groupCommands[i];
                string label = CommandUILabels.TryGetValue(cmd, out string? uiLabel) ? uiLabel : cmd;
                AddCommandToGroup(group, cmd, label);
            }

            if (hasZDoomModControls && groupName.Equals("Weapons And Inventory", StringComparison.OrdinalIgnoreCase))
            {
                if (!KeySectionsContainCommand(keyConf, "+Reload"))
                    AddCommandToGroup(group, "+Reload", "Reload");
                if (!KeySectionsContainCommand(keyConf, "+Zoom"))
                    AddCommandToGroup(group, "+Zoom", "Zoom");
            }

            if (group.Commands.Count > 0)
                m_groups.Add(group);
        }

        // Active mod KEYCONF sections (AddKeySection / AddMenuKey)
        if (keyConf != null)
        {
            for (int s = 0; s < keyConf.KeySections.Count; s++)
            {
                var section = keyConf.KeySections[s];
                string sectionTitle = ResolveLanguageLabel(section.Title);
                var group = new CommandGroup(string.IsNullOrWhiteSpace(sectionTitle) ? section.Name : sectionTitle);
                for (int k = 0; k < section.Keys.Count; k++)
                {
                    var menuKey = section.Keys[k];
                    string label = ResolveLanguageLabel(menuKey.Label);
                    AddCommandToGroup(group, menuKey.Command, string.IsNullOrWhiteSpace(label) ? menuKey.Command : label);
                }

                if (group.Commands.Count > 0)
                    m_groups.Add(group);
            }
        }

        // Remaining active custom bindings from config (excluding orphaned commands from other unloaded mods)
        var customGroup = new CommandGroup("Custom");
        var effectiveBindings = m_config.Keys.GetEffectiveKeyMapping();
        for (int i = 0; i < effectiveBindings.Count; i++)
        {
            string command = effectiveBindings[i].Command;
            if (string.IsNullOrWhiteSpace(command) || m_commandToIndex.ContainsKey(command))
                continue;

            if (keyConf != null && m_isCommandActive != null && !keyConf.IsBindingActive(command, m_isCommandActive))
                continue;

            string label = CommandUILabels.TryGetValue(command, out string? uiLabel) ? uiLabel : command;
            AddCommandToGroup(customGroup, command, label);
        }

        if (customGroup.Commands.Count > 0)
            m_groups.Add(customGroup);
    }

    private void CheckForConfigUpdates()
    {
        if (!m_configUpdated)
            return;

        m_configUpdated = false;
        MapCommands();

        var effectiveBindings = m_config.Keys.GetEffectiveKeyMapping();
        for (int i = 0; i < effectiveBindings.Count; i++)
        {
            var (key, command) = effectiveBindings[i];
            if (!m_commandToIndex.TryGetValue(command, out int index))
                continue;

            var keys = m_commandToKeys[index].Keys;
            if (!keys.Contains(key))
                keys.Add(key);
        }

        if (m_currentRow > m_commandToKeys.Count)
            m_currentRow = m_commandToKeys.Count;
    }


    private void TryUpdateKeyBindingsFromPress(IConsumableInput input)
    {
        if (input.ConsumeKeyPressed(Key.Escape))
        {
            m_soundManager.PlayStaticSound(MenuSounds.Clear);
            // We won't ever set Escape, and instead abort from setting.
        }
        else
        {
            if (TryConsumeAnyKey(input, out var key))
            {
                var commandKeys = m_commandToKeys[m_currentRow];
                bool isAutoMapCmd = commandKeys.Command.StartsWith("AutoMap", StringComparison.OrdinalIgnoreCase);

                if (!commandKeys.Keys.Contains(key))
                {
                    m_configUpdated = true;
                    m_config.Keys.Add(key, commandKeys.Command);
                    commandKeys.Keys.Add(key);

                    m_soundManager.PlayStaticSound(MenuSounds.Choose);
                }

                CommandKeys? unbound = null;
                foreach (var item in m_commandToKeys)
                {
                    for (int i = 0; i < item.Keys.Count; i++)
                    {
                        if (item.Keys[i] != key || item.Command.EqualsIgnoreCase(commandKeys.Command))
                            continue;

                        // Don't unbind if key is in automap section and this key is not
                        if (item.Command.StartsWith("AutoMap", StringComparison.OrdinalIgnoreCase) != isAutoMapCmd)
                            continue;

                        unbound = item;
                        m_config.Keys.Remove(key, item.Command);
                        item.Keys.RemoveAt(i);
                        i--;
                    }
                }

                // Also clear any hidden/orphaned persistent bindings on the same key (e.g. from another unloaded mod)
                // so pressing the newly bound key won't execute stale commands alongside the new binding.
                var persistent = m_config.Keys.GetKeyMapping();
                List<string>? hiddenConflicts = null;
                for (int i = 0; i < persistent.Count; i++)
                {
                    var existing = persistent[i];
                    if (existing.Key != key || existing.Command.EqualsIgnoreCase(commandKeys.Command))
                        continue;
                    if (existing.Command.StartsWith("AutoMap", StringComparison.OrdinalIgnoreCase) != isAutoMapCmd)
                        continue;

                    hiddenConflicts ??= [];
                    hiddenConflicts.Add(existing.Command);
                }
                if (hiddenConflicts != null)
                {
                    for (int i = 0; i < hiddenConflicts.Count; i++)
                        m_config.Keys.Remove(key, hiddenConflicts[i]);
                    m_configUpdated = true;
                }

                if (unbound != null)
                    OnError?.Invoke(this, $"{key.ToString()} was unbound from {unbound.Value.Name}");

                WriteConfigFile();
            }
        }

        m_updatingKeyBinding = false;
        OnLockChanged?.Invoke(this, new(Lock.Unlocked));
    }

    private void WriteConfigFile()
    {
        if (m_config is FileConfig fileConfig)
            fileConfig.Write();
    }

    private bool TryConsumeAnyKey(IConsumableInput input, out Key key)
    {
        for (int i = 0; i < AllKeys.Length; i++)
        {
            key = AllKeys[i];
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

    private void UnbindCurrentRow()
    {
        m_configUpdated = true;
        var commandKeys = m_commandToKeys[m_currentRow];

        foreach (Key key in commandKeys.Keys)
            m_config.Keys.Remove(key, commandKeys.Command);

        // Clear our local cache, which will be updated anyways but this allows
        // for instant rendering feedback. We don't remove the row because we
        // can then render "No binding" in its place.
        commandKeys.Keys.Clear();
        WriteConfigFile();
    }

    private void ResetCurrentRowDefault()
    {
        m_config.Keys.ReloadDefaults(m_commandToKeys[m_currentRow].Command);
        m_archiveCollection?.Definitions.KeyConf.ApplyDefaultBinds(m_config.Keys, m_isCommandActive);
        WriteConfigFile();
        m_configUpdated = true;
    }

    public void HandleInput(IConsumableInput input)
    {
        CheckForConfigUpdates();

        if (m_commandToKeys.Count == 0)
            return;

        if (m_updatingKeyBinding)
        {
            if (input.HasAnyKeyPressed() || input.Scroll != 0)
                TryUpdateKeyBindingsFromPress(input);

            input.ConsumeAll();
        }
        else
        {
            int lastRow = m_currentRow;
            if (m_mousePos != input.Manager.MousePosition || m_updateMouse)
            {
                m_updateMouse = false;
                m_mousePos = input.Manager.MousePosition;
                if (m_menuPositionList.GetIndex(m_mousePos, out int rowIndex))
                    m_currentRow = rowIndex;
            }

            if (input.ConsumePressOrMenuHold(Key.Up) || input.ConsumePressOrMenuHold(Key.DPadUp))
            {
                m_soundManager.PlayStaticSound(MenuSounds.Cursor);
                m_currentRow = m_currentRow > 0 ? (m_currentRow - 1) : m_commandToKeys.Count;
            }
            if (input.ConsumePressOrMenuHold(Key.Down) || input.ConsumePressOrMenuHold(Key.DPadDown))
            {
                m_soundManager.PlayStaticSound(MenuSounds.Cursor);
                m_currentRow = (m_currentRow + 1) % (m_commandToKeys.Count + 1);
            }

            bool mousePress = input.ConsumeKeyPressed(Key.MouseLeft);
            if (mousePress || input.ConsumeKeyPressed(Key.Enter) || input.ConsumeKeyPressed(Key.ButtonA))
            {
                if (mousePress)
                {
                    if (!m_menuPositionList.GetIndex(input.Manager.MousePosition, out int rowIndex))
                        return;
                    m_currentRow = rowIndex;
                }

                if (m_currentRow == m_commandToKeys.Count)
                {
                    ResetAllKeyBindings();
                    return;
                }

                m_soundManager.PlayStaticSound(MenuSounds.Choose);
                m_updatingKeyBinding = true;
                OnLockChanged?.Invoke(this, new(Lock.Locked, "Press any key/button to add binding. Escape to cancel."));
            }

            if (input.ConsumeKeyPressed(Key.Delete) && m_currentRow < m_commandToKeys.Count)
            {
                m_soundManager.PlayStaticSound(MenuSounds.Choose);
                UnbindCurrentRow();
            }

            if (input.ConsumeKeyPressed(Key.R) && m_currentRow < m_commandToKeys.Count)
            {
                m_soundManager.PlayStaticSound(MenuSounds.Choose);
                ResetCurrentRowDefault();
            }

            if (m_currentRow != lastRow)
                m_updateRow = true;
        }
    }

    public void Render(IRenderableSurfaceContext ctx, IHudRenderContext hud, int startY, bool didMouseWheelScroll)
    {
        m_menuPositionList.Clear();

        if (didMouseWheelScroll && startY != m_lastY)
        {
            m_lastY = startY;
            m_updateMouse = true;
        }

        int fontSize = m_config.Window.GetMenuSmallFontSize();
        int y = startY;
        int xOffset = m_config.Window.GetMenuScaled(4) * 2;
        int smallPad = m_config.Window.GetMenuScaled(1);

        hud.Text("Scroll with the mouse wheel or hold up/down arrows", Font, fontSize, (0, y), out Dimension scrollArea,
            both: Align.TopMiddle, color: Color.Firebrick);
        y += scrollArea.Height + smallPad;

        hud.Text("Press delete to clear all bindings", Font, fontSize, (0, y), out Dimension instructionArea,
            both: Align.TopMiddle, color: Color.Firebrick);
        y += instructionArea.Height + smallPad;

        hud.Text("Press R to reset bindings", Font, fontSize, (0, y), out Dimension clearArea,
            both: Align.TopMiddle, color: Color.Firebrick);
        y += clearArea.Height + smallPad;

        hud.Text("Press enter to start binding and press a key or button", Font, fontSize, (0, y), out Dimension enterArea,
            both: Align.TopMiddle, color: Color.Firebrick);
        y += enterArea.Height;

        int cmdIndex = 0;
        for (int groupIndex = 0; groupIndex < m_groups.Count && cmdIndex < m_commandToKeys.Count; groupIndex++)
        {
            var group = m_groups[groupIndex];
            y += m_config.Window.GetMenuScaled(8);

            hud.Text(group.Title, Font, fontSize, (-xOffset, y), out Dimension commandArea,
                window: Align.TopMiddle, anchor: Align.TopRight, color: Color.White);
            y += commandArea.Height;

            for (int i = 0; i < group.Commands.Count && cmdIndex < m_commandToKeys.Count; i++)
            {
                CommandKeys commandKeys = m_commandToKeys[cmdIndex];
                string label = commandKeys.Name;
                hud.Text(label, Font, fontSize, (-xOffset, y), out commandArea,
                    window: Align.TopMiddle, anchor: Align.TopRight,
                    color: cmdIndex == m_currentRow && m_updatingKeyBinding ? Color.Yellow : Color.Red);

                if (cmdIndex == m_currentRow)
                    m_selectedRender = (y - startY, y + commandArea.Height - startY);

                if (cmdIndex == m_currentRow && !m_updatingKeyBinding)
                {
                    var arrowSize = hud.MeasureText("<", Font, fontSize);
                    Vec2I arrowLeft = (-xOffset - commandArea.Width - m_config.Window.GetMenuScaled(2), y);
                    hud.Text(">", Font, fontSize, arrowLeft, window: Align.TopMiddle,
                        anchor: Align.TopRight, color: Color.White);
                    Vec2I arrowRight = (-xOffset + arrowSize.Width + m_config.Window.GetMenuScaled(2), y);
                    hud.Text("<", Font, fontSize, arrowRight, window: Align.TopMiddle,
                        anchor: Align.TopRight, color: Color.White);
                }

                if (commandKeys.Keys.Empty())
                {
                    hud.Text("No binding", Font, fontSize, (xOffset, y), out Dimension noBindingArea,
                        window: Align.TopMiddle, anchor: Align.TopLeft, color: Color.Gray);

                    int rowHeight = Math.Max(noBindingArea.Height, commandArea.Height);
                    var rowDimensions = new Box2I((0, y + OffsetY), (hud.Dimension.Width, y + rowHeight + OffsetY));
                    m_menuPositionList.Add(rowDimensions, cmdIndex);
                    y += Math.Max(noBindingArea.Height, commandArea.Height);
                }
                else
                {
                    Dimension totalKeyArea = (0, 0);
                    for (int keyIndex = 0; keyIndex < commandKeys.Keys.Count; keyIndex++)
                    {
                        Key key = commandKeys.Keys[keyIndex];
                        hud.Text(key.ToString(), Font, fontSize, (xOffset + totalKeyArea.Width, y),
                            out Dimension keyArea,
                            window: Align.TopMiddle, anchor: Align.TopLeft, color: Color.White);
                        totalKeyArea.Width += keyArea.Width;

                        if (keyIndex != commandKeys.Keys.Count - 1)
                        {
                            hud.Text(", ", Font, fontSize, (xOffset + totalKeyArea.Width, y),
                                out Dimension commaArea,
                                window: Align.TopMiddle, anchor: Align.TopLeft, color: Color.Red);
                            totalKeyArea.Width += commaArea.Width;
                        }
                    }

                    int rowHeight = Math.Max(totalKeyArea.Height, commandArea.Height);
                    var rowDimensions = new Box2I((0, y + OffsetY), (hud.Dimension.Width, y + rowHeight + OffsetY));
                    m_menuPositionList.Add(rowDimensions, cmdIndex);
                    y += commandArea.Height;
                }

                cmdIndex++;
            }
        }

        string resetText = m_currentRow != m_commandToKeys.Count
            ? "Reload All Defaults"
            : "> Reload All Defaults <";
        hud.Text(resetText, Font, fontSize, (0, y), out Dimension area, window: Align.TopMiddle, anchor: Align.TopMiddle, color: Color.Yellow);
        m_menuPositionList.Add(new Box2I((0, y), (hud.Dimension.Width, y + area.Height)), m_commandToKeys.Count);
        y += area.Height + m_config.Window.GetMenuScaled(3);

        // Handle case where the "Reset" row is selected; this affects auto-scrolling.
        if (m_currentRow == m_commandToKeys.Count)
            m_selectedRender = (y - startY, y + area.Height - startY);

        m_renderHeight = y - startY;

        if (m_updateRow)
        {
            OnRowChanged?.Invoke(this, new(m_currentRow, string.Empty));
            m_updateRow = false;
        }
    }


    private void ResetAllKeyBindings()
    {
        m_config.Keys.SetInitialDefaultKeyBindings();
        m_archiveCollection?.Definitions.KeyConf.ApplyDefaultBinds(m_config.Keys, m_isCommandActive);
        m_configUpdated = true;
        WriteConfigFile();
    }

    public int GetRenderHeight() => m_renderHeight;
    public (int, int) GetSelectedRenderY() => m_selectedRender;
    public void SetToFirstSelection() => m_currentRow = 0;
    public void SetToLastSelection() => m_currentRow = m_commandToKeys.Count - 1;
}
