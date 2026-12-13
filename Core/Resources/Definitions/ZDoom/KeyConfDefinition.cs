using System;
using System.Collections.Generic;
using Helion.Resources.Archives.Entries;
using Helion.Util.Configs;
using Helion.Util.Parser;
using Helion.Window.Input;

namespace Helion.Resources.Definitions.ZDoom;

/// <summary>
/// Parses UZDoom KEYCONF lumps (alias, clearplayerclasses, addplayerclass, defaultbind).
/// </summary>
public sealed class KeyConfDefinition
{
    public Dictionary<string, string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> PlayerClasses { get; } = [];
    public Dictionary<string, string> DefaultBinds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<int, List<string>> WeaponSlots { get; } = [];

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            int line = parser.GetCurrentLine();
            string kw = parser.ConsumeString();
            if (kw.Equals("alias", StringComparison.OrdinalIgnoreCase))
            {
                if (parser.IsDone() || parser.GetCurrentLine() != line)
                    continue;
                string name = parser.ConsumeString();
                if (parser.IsDone() || parser.GetCurrentLine() != line)
                {
                    Aliases[name] = string.Empty;
                    continue;
                }
                string body = parser.ConsumeString();
                Aliases[name] = body;
                ConsumeRestOfLine(parser, line);
            }
            else if (kw.Equals("clearplayerclasses", StringComparison.OrdinalIgnoreCase))
            {
                PlayerClasses.Clear();
                ConsumeRestOfLine(parser, line);
            }
            else if (kw.Equals("addplayerclass", StringComparison.OrdinalIgnoreCase))
            {
                if (!parser.IsDone() && parser.GetCurrentLine() == line)
                    PlayerClasses.Add(parser.ConsumeString());
                ConsumeRestOfLine(parser, line);
            }
            else if (kw.Equals("defaultbind", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("bind", StringComparison.OrdinalIgnoreCase))
            {
                if (!parser.IsDone() && parser.GetCurrentLine() == line)
                {
                    string key = parser.ConsumeString();
                    if (!parser.IsDone() && parser.GetCurrentLine() == line)
                        DefaultBinds[key] = parser.ConsumeString();
                }
                ConsumeRestOfLine(parser, line);
            }
            else if (kw.Equals("setslot", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("addslotdefault", StringComparison.OrdinalIgnoreCase))
            {
                bool replace = kw.Equals("setslot", StringComparison.OrdinalIgnoreCase);
                if (!parser.IsDone() && parser.GetCurrentLine() == line &&
                    int.TryParse(parser.ConsumeString(), out int slotNum))
                {
                    if (replace || !WeaponSlots.TryGetValue(slotNum, out var list))
                    {
                        list = [];
                        WeaponSlots[slotNum] = list;
                    }
                    while (!parser.IsDone() && parser.GetCurrentLine() == line)
                    {
                        string w = parser.ConsumeString();
                        if (!string.IsNullOrWhiteSpace(w))
                            list.Add(w);
                    }
                }
                else
                {
                    ConsumeRestOfLine(parser, line);
                }
            }
            else if (kw.Equals("clearweaponsections", StringComparison.OrdinalIgnoreCase))
            {
                WeaponSlots.Clear();
                ConsumeRestOfLine(parser, line);
            }
            else
            {
                ConsumeRestOfLine(parser, line);
            }
        }
    }

    public List<string> ExpandCommands(string rawCommand, int maxDepth = 6)
    {
        var result = new List<string>();
        ExpandInternal(rawCommand, result, maxDepth);
        return result;
    }

    private void ExpandInternal(string rawCommand, List<string> output, int depth)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return;

        foreach (string seg in rawCommand.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(seg))
                continue;

