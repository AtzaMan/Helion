using System;
using System.Collections.Generic;
using System.Linq;
using Helion.Audio.Sounds;
using Helion.Layer.Images;
using Helion.Layer.Menus;
using Helion.Layer.Options;
using Helion.Menus.Base;
using Helion.Render.Common.Enums;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Consoles;
using Helion.Util.Extensions;
using Helion.Window;
using Helion.World.Save;

namespace Helion.Menus.Impl;

public class MainMenu : Menu
{
    public const int MenuItemHeight = 16;
    private const int OffsetX = 97;
    private const int PaddingY = 0;

    private readonly MenuLayer m_parent;
    private readonly SoundManager m_soundManager;
    private readonly OptionsLayer m_optionsLayer;

    public MainMenu(MenuLayer parent, IWindow window, IConfig config, HelionConsole console, SoundManager soundManager,
        ArchiveCollection archiveCollection, SaveGameManager saveManager, OptionsLayer optionsLayer, IScreenshotGenerator screenshotGenerator)
        : base(window, config, console, soundManager, archiveCollection)
    {
        m_parent = parent;
        m_soundManager = soundManager;
        m_optionsLayer = optionsLayer;

        if (archiveCollection.Definitions.MenuDef.ListMenuDefs.TryGetValue("MainMenu", out var customMainDef) &&
            customMainDef.IsFullReplacement &&
            customMainDef.Items.Count > 0)
        {
            BuildCustomMainMenu(window, config, soundManager, archiveCollection, saveManager, screenshotGenerator, customMainDef);
            return;
        }

        int offsetY = 64;
        if (archiveCollection.IWadType != IWadBaseType.Doom1 && archiveCollection.IWadType != IWadBaseType.ChexQuest)
            offsetY += 8;

        List<IMenuComponent> components =
        [
            new MenuImageComponent("M_DOOM", offsetX: 94, paddingTopY: 2, imageAlign: Align.TopLeft, addToOffsetY: false),
            CreateMenuOption("M_NGAME", OffsetX, offsetY, CreateNewGameMenu())
        ];

        // Surface custom MENUDEF MainMenu entries (e.g. Doom EXP's M_BUY -> BuyMenu, Brutal Doom Options)
        HashSet<string> seenCustomTargets = new(StringComparer.OrdinalIgnoreCase);
        if (archiveCollection.Definitions.MenuDef.ListMenus.TryGetValue("MainMenu", out var customMainItems))
        {
            foreach (var item in customMainItems)
            {
                if (IsBuiltInMainMenuTarget(item.TargetMenu))
                    continue;
                if (!archiveCollection.Definitions.MenuDef.OptionMenus.ContainsKey(item.TargetMenu))
                    continue;
                if (!seenCustomTargets.Add(item.TargetMenu))
                    continue;

                string target = item.TargetMenu;
                string patch = item.IsPatch ? item.PatchOrText : string.Empty;
                string title = item.IsPatch
                    ? item.TargetMenu
                    : ResolveMainMenuLabel(archiveCollection, item.PatchOrText);
                components.Add(new MenuImageComponent(
                    patch, OffsetX, PaddingY, "M_SKULL1", "M_SKULL2",
                    CreateModMenuAction(target),
                    imageAlign: Align.TopLeft,
                    overrideY: MenuItemHeight,
                    title: title,
                    upscaleWithText: true));
            }
        }

        components.Add(CreateMenuOption("M_OPTION", OffsetX, PaddingY, CreateOptionsLayer()));

        // Surface AddOptionMenu "OptionsMenu" mod settings submenus.
        // A single mod submenu is shown directly for 1-click access; 2+ submenus are grouped into
        // a single "Mod Options" entry so MainMenu never overflows vertically or horizontally.
        if (archiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("OptionsMenu", out var extraOptions))
        {
            List<MenuDefItem> modOptionSubmenus = [];
            HashSet<string> seenTargets = new(seenCustomTargets, StringComparer.OrdinalIgnoreCase);
            foreach (var item in extraOptions.Items)
            {
                if (item.Kind != MenuDefItemKind.Submenu || string.IsNullOrEmpty(item.CommandOrCVar))
                    continue;
                if (!archiveCollection.Definitions.MenuDef.OptionMenus.ContainsKey(item.CommandOrCVar))
                    continue;
                if (!seenTargets.Add(item.CommandOrCVar))
                    continue;

                modOptionSubmenus.Add(item);
            }

            if (modOptionSubmenus.Count == 1)
            {
                var item = modOptionSubmenus[0];
                string target = item.CommandOrCVar;
                string label = ResolveMainMenuLabel(archiveCollection, item.Label);
                components.Add(new MenuImageComponent(
                    string.Empty, OffsetX, PaddingY, "M_SKULL1", "M_SKULL2",
                    CreateModMenuAction(target),
                    imageAlign: Align.TopLeft,
                    overrideY: MenuItemHeight,
                    title: label,
                    upscaleWithText: true));
            }
            else if (modOptionSubmenus.Count > 1)
            {
                var groupedDef = new MenuDefOptionMenu
                {
                    Name = "ModOptionsMenu",
                    Title = "Mod Options"
                };
                foreach (var item in modOptionSubmenus)
                {
                    groupedDef.Items.Add(new MenuDefItem
                    {
                        Kind = MenuDefItemKind.Submenu,
                        Label = item.Label,
                        CommandOrCVar = item.CommandOrCVar,
                        Tooltip = item.Tooltip
                    });
                }

                components.Add(new MenuImageComponent(
                    string.Empty, OffsetX, PaddingY, "M_SKULL1", "M_SKULL2",
                    () => new ModOptionMenu(m_parent, Window, Config, Console, SoundManager, ArchiveCollection, groupedDef),
                    imageAlign: Align.TopLeft,
                    overrideY: MenuItemHeight,
                    title: "Mod Options",
                    upscaleWithText: true));
            }
        }

        components.Add(CreateMenuOption("M_LOADG", OffsetX, PaddingY, () => new SaveMenu(m_parent, window, config, Console, soundManager, ArchiveCollection, saveManager, screenshotGenerator, false, false, false)));
        components.Add(CreateMenuOption("M_SAVEG", OffsetX, PaddingY, CreateSaveMenu(saveManager, screenshotGenerator)));

        if (archiveCollection.Definitions.MapInfoDefinition.GameDefinition.DrawReadThis)
            components.Add(CreateMenuOption("M_RDTHIS", OffsetX, PaddingY, ShowReadThis()));
        components.Add(CreateMenuOption("M_QUITG", OffsetX, PaddingY, () => new QuitGameMenu(window, config, Console, soundManager, ArchiveCollection)));

        Components = Components.AddRange(components);

        SetToFirstActiveComponent();
    }

