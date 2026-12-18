using Helion.ACS;
using Helion.Audio.Sounds;
using Helion.Layer.Options;
using Helion.Menus;
using Helion.Menus.Impl;
using Helion.Render.Common.Renderers;
using Helion.Resources.Archives.Collection;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Consoles;
using Helion.Util.Timing;
using Helion.Window;
using Helion.World.Save;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Helion.Layer.Menus;

public partial class MenuLayer : IGameLayer, IAnimationLayer
{
    public InterpolationAnimation<IAnimationLayer> Animation { get; }
    internal readonly GameLayerManager Manager;
    private readonly IWindow m_window;
    private readonly IConfig m_config;
    private readonly HelionConsole m_console;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly SoundManager m_soundManager;
    private readonly SaveGameManager m_saveGameManager;
    private readonly List<Menu> m_menus = new();
    private readonly Stopwatch m_stopwatch = new();
    private readonly OptionsLayer m_optionsLayer;
    private readonly IScreenshotGenerator m_screenshotGenerator;
    private readonly Action<IHudRenderContext> m_renderVirtualHudAction;
    private readonly MouseMenu m_mouseMenu;
    private bool m_disposed;

    public MenuLayer(GameLayerManager manager, IWindow window, IConfig config, HelionConsole console,
        ArchiveCollection archiveCollection, SoundManager soundManager, SaveGameManager saveGameManager, OptionsLayer optionsLayer, IScreenshotGenerator screenshotGenerator)
    {
        Manager = manager;
        m_window = window;
        m_config = config;
        m_console = console;
        m_archiveCollection = archiveCollection;
        m_soundManager = soundManager;
        m_saveGameManager = saveGameManager;
        m_optionsLayer = optionsLayer;
        m_screenshotGenerator = screenshotGenerator;
        m_renderVirtualHudAction = new(RenderVirtualHud);
        m_stopwatch.Start();

        Animation = new(TimeSpan.FromMilliseconds(200), this);

        MainMenu mainMenu = new(this, window, config, console, soundManager, archiveCollection, saveGameManager, optionsLayer, m_screenshotGenerator);
        m_menus.Add(mainMenu);

        m_mouseMenu = new(window, config);
    }

    public bool ShouldRemove()
    {
        return Animation.State == InterpolationAnimationState.OutComplete;
    }

    public void AddSaveOrLoadMenuIfMissing(bool isSave, bool clearOnExit)
    {
        foreach (Menu menu in m_menus)
            if (menu.GetType() == typeof(SaveMenu))
                return;

        SaveMenu saveMenu = new(this, m_window, m_config, m_console, m_soundManager, m_archiveCollection,
            m_saveGameManager, m_screenshotGenerator, Manager.CanSave, isSave, clearOnExit);

        m_menus.Add(saveMenu);
    }

    public void ShowOptionsMenu()
    {
        m_optionsLayer.ClearOnExit = true;
        m_optionsLayer.Animation.AnimateIn();
        Manager.Add(m_optionsLayer);
    }

    public void ShowMessage(MessageMenu message)
    {
        m_menus.Add(message);
    }

    public bool OpenModMenu(string menuName)
    {
        if (!m_archiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue(menuName, out var def))
            return false;

        var modMenu = new ModOptionMenu(this, m_window, m_config, m_console, m_soundManager, m_archiveCollection, def);
        if (m_menus.Count > 0 && m_menus[^1] is ModOptionMenu)
            m_menus.RemoveAt(m_menus.Count - 1);
        PushMenu(modMenu);
        return true;
    }