            int space = seg.IndexOf(' ');
            string verb = space >= 0 ? seg[..space] : seg;
            if (depth > 0 && Aliases.TryGetValue(verb, out string? expansion) && !string.IsNullOrWhiteSpace(expansion))
                ExpandInternal(expansion, output, depth - 1);
            else
                output.Add(seg);
        }
    }

    private static void ConsumeRestOfLine(SimpleParser parser, int line)
    {
        while (!parser.IsDone() && parser.GetCurrentLine() == line)
            parser.ConsumeString();
    }

    public void ApplyDefaultBinds(IConfigKeyMapping keys, Func<string, bool>? isCommandActive = null)
    {
        if (DefaultBinds.Count == 0)
            return;

        var effective = keys.GetEffectiveKeyMapping();
        var persistent = keys.GetKeyMapping();
        foreach (var (keyName, command) in DefaultBinds)
        {
            if (string.IsNullOrWhiteSpace(command) || !TryParseZDoomKey(keyName, out Key key))
                continue;

            bool cmdAlreadyBound = false;
            for (int i = 0; i < effective.Count; i++)
            {
                if (effective[i].Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                {
                    cmdAlreadyBound = true;
                    break;
                }
            }
            if (cmdAlreadyBound)
                continue;

            bool keyBoundInEffective = false;
            bool keyHasActiveBinding = false;
            List<string>? orphanedPersistentCommands = null;

            for (int i = 0; i < persistent.Count; i++)
            {
                if (persistent[i].Key != key)
                    continue;

                keyBoundInEffective = true;
                string existingCmd = persistent[i].Command;
                if (IsBindingActive(existingCmd, isCommandActive))
                {
                    keyHasActiveBinding = true;
                }
                else
                {
                    orphanedPersistentCommands ??= [];
                    orphanedPersistentCommands.Add(existingCmd);
                }
            }

            if (!keyBoundInEffective)
            {
                for (int i = 0; i < effective.Count; i++)
                {
                    if (effective[i].Key == key)
                    {
                        keyBoundInEffective = true;
                        keyHasActiveBinding = true;
                        break;
                    }
                }
            }

            if (!keyBoundInEffective)
            {
                if (isCommandActive != null)
                    keys.AddSessionDefault(key, command);
                else
                    keys.Add(key, command);
            }
            else if (!keyHasActiveBinding && isCommandActive != null && orphanedPersistentCommands != null)
            {
                // All persistent bindings on this key are orphaned commands from another mod (e.g. switching from Doom EXP to Brutal Doom).
                // Apply a session-only override so the active mod's controls work without clobbering the user's saved config.ini bindings.
                keys.SetSessionOverride(key, orphanedPersistentCommands[0], command);
            }

            effective = keys.GetEffectiveKeyMapping();
        }
    }

    private bool IsBindingActive(string rawCommand, Func<string, bool>? isCommandActive)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return false;

        if (Helion.Util.Constants.BaseCommands.Contains(rawCommand) ||
            rawCommand.Equals("+User1", StringComparison.OrdinalIgnoreCase) ||
            rawCommand.Equals("+User2", StringComparison.OrdinalIgnoreCase) ||
            rawCommand.Equals("+User3", StringComparison.OrdinalIgnoreCase) ||
            rawCommand.Equals("+User4", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (isCommandActive == null)
            return true;

        foreach (string seg in rawCommand.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int space = seg.IndexOf(' ');
            string verb = space >= 0 ? seg[..space] : seg;
            if (Aliases.ContainsKey(verb))
                return true;
            if (isCommandActive(seg))
                return true;
        }

        return false;
    }

    public static bool TryParseZDoomKey(string name, out Key key)
    {
        key = Key.Unknown;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        string trimmed = name.Trim();
        if (trimmed.Length == 1)
        {
            char c = char.ToUpperInvariant(trimmed[0]);
            if (c >= 'A' && c <= 'Z')
            {
                key = Key.A + (c - 'A');
                return true;
            }
            if (c >= '0' && c <= '9')
            {
                key = Key.Zero + (c - '0');
                return true;
            }
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "mouse1": key = Key.MouseLeft; return true;
            case "mouse2": key = Key.MouseRight; return true;
            case "mouse3": key = Key.MouseMiddle; return true;
            case "mouse4": key = Key.MouseCustom1; return true;
            case "mouse5": key = Key.MouseCustom2; return true;
            case "mwheelup": key = Key.MouseWheelUp; return true;
            case "mwheeldown": key = Key.MouseWheelDown; return true;
            case "space": key = Key.Space; return true;
            case "enter": case "return": key = Key.Enter; return true;
            case "backspace": key = Key.Backspace; return true;
            case "tab": key = Key.Tab; return true;
            case "ctrl": case "lctrl": key = Key.ControlLeft; return true;
            case "rctrl": key = Key.ControlRight; return true;
            case "shift": case "lshift": key = Key.ShiftLeft; return true;
            case "rshift": key = Key.ShiftRight; return true;
            case "alt": case "lalt": key = Key.AltLeft; return true;
            case "ralt": key = Key.AltRight; return true;
            case "ins": case "insert": key = Key.Insert; return true;
            case "del": case "delete": key = Key.Delete; return true;
            case "pgup": case "pageup": key = Key.PageUp; return true;
            case "pgdn": case "pagedown": key = Key.PageDown; return true;
            case "uparrow": case "up": key = Key.Up; return true;
            case "downarrow": case "down": key = Key.Down; return true;
            case "leftarrow": case "left": key = Key.Left; return true;
            case "rightarrow": case "right": key = Key.Right; return true;
            case "`": case "tilde": case "grave": key = Key.Backtick; return true;
            case "-": case "minus": key = Key.Minus; return true;
            case "=": case "equals": key = Key.Equals; return true;
            case "[": key = Key.BracketLeft; return true;
            case "]": key = Key.BracketRight; return true;
            case "\\": key = Key.Backslash; return true;
            case ";": key = Key.Semicolon; return true;
            case "'": key = Key.Apostrophe; return true;
            case ",": key = Key.Comma; return true;
            case ".": key = Key.Period; return true;
            case "/": key = Key.Slash; return true;
        }

        if (Enum.TryParse<Key>(trimmed, ignoreCase: true, out Key parsed) && parsed != Key.Unknown && parsed != Key.Max)
        {
            key = parsed;
            return true;
        }

        return false;
    }
}