    private void BuildCustomMainMenu(IWindow window, IConfig config, SoundManager soundManager,
        ArchiveCollection archiveCollection, SaveGameManager saveManager, IScreenshotGenerator screenshotGenerator,
        MenuDefListMenu customMainDef)
    {
        CustomListMenu = customMainDef;
        string selector = customMainDef.SelectorPatch ?? "M_SKULL1";
        string selectorInactive = customMainDef.HasSelector ? selector : "M_SKULL2";
        int itemX = customMainDef.PositionX ?? OffsetX;
        int rowHeight = customMainDef.LineSpacing ?? MenuItemHeight;

        List<IMenuComponent> components = [];
        HashSet<string> seenTargets = new(StringComparer.OrdinalIgnoreCase);

        foreach (var item in customMainDef.Items)
        {
            if (item.RequiresReadThis && !archiveCollection.Definitions.MapInfoDefinition.GameDefinition.DrawReadThis)
                continue;

            Func<Menu?>? action = ResolveMainMenuTargetAction(item.TargetMenu, window, config, soundManager, saveManager, screenshotGenerator);
            if (action == null)
                continue;

            seenTargets.Add(item.TargetMenu);
            string patch = item.IsPatch ? item.PatchOrText : string.Empty;
            string title = item.IsPatch
                ? item.TargetMenu
                : ResolveMainMenuLabel(archiveCollection, item.PatchOrText);

            components.Add(new MenuImageComponent(
                patch, itemX, PaddingY, selector, selectorInactive,
                action,
                imageAlign: Align.TopLeft,
                overrideY: rowHeight,
                title: title,
                upscaleWithText: true));
        }

        // Surface any additional mod AddOptionMenu "OptionsMenu" submenus not already present in ListMenu "MainMenu".
        if (archiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("OptionsMenu", out var extraOptions))
        {
            List<MenuDefItem> modOptionSubmenus = [];
            foreach (var item in extraOptions.Items)
            {
                if (item.Kind != MenuDefItemKind.Submenu || string.IsNullOrEmpty(item.CommandOrCVar))
                    continue;
                if (!archiveCollection.Definitions.MenuDef.OptionMenus.ContainsKey(item.CommandOrCVar))
                    continue;
                if (!seenTargets.Add(item.CommandOrCVar))
                    continue;
                modOptionSubmenus.Add(item);
            }

            if (modOptionSubmenus.Count == 1)
            {
                var item = modOptionSubmenus[0];
                int insertIdx = Math.Max(0, components.Count - 1);
                components.Insert(insertIdx, new MenuImageComponent(
                    string.Empty, itemX, PaddingY, selector, selectorInactive,
                    CreateModMenuAction(item.CommandOrCVar),
                    imageAlign: Align.TopLeft,
                    overrideY: rowHeight,
                    title: ResolveMainMenuLabel(archiveCollection, item.Label),
                    upscaleWithText: true));
            }
            else if (modOptionSubmenus.Count > 1)
            {
                var groupedDef = new MenuDefOptionMenu { Name = "ModOptionsMenu", Title = "Mod Options" };
                foreach (var item in modOptionSubmenus)
                {
                    groupedDef.Items.Add(new MenuDefItem
                    {
                        Kind = MenuDefItemKind.Submenu,
                        Label = item.Label,
                        CommandOrCVar = item.CommandOrCVar,
                        Tooltip = item.Tooltip
                    });
                }

                int insertIdx = Math.Max(0, components.Count - 1);
                components.Insert(insertIdx, new MenuImageComponent(
                    string.Empty, itemX, PaddingY, selector, selectorInactive,
                    () => new ModOptionMenu(m_parent, Window, Config, Console, SoundManager, ArchiveCollection, groupedDef),
                    imageAlign: Align.TopLeft,
                    overrideY: rowHeight,
                    title: "Mod Options",
                    upscaleWithText: true));
            }
        }

        Components = Components.AddRange(components);
        SetToFirstActiveComponent();
    }

