using Helion.ACS;
using Helion.Audio.Sounds;
using Helion.Graphics;
using Helion.Maps.Shared;
using Helion.Menus.Base;
using Helion.Render.Common.Enums;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util.Configs;
using Helion.Util.Configs.Values;
using Helion.Util.Consoles;
using Helion.Window;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Helion.Menus.Impl;

public class NewGameSkillMenu : Menu
{
    private readonly IConfig m_config;
    private readonly HelionConsole m_console;
    private readonly string? m_episode;
    private readonly List<SkillDef> m_confirmSkills = new();
    private SkillDef? m_confirmSkillLevel;

    private const int OffsetX = 48;
    private const int PaddingY = 0;

    public NewGameSkillMenu(IWindow window, IConfig config, HelionConsole console, SoundManager soundManager,
            ArchiveCollection archiveCollection, string? episode) :
        base(window, config, console, soundManager, archiveCollection, 6, true)
    {
        m_config = config;
        m_console = console;
        m_episode = episode;

        if (archiveCollection.Definitions.MenuDef.ListMenuDefs.TryGetValue("SkillMenu", out var customSkillDef) &&
            customSkillDef.IsFullReplacement &&
            !string.IsNullOrEmpty(customSkillDef.FontName))
        {
            CustomListMenu = customSkillDef;
        }

        if (CustomListMenu == null)
        {
            Components = Components.AddRange(new[]
            {
                CreateMenuOption("M_NEWG", 96, 8, overrideY: 16),
                CreateMenuOption("M_SKILL", 54, 8, paddingBottomY: 8, overrideY: 24),
            });
        }

        var defaultSkillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.None);
        int indexOffset = 0;
        int index = 0;

        foreach (var skillDef in archiveCollection.Definitions.MapInfoDefinition.MapInfo.Skills)
        {
            if (skillDef == defaultSkillDef)
                indexOffset = index;

            IMenuComponent component;
            string rawTitle = ArchiveCollection.Language.GetMessage(skillDef.Name);
            string title = AcsHudState.ParseLeadingColorAndStripCodes(rawTitle, out Color? inlineColor);
            Color? skillColor = ResolveSkillTextColor(skillDef) ?? inlineColor;

            if (skillDef.MustConfirm)
            {
                m_confirmSkills.Add(skillDef);
                component = CreateMenuOption(skillDef.PicName, OffsetX, PaddingY, Confirm(skillDef),
                    overrideY: 16, title: title, textColor: skillColor);
            }
            else
            {
                component = CreateMenuOption(skillDef.PicName, OffsetX, PaddingY, CreateWorld(skillDef),
                    overrideY: 16, title: title, textColor: skillColor);
            }

            Components = Components.Add(component);
            index++;
        }

        // Menu title etc are menu components so offset by the index of the default difficulty
        SetToFirstActiveComponent();
        ComponentIndex += indexOffset;

        IMenuComponent CreateMenuOption(string image, int offsetX, int paddingY, Func<Menu?>? action = null, int paddingBottomY = 0, 
            int? overrideY = null, bool addToOffsetY = true, string title = "", Color? textColor = null)
        {
            return new MenuImageComponent(image, offsetX, paddingY, "M_SKULL1", "M_SKULL2", action,
                imageAlign: Align.TopLeft, paddingBottomY: paddingBottomY, overrideY: overrideY, addToOffsetY: addToOffsetY, 
                title: title, upscaleWithText: true, textColor: textColor);
        }

        Func<Menu?> Confirm(SkillDef skillDef)
        {
            return () =>
            {
                m_confirmSkillLevel = skillDef;
                string mustConfirmMessage = skillDef.MustConfirmMessage ?? "$NIGHTMARE";
                var msgLines = new List<string>(ArchiveCollection.Definitions.Language.GetMessages(mustConfirmMessage));
                if (msgLines.Count > 0 && !string.IsNullOrWhiteSpace(msgLines[^1]))
                    msgLines.Add(string.Empty);
                msgLines.AddRange(ArchiveCollection.Definitions.Language.GetMessages("$CONFIRM_YN"));

                var messageMenu = new MessageMenu(window, config, Console, soundManager, ArchiveCollection, msgLines, true, confirmWithEnter: true);
                messageMenu.Cleared += MessageMenu_Cleared;
                return messageMenu;
            };
        }

        Func<Menu?> CreateWorld(SkillDef skillDef)
        {
            return () =>
            {
                DoNewGame(skillDef);
                return null;
            };
        }
    }

    private void MessageMenu_Cleared(object? sender, bool confirmed)
    {
        if (confirmed && m_confirmSkillLevel != null)
            DoNewGame(m_confirmSkillLevel);
    }

    private void DoNewGame(SkillDef skillDef)
    {
        m_config.Game.SelectedSkillDefinition = skillDef;
        m_config.ApplyQueuedChanges(ConfigSetFlags.OnNewWorld);
        m_console.SubmitInputText($"map {m_episode ?? "MAP01"}");
    }

    public static Color? ResolveSkillTextColor(SkillDef skillDef)
    {
        if (!string.IsNullOrWhiteSpace(skillDef.TextColorName))
        {
            string name = skillDef.TextColorName.Trim();
            if (name.Equals("untranslated", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return MenuDefDefinition.ResolveColor(name, skillDef.TextColor.A > 0 ? skillDef.TextColor : Color.White);
        }

        return skillDef.TextColor.A > 0 ? skillDef.TextColor : null;
    }
}