    public void ExecuteModCommand(string rawCommand, bool keepOpen = false, ModOptionMenu? sourceMenu = null)
    {
        if (rawCommand.Trim().Equals("AutoHUD", StringComparison.OrdinalIgnoreCase))
        {
            m_console.SubmitInputText("AutoHUD");
            return;
        }

        var expanded = m_archiveCollection.Definitions.KeyConf.ExpandCommands(rawCommand);
        bool suppressClose = keepOpen && HasActionableCommand(expanded);
        var world = suppressClose ? Manager.WorldLayer?.World : null;
        int msgSeqBefore = world?.AcsExecutor.Hud.LastMessageSequence ?? 0;
        int resetCount = 0;

        foreach (string cmd in expanded)
        {
            if (string.IsNullOrWhiteSpace(cmd))
                continue;

            int space = cmd.IndexOf(' ');
            string verb = space >= 0 ? cmd[..space] : cmd;
            string arg = space >= 0 ? cmd[(space + 1)..].Trim() : string.Empty;

            if (verb.Equals("CloseMenu", StringComparison.OrdinalIgnoreCase))
            {
                if (!suppressClose)
                    Manager.RemoveMenu();
                continue;
            }

            if (verb.Equals("openmenu", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(arg))
            {
                OpenModMenu(arg);
                continue;
            }

            if (verb.Equals("wait", StringComparison.OrdinalIgnoreCase))
                continue;

            if (verb.Equals("resetcvar", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(arg))
            {
                ResetModCVar(arg);
                resetCount++;
                continue;
            }

            if (suppressClose && world != null && TryExecuteImmediateAcsCommand(world, verb, arg))
                continue;

            m_console.SubmitInputText(cmd);
        }

        if (resetCount > 0)
        {
            if (m_config is Helion.Util.Configs.Impl.FileConfig fileConfig)
                fileConfig.Write(null, false);
            m_soundManager.PlayStaticSound(Constants.MenuSounds.Change);
            sourceMenu?.SetStatusFeedback("Options reset to default.", isError: false);
        }

        if (suppressClose)
        {
            bool playedWorldSound = false;
            if (world != null && world.SoundManager.HasPendingSounds)
            {
                playedWorldSound = true;
                world.SoundManager.PlayPendingSounds();
            }

            if (!playedWorldSound)
            {
                m_soundManager.PlayStaticSound(Constants.MenuSounds.Choose);
                m_soundManager.Update();
            }

            if (sourceMenu != null && world != null && world.AcsExecutor.Hud.LastMessageSequence != msgSeqBefore)
            {
                string cleaned = AcsHudState.StripColorCodes(world.AcsExecutor.Hud.LastMessageText);
                string font = world.AcsExecutor.Hud.LastMessageFont;
                bool isSingleGlyphOverlay = cleaned.Length <= 1 &&
                    !string.IsNullOrEmpty(font) &&
                    !font.Equals("BIGFONT", StringComparison.OrdinalIgnoreCase) &&
                    !font.Equals("SMALLFONT", StringComparison.OrdinalIgnoreCase) &&
                    !font.Equals("CONFONT", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(cleaned) && !isSingleGlyphOverlay)
                    sourceMenu.SetStatusFeedback(cleaned, IsErrorStatusMessage(cleaned));
            }
        }
    }

    private void ResetModCVar(string rawArg)
    {
        string cvarName = rawArg.Trim().Trim('"', ';');
        if (string.IsNullOrEmpty(cvarName))
            return;

        string defaultValue = "0";
        var defaultType = Resources.Definitions.ZDoom.CVarInfoType.String;
        if (m_archiveCollection.Definitions.CVarInfo.Entries.TryGetValue(cvarName, out var entry))
        {
            defaultValue = entry.DefaultValue;
            defaultType = entry.Type;
        }
        else if (Helion.World.WorldBase.TryGetBuiltInCVarDefault(cvarName, out string builtIn))
        {
            defaultValue = builtIn;
        }

        var world = Manager.WorldLayer?.World;
        var rt = world?.ZScriptRuntime;
        if (rt != null)
        {
            var cv = rt.GetCVar(cvarName);
            if (cv != null)
                cv.SetString(defaultValue);
            else
                rt.SetOrCreateCVar(cvarName, defaultType, defaultValue);
        }

        m_config.SetSavedCVarValue(cvarName, defaultValue);
        world?.OnModCVarChanged(cvarName);
    }

    private static bool HasActionableCommand(List<string> expanded)
    {
        for (int i = 0; i < expanded.Count; i++)
        {
            string cmd = expanded[i];
            if (string.IsNullOrWhiteSpace(cmd))
                continue;

            int space = cmd.IndexOf(' ');
            string verb = space >= 0 ? cmd[..space] : cmd;
            if (!verb.Equals("CloseMenu", StringComparison.OrdinalIgnoreCase) &&
                !verb.Equals("wait", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryExecuteImmediateAcsCommand(Helion.World.WorldBase world, string verb, string arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
            return false;

        if (verb.Equals("pukename", StringComparison.OrdinalIgnoreCase))
        {
            var tokens = SplitCommandArgs(arg);
            if (tokens.Count == 0)
                return false;

            string scriptName = tokens[0];
            int argStart = tokens.Count > 1 && tokens[1].Equals("always", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            uint[] scriptArgs = ParseAcsScriptArgs(tokens, argStart);
            var threadInfo = WorldExecutor.CreateThreadInfoData(world.Player, null, true);
            world.AcsExecutor.ScriptStartResult(scriptName, scriptArgs, threadInfo);
            return true;
        }

        if (verb.Equals("puke", StringComparison.OrdinalIgnoreCase))
        {
            var tokens = SplitCommandArgs(arg);
            if (tokens.Count == 0 || !int.TryParse(tokens[0], out int scriptNum))
                return false;

            uint resolvedNum = unchecked((uint)(scriptNum < 0 ? -scriptNum : scriptNum));
            uint[] scriptArgs = ParseAcsScriptArgs(tokens, 1);
            var threadInfo = WorldExecutor.CreateThreadInfoData(world.Player, null, true);
            world.AcsExecutor.ScriptStartResult(resolvedNum, scriptArgs, threadInfo);
            return true;
        }

        return false;
    }

    private static List<string> SplitCommandArgs(string input)
    {
        var result = new List<string>(5);
        int i = 0;
        while (i < input.Length)
        {
            while (i < input.Length && char.IsWhiteSpace(input[i]))
                i++;
            if (i >= input.Length)
                break;

            if (input[i] == '"')
            {
                i++;
                int start = i;
                while (i < input.Length && input[i] != '"')
                    i++;
                result.Add(input[start..i]);
                if (i < input.Length && input[i] == '"')
                    i++;
            }
            else
            {
                int start = i;
                while (i < input.Length && !char.IsWhiteSpace(input[i]))
                    i++;
                result.Add(input[start..i]);
            }
        }
        return result;
    }

    private static uint[] ParseAcsScriptArgs(List<string> tokens, int startIndex)
    {
        int count = Math.Min(4, Math.Max(0, tokens.Count - startIndex));
        if (count == 0)
            return [];

        uint[] scriptArgs = new uint[count];
        for (int i = 0; i < count; i++)
        {
            if (int.TryParse(tokens[startIndex + i], out int parsed))
                scriptArgs[i] = unchecked((uint)parsed);
        }
        return scriptArgs;
    }

    public static bool IsErrorStatusMessage(string message)
    {
        return message.Contains("not enough", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("not needed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("not purchased", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("already", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("max ", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("maxed", StringComparison.OrdinalIgnoreCase) ||
               message.StartsWith("no ", StringComparison.OrdinalIgnoreCase) ||
               message.StartsWith("only in ", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("require", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("need ", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("don't have", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("can only", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("can't", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("full", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("insufficient", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("failed", StringComparison.OrdinalIgnoreCase);
    }

    public void Close()
    {
        Animation.AnimateOut();
    }

    public void RunLogic(TickerInfo tickerInfo)
    {
        // No logic.
    }

    public void Dispose()
    {
        if (m_disposed)
            return;

        // This comes first because when we're removing ourselves from the
        // parent, we run into an infinite loop. This short-circuits it.
        m_disposed = true;

        m_menus.Clear();

        Manager.Remove(this);
    }
}