    private Func<Menu?>? ResolveMainMenuTargetAction(string target, IWindow window, IConfig config,
        SoundManager soundManager, SaveGameManager saveManager, IScreenshotGenerator screenshotGenerator)
    {
        if (target.EqualsIgnoreCase("PlayerclassMenu") ||
            target.EqualsIgnoreCase("EpisodeMenu") ||
            target.EqualsIgnoreCase("SkillMenu") ||
            target.EqualsIgnoreCase("NewGameMenu"))
        {
            return CreateNewGameMenu();
        }
        if (target.EqualsIgnoreCase("OptionsMenu"))
            return CreateOptionsLayer();
        if (target.EqualsIgnoreCase("LoadGameMenu"))
            return () => new SaveMenu(m_parent, window, config, Console, soundManager, ArchiveCollection, saveManager, screenshotGenerator, false, false, false);
        if (target.EqualsIgnoreCase("SaveGameMenu"))
            return CreateSaveMenu(saveManager, screenshotGenerator);
        if (target.EqualsIgnoreCase("ReadThisMenu"))
            return ShowReadThis();
        if (target.EqualsIgnoreCase("QuitMenu"))
            return () => new QuitGameMenu(window, config, Console, soundManager, ArchiveCollection);
        if (ArchiveCollection.Definitions.MenuDef.OptionMenus.ContainsKey(target))
            return CreateModMenuAction(target);

        return null;
    }

    private static string ResolveMainMenuLabel(ArchiveCollection archiveCollection, string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        string text = raw.StartsWith('$') ? archiveCollection.Language.GetMessage(raw) : raw;
        if (string.IsNullOrEmpty(text) && raw.StartsWith('$'))
            text = raw[1..];
        return ModOptionMenu.SanitizeMenuLabel(text);
    }

    private static bool IsBuiltInMainMenuTarget(string target) =>
        target.EqualsIgnoreCase("PlayerclassMenu") ||
        target.EqualsIgnoreCase("EpisodeMenu") ||
        target.EqualsIgnoreCase("SkillMenu") ||
        target.EqualsIgnoreCase("NewGameMenu") ||
        target.EqualsIgnoreCase("OptionsMenu") ||
        target.EqualsIgnoreCase("LoadGameMenu") ||
        target.EqualsIgnoreCase("SaveGameMenu") ||
        target.EqualsIgnoreCase("ReadThisMenu") ||
        target.EqualsIgnoreCase("QuitMenu");

    private Func<Menu?> CreateModMenuAction(string menuName)
    {
        return () =>
        {
            if (ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue(menuName, out var def))
                return new ModOptionMenu(m_parent, Window, Config, Console, SoundManager, ArchiveCollection, def);
            return null;
        };
    }

    private static MenuImageComponent CreateMenuOption(string image, int offsetX, int paddingY, Func<Menu?> action)
    {
        return new MenuImageComponent(image, offsetX, paddingY, "M_SKULL1", "M_SKULL2", action, imageAlign: Align.TopLeft, overrideY: MenuItemHeight, upscaleWithText: true);
    }

    private Func<Menu?> CreateOptionsLayer()
    {
        return () =>
        {
            m_optionsLayer.Animation.AnimateIn();
            m_parent.Manager.Add(m_optionsLayer);        
            return null;
        };
    }

    private Func<Menu?> CreateSaveMenu(SaveGameManager saveManager, IScreenshotGenerator screenshotGenerator)
    {
        return () =>
        {
            return new SaveMenu(m_parent, Window, Config, Console, SoundManager, ArchiveCollection, saveManager, screenshotGenerator,
                m_parent.Manager.CanSave, true, false);
        };
    }

    private Func<Menu?> CreateNewGameMenu()
    {
        if (NewGamePlayerClassMenu.GetSelectablePlayerClasses(ArchiveCollection).Count > 1)
            return () => new NewGamePlayerClassMenu(Window, Config, Console, SoundManager, ArchiveCollection);

        return NewGamePlayerClassMenu.CreateNextNewGameMenu(Window, Config, Console, SoundManager, ArchiveCollection);
    }

    private Func<Menu?> ShowReadThis()
    {
        return () =>
        {
            if (m_parent.Manager.ReadThisLayer == null)
            {
                if (ReadThisLayer.TryCreate(m_parent.Manager, m_soundManager, ArchiveCollection, out var layer))
                    m_parent.Manager.Add(layer);
            }

            return null;
        };
    }
}
