using Helion.Audio.Sounds;
using Helion.Menus.Base;
using Helion.Render.Common.Enums;
using Helion.Resources.Archives.Collection;
using Helion.Util.Configs;
using Helion.Util.Consoles;
using Helion.Util.Extensions;
using Helion.Window;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Helion.Menus.Impl;

public class NewGamePlayerClassMenu : Menu
{
    public readonly record struct PlayerClassChoice(string ClassName, string DisplayName);

    private const int OffsetX = 48;
    private const int RowHeight = 16;

    public IReadOnlyList<PlayerClassChoice> Choices { get; }
    public string MenuTitle { get; }

    public static List<PlayerClassChoice> GetSelectablePlayerClasses(ArchiveCollection archiveCollection)
    {
        var rawClasses = archiveCollection.Definitions.MapInfoDefinition.GameDefinition.PlayerClasses;
        if (rawClasses.Count == 0)
            rawClasses = archiveCollection.Definitions.KeyConf.PlayerClasses;

        List<PlayerClassChoice> result = new(rawClasses.Count);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string className in rawClasses)
        {
            if (string.IsNullOrWhiteSpace(className) || !seen.Add(className))
                continue;

            var def = archiveCollection.EntityDefinitionComposer.GetByName(className);
            if (def == null)
                continue;

            string rawDisplay = def.Properties.Player.DisplayName;
            string displayName = string.IsNullOrWhiteSpace(rawDisplay)
                ? def.Name
                : (rawDisplay.StartsWith('$') ? archiveCollection.Language.GetMessage(rawDisplay) : rawDisplay);

            result.Add(new PlayerClassChoice(def.Name, displayName));
        }

        return result;
    }

    public static string GetMenuTitle(ArchiveCollection archiveCollection)
    {
        if (archiveCollection.Definitions.MenuDef.ListMenuTitles.TryGetValue("PlayerclassMenu", out string? customTitle) &&
            !string.IsNullOrWhiteSpace(customTitle))
        {
            return customTitle.StartsWith('$')
                ? archiveCollection.Language.GetMessage(customTitle)
                : customTitle;
        }

        string fallback = archiveCollection.Language.GetMessage("$MNU_CHOOSECLASS");
        return string.IsNullOrWhiteSpace(fallback) || fallback.Equals("$MNU_CHOOSECLASS", StringComparison.OrdinalIgnoreCase)
            ? "Choose Class:"
            : fallback;
    }

    public static bool HasEpisodeMenu(ArchiveCollection archiveCollection)
    {
        var visibleEpisodes = NewGameEpisodeMenu.GetVisibleEpisodes(archiveCollection);
        return visibleEpisodes.Count > 1 || visibleEpisodes.Any(e => !e.PicName.Empty());
    }

    public static string? GetDefaultEpisodeStartMap(ArchiveCollection archiveCollection)
    {
        var visibleEpisodes = NewGameEpisodeMenu.GetVisibleEpisodes(archiveCollection);
        if (visibleEpisodes.Count > 0)
            return visibleEpisodes[0].StartMap;

        var allEpisodes = archiveCollection.Definitions.MapInfoDefinition.MapInfo.Episodes;
        return allEpisodes.Count > 0 ? allEpisodes[0].StartMap : null;
    }

    public static Func<Menu?> CreateNextNewGameMenu(IWindow window, IConfig config, HelionConsole console,
        SoundManager soundManager, ArchiveCollection archiveCollection)
    {
        return HasEpisodeMenu(archiveCollection)
            ? () => new NewGameEpisodeMenu(window, config, console, soundManager, archiveCollection)
            : () => new NewGameSkillMenu(window, config, console, soundManager, archiveCollection, GetDefaultEpisodeStartMap(archiveCollection));
    }

    public NewGamePlayerClassMenu(IWindow window, IConfig config, HelionConsole console, SoundManager soundManager,
        ArchiveCollection archiveCollection)
        : base(window, config, console, soundManager, archiveCollection, 16, true)
    {
        var classes = GetSelectablePlayerClasses(archiveCollection);
        Choices = classes;
        MenuTitle = GetMenuTitle(archiveCollection);

        if (archiveCollection.Definitions.MenuDef.ListMenuDefs.TryGetValue("PlayerclassMenu", out var customClassDef) &&
            customClassDef.IsFullReplacement &&
            !string.IsNullOrEmpty(customClassDef.FontName))
        {
            CustomListMenu = customClassDef;
        }

        if (CustomListMenu == null)
        {
            Components = Components.Add(new MenuImageComponent(
                string.Empty,
                offsetX: 0,
                paddingTopY: 4,
                imageAlign: Align.TopMiddle,
                paddingBottomY: 16,
                overrideY: 18,
                title: MenuTitle,
                upscaleWithText: true));
        }

        int selectedOffset = 0;
        string? currentSelected = config.Game.SelectedPlayerClass;
        for (int i = 0; i < classes.Count; i++)
        {
            var choice = classes[i];
            if (!string.IsNullOrEmpty(currentSelected) &&
                currentSelected.Equals(choice.ClassName, StringComparison.OrdinalIgnoreCase))
            {
                selectedOffset = i;
            }

            Components = Components.Add(new MenuImageComponent(
                string.Empty,
                OffsetX,
                0,
                "M_SKULL1",
                "M_SKULL2",
                SelectClass(choice.ClassName),
                imageAlign: Align.TopLeft,
                overrideY: RowHeight,
                title: choice.DisplayName,
                upscaleWithText: true));
        }

        if (classes.Count > 1 && !archiveCollection.Definitions.GameInfoDefinition.NoRandomPlayerClass)
        {
            string randomLabel = archiveCollection.Language.GetMessage("$MNU_RANDOM");
            if (string.IsNullOrWhiteSpace(randomLabel) || randomLabel.Equals("$MNU_RANDOM", StringComparison.OrdinalIgnoreCase))
                randomLabel = "Random";

            Components = Components.Add(new MenuImageComponent(
                string.Empty,
                OffsetX,
                0,
                "M_SKULL1",
                "M_SKULL2",
                SelectRandomClass(),
                imageAlign: Align.TopLeft,
                overrideY: RowHeight,
                title: randomLabel,
                upscaleWithText: true));
        }

        SetToFirstActiveComponent();
        ComponentIndex += selectedOffset;

        Func<Menu?> SelectClass(string className)
        {
            return () =>
            {
                config.Game.SelectedPlayerClass = className;
                return CreateNextNewGameMenu(window, config, console, soundManager, archiveCollection)();
            };
        }

        Func<Menu?> SelectRandomClass()
        {
            return () =>
            {
                if (classes.Count > 0)
                    config.Game.SelectedPlayerClass = classes[Random.Shared.Next(classes.Count)].ClassName;
                return CreateNextNewGameMenu(window, config, console, soundManager, archiveCollection)();
            };
        }
    }
}
