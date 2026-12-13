using Helion.Window;
using Helion.Window.Input;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Helion.Util.Configs.Impl;

public readonly record struct KeyCommandItem(Key Key, string Command);

/// <summary>
/// A case insensitive two-way lookup.
/// </summary>
public partial class ConfigKeyMapping : IConfigKeyMapping
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public bool Changed { get; private set; }
    private readonly List<KeyCommandItem> m_commands = [];
    private readonly List<KeyCommandItem> m_sessionDefaults = [];
    private readonly Dictionary<(Key Key, string BaseCommand), string> m_sessionOverrides = new(new TransientRebindKeyComparer());
    private readonly Dictionary<(Key Key, string BaseCommand), string> m_transientRebinds = new(new TransientRebindKeyComparer());
    private readonly List<KeyCommandItem> m_effectiveCache = [];
    private bool m_effectiveDirty = true;
    public bool NoKeysBound => m_commands.Count == 0;

    private sealed class TransientRebindKeyComparer : IEqualityComparer<(Key Key, string BaseCommand)>
    {
        public bool Equals((Key Key, string BaseCommand) x, (Key Key, string BaseCommand) y) =>
            x.Key == y.Key && string.Equals(x.BaseCommand, y.BaseCommand, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((Key Key, string BaseCommand) obj) =>
            HashCode.Combine(obj.Key, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.BaseCommand));
    }

    private static readonly (Key key, string command)[] DefaultBindingsByKey =
    [
        (Key.W,             Constants.Input.Forward),
        (Key.A,             Constants.Input.Left),
        (Key.S,             Constants.Input.Backward),
        (Key.D,             Constants.Input.Right),
        (Key.E,             Constants.Input.Use),
        (Key.ShiftLeft,     Constants.Input.Run),
        (Key.ShiftRight,    Constants.Input.Run),
        (Key.AltLeft,       Constants.Input.Strafe),
        (Key.AltRight,      Constants.Input.Strafe),
        (Key.Left,          Constants.Input.TurnLeft),
        (Key.Right,         Constants.Input.TurnRight),
        (Key.Up,            Constants.Input.LookUp),
        (Key.Down,          Constants.Input.LookDown),
        (Key.Space,         Constants.Input.Jump),
        (Key.C,             Constants.Input.Crouch),
        (Key.Backtick,      Constants.Input.Console),
        (Key.MouseLeft,     Constants.Input.Attack),
        (Key.MouseRight,    Constants.Input.AltAttack),
        (Key.ControlLeft,   Constants.Input.Attack),
        (Key.ControlRight,  Constants.Input.Attack),
        (Key.One,           Constants.Input.WeaponSlot1),
        (Key.Two,           Constants.Input.WeaponSlot2),
        (Key.Three,         Constants.Input.WeaponSlot3),
        (Key.Four,          Constants.Input.WeaponSlot4),
        (Key.Five,          Constants.Input.WeaponSlot5),
        (Key.Six,           Constants.Input.WeaponSlot6),
        (Key.Seven,         Constants.Input.WeaponSlot7),
        (Key.Eight,         Constants.Input.WeaponSlot8),
        (Key.Nine,          Constants.Input.WeaponSlot9),
        (Key.Zero,          Constants.Input.WeaponSlot0),
        (Key.PrintScreen,   Constants.Input.Screenshot),
        (Key.Equals,        Constants.Input.HudIncrease),
        (Key.Minus,         Constants.Input.HudDecrease),
        (Key.MouseWheelUp,  Constants.Input.NextWeapon),
        (Key.MouseWheelDown, Constants.Input.PreviousWeapon),
        (Key.F2,            Constants.Input.Save),
        (Key.F3,            Constants.Input.Load),
        (Key.F4,            Constants.Input.OptionsMenu),
        (Key.Tab,           Constants.Input.Automap),
        (Key.Pause,         Constants.Input.Pause),
        (Key.F6,            Constants.Input.QuickSave),
        (Key.F9,            Constants.Input.QuickLoad),
        (Key.Escape,        Constants.Input.Menu),
        (Key.F11,           Constants.Input.GammaCorrection),
        // Automap bindings
        (Key.Left,          Constants.Input.AutoMapLeft),
        (Key.Right,         Constants.Input.AutoMapRight),
        (Key.Up,            Constants.Input.AutoMapUp),
        (Key.Down,          Constants.Input.AutoMapDown),
        (Key.Equals,        Constants.Input.AutoMapIncrease),
        (Key.Minus,         Constants.Input.AutoMapDecrease),
        (Key.MouseWheelUp,  Constants.Input.AutoMapIncrease),
        (Key.MouseWheelDown, Constants.Input.AutoMapDecrease),
        // Controller bindings
        (Key.LeftYMinus,        Constants.Input.Forward),
        (Key.LeftYPlus,         Constants.Input.Backward),
        (Key.LeftXMinus,        Constants.Input.Left),
        (Key.LeftXPlus,         Constants.Input.Right),
        (Key.RightXMinus,       Constants.Input.TurnLeft),
        (Key.RightXPlus,        Constants.Input.TurnRight),
        (Key.RightYMinus,       Constants.Input.LookUp),
        (Key.RightYPlus,        Constants.Input.LookDown),
        (Key.ButtonB,           Constants.Input.Use),
        (Key.ButtonX,           Constants.Input.Use),
        (Key.ButtonA,           Constants.Input.Attack),
        (Key.RightTriggerPlus,  Constants.Input.Attack),
        (Key.DPadUp,            Constants.Input.NextWeapon),
        (Key.DPadDown,          Constants.Input.PreviousWeapon),
        (Key.ButtonStart,       Constants.Input.Menu),
        (Key.ButtonLeftShoulder,Constants.Input.GyroButton),
        (Key.LeftTriggerPlus,   Constants.Input.GyroButton),
    ];

    public void SetInitialDefaultKeyBindings()
    {
        Log.Trace("Resetting key bindings to defaults");

        m_commands.Clear();
        m_sessionDefaults.Clear();
        m_sessionOverrides.Clear();
        m_transientRebinds.Clear();
        m_effectiveDirty = true;

        foreach ((Key key, string action) in DefaultBindingsByKey)
        {
            m_commands.Add(new(key, action));
        }

        Changed = true;
    }

    public bool IsControllerInput(Key key) => key >= Key.LeftXPlus && key <= Key.DPadRight;

    public void EnsureMenuKey()
    {
        if (!m_commands.Any(binding => binding.Command == Constants.Input.Menu))
        {
            (Key menuKey, _) = DefaultBindingsByKey
                .First(binding => binding.command == Constants.Input.Menu);

            m_commands.Add(new(menuKey, Constants.Input.Menu));
            m_effectiveDirty = true;
            Changed = true;
        }
    }

    public void ClearChanged()
    {
        Changed = false;
    }

    public bool Add(Key key, string command)
    {
        if (key == Key.Unknown || string.IsNullOrEmpty(command))
            return false;

        for (int i = 0; i < m_commands.Count; i++)
        {
            var cmd = m_commands[i];
            if (cmd.Key == key && command.Equals(cmd.Command, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        Changed = true;
        m_transientRebinds.Remove((key, command));
        ClearSessionStateForKey(key);
        m_sessionDefaults.RemoveAll(x => x.Command.Equals(command, StringComparison.OrdinalIgnoreCase));
        m_commands.Add(new(key, command));
        m_effectiveDirty = true;
        return true;
    }

    public bool Remove(Key key)
    {
        int removed = m_commands.RemoveAll(x => x.Key == key);
        ClearTransientRebindsForKey(key);
        ClearSessionStateForKey(key);
        m_effectiveDirty = true;
        Changed = removed > 0;
        return removed > 0;
    }

    public bool Remove(Key key, string command)
    {
        bool removed = false;
        for (int i = 0; i < m_commands.Count; i++)
        {
            var cmd = m_commands[i];
            if (cmd.Key != key || !cmd.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                continue;

            removed = true;
            m_commands.RemoveAt(i);
            break;
        }

        m_transientRebinds.Remove((key, command));
        m_sessionDefaults.RemoveAll(x => x.Key == key && x.Command.Equals(command, StringComparison.OrdinalIgnoreCase));
        ClearSessionOverridesForEffectiveCommand(key, command);
        m_effectiveDirty = true;
        if (removed)
            Changed = true;
        return removed;
    }

    public bool ConsumeCommandKeyPress(string command, IConsumableInput input, out int scrollAmount)
    {
        scrollAmount = 0;
        var commands = GetEffectiveKeyMapping();
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (!cmd.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ConsumeMouseWheel(cmd.Key, input, out scrollAmount))
                return true;

            if (input.ConsumeKeyPressed(cmd.Key))
                return true;
        }

        return false;
    }

    public bool ConsumeCommandKeyPress(IConsumableInput input, params string[] commands)
    {
        foreach (string command in commands)
        {
            if (ConsumeCommandKeyPress(command, input, out _))
            {
                return true;
            }
        }

        return false;
    }

    public bool ConsumeCommandKeyDown(string command, IConsumableInput input, out int scrollAmount, out Key key)
    {
        scrollAmount = 0;
        var commands = GetEffectiveKeyMapping();
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            key = cmd.Key;
            if (!cmd.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ConsumeMouseWheel(cmd.Key, input, out scrollAmount))
                return true;

            if (input.ConsumeKeyDown(cmd.Key))
                return true;
        }

        key = Key.Unknown;
        return false;
    }

    public bool ConsumeCommandKeyPressOrContinuousHold(string command, IConsumableInput input, out int scrollAmount)
    {
        scrollAmount = 0;
        var commands = GetEffectiveKeyMapping();
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (!cmd.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                continue;

            if (input.ConsumePressOrContinuousHold(cmd.Key))
                return true;

            if (ConsumeMouseWheel(cmd.Key, input, out scrollAmount))
                return true;
        }

        return false;
    }

    public bool IsCommandKeyDown(string command, IConsumableInput input)
    {
        var commands = GetEffectiveKeyMapping();
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (!cmd.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                continue;

            if (input.Manager.IsKeyDown(cmd.Key))
                return true;
        }

        return false;
    }

    private static bool ConsumeMouseWheel(Key key, IConsumableInput input, out int scrollAmount)
    {
        scrollAmount = 0;
        if (key == Key.MouseWheelUp && input.Scroll > 0)
        {
            scrollAmount = input.ConsumeScroll();
            return true;
        }
        else if (key == Key.MouseWheelDown && input.Scroll < 0)
        {
            scrollAmount = input.ConsumeScroll();
            return true;
        }

        return false;
    }

    public void UnbindAll(Key key)
    {
        int removed = m_commands.RemoveAll(x => x.Key == key);
        ClearTransientRebindsForKey(key);
        ClearSessionStateForKey(key);
        m_effectiveDirty = true;
        Changed |= removed > 0;
    }

    public IList<KeyCommandItem> GetKeyMapping() => m_commands;

    public IList<KeyCommandItem> GetEffectiveKeyMapping()
    {
        if (m_sessionDefaults.Count == 0 && m_sessionOverrides.Count == 0)
            return m_commands;

        if (!m_effectiveDirty)
            return m_effectiveCache;

        m_effectiveCache.Clear();
        for (int i = 0; i < m_commands.Count; i++)
        {
            var item = m_commands[i];
            if (m_sessionOverrides.TryGetValue((item.Key, item.Command), out string? overridden))
                m_effectiveCache.Add(new(item.Key, overridden));
            else
                m_effectiveCache.Add(item);
        }

        for (int i = 0; i < m_sessionDefaults.Count; i++)
            m_effectiveCache.Add(m_sessionDefaults[i]);

        m_effectiveDirty = false;
        return m_effectiveCache;
    }

    public void AddSessionDefault(Key key, string command)
    {
        if (key == Key.Unknown || string.IsNullOrWhiteSpace(command))
            return;

        for (int i = 0; i < m_sessionDefaults.Count; i++)
        {
            if (m_sessionDefaults[i].Key == key && m_sessionDefaults[i].Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                return;
        }

        m_sessionDefaults.Add(new(key, command));
        m_effectiveDirty = true;
    }

    public void SetSessionOverride(Key key, string baseCommand, string overrideCommand)
    {
        if (key == Key.Unknown || string.IsNullOrWhiteSpace(baseCommand) || string.IsNullOrWhiteSpace(overrideCommand))
            return;

        m_sessionOverrides[(key, baseCommand)] = overrideCommand;
        m_effectiveDirty = true;
    }

    private void ClearSessionStateForKey(Key key)
    {
        m_sessionDefaults.RemoveAll(x => x.Key == key);
        if (m_sessionOverrides.Count == 0)
            return;

        List<(Key, string)>? toRemove = null;
        foreach (var k in m_sessionOverrides.Keys)
        {
            if (k.Key == key)
            {
                toRemove ??= [];
                toRemove.Add(k);
            }
        }
        if (toRemove != null)
        {
            foreach (var k in toRemove)
                m_sessionOverrides.Remove(k);
        }
    }

    private void ClearSessionOverridesForEffectiveCommand(Key key, string command)
    {
        if (m_sessionOverrides.Count == 0)
            return;

        List<(Key, string)>? toRemove = null;
        foreach (var kv in m_sessionOverrides)
        {
            if (kv.Key.Key == key &&
                (kv.Key.BaseCommand.Equals(command, StringComparison.OrdinalIgnoreCase) ||
                 kv.Value.Equals(command, StringComparison.OrdinalIgnoreCase)))
            {
                toRemove ??= [];
                toRemove.Add(kv.Key);
            }
        }
        if (toRemove != null)
        {
            foreach (var k in toRemove)
                m_sessionOverrides.Remove(k);
        }
    }

    public void ReloadDefaults(string command)
    {
        m_commands.RemoveAll(x => x.Command == command);
        ClearTransientRebindsForCommand(command);
        m_sessionDefaults.RemoveAll(x => x.Command.Equals(command, StringComparison.OrdinalIgnoreCase));
        m_effectiveDirty = true;
        foreach ((Key key, _) in DefaultBindingsByKey.Where(binding => binding.command == command))
        {
            Add(key, command);
        }
        Changed = true;
    }

    public void SetTransientRebind(Key key, string baseCommand, string newCommand)
    {
        if (key == Key.Unknown || string.IsNullOrWhiteSpace(baseCommand) || string.IsNullOrWhiteSpace(newCommand))
            return;

        if (baseCommand.Equals(newCommand, StringComparison.OrdinalIgnoreCase))
            m_transientRebinds.Remove((key, baseCommand));
        else
            m_transientRebinds[(key, baseCommand)] = newCommand;
    }

    public string ResolveTransientRebind(Key key, string baseCommand)
    {
        if (m_transientRebinds.Count == 0)
            return baseCommand;

        return m_transientRebinds.TryGetValue((key, baseCommand), out string? rebound) ? rebound : baseCommand;
    }

    public void ClearTransientRebinds()
    {
        m_transientRebinds.Clear();
    }

    private void ClearTransientRebindsForKey(Key key)
    {
        if (m_transientRebinds.Count == 0)
            return;

        List<(Key, string)>? toRemove = null;
        foreach (var k in m_transientRebinds.Keys)
        {
            if (k.Key == key)
            {
                toRemove ??= [];
                toRemove.Add(k);
            }
        }
        if (toRemove != null)
        {
            foreach (var k in toRemove)
                m_transientRebinds.Remove(k);
        }
    }

    private void ClearTransientRebindsForCommand(string command)
    {
        if (m_transientRebinds.Count == 0)
            return;

        List<(Key, string)>? toRemove = null;
        foreach (var k in m_transientRebinds.Keys)
        {
            if (k.BaseCommand.Equals(command, StringComparison.OrdinalIgnoreCase))
            {
                toRemove ??= [];
                toRemove.Add(k);
            }
        }
        if (toRemove != null)
        {
            foreach (var k in toRemove)
                m_transientRebinds.Remove(k);
        }
    }
}
