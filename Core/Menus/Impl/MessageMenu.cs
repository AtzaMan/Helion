using Helion.Audio.Sounds;
using Helion.Menus.Base;
using Helion.Menus.Base.Text;
using Helion.Resources.Archives.Collection;
using Helion.Util.Configs;
using Helion.Util.Consoles;
using System;
using System.Collections.Generic;
using Helion.Window;
using Helion.Window.Input;
using Helion.Util;

namespace Helion.Menus.Impl;

public class MessageMenu : Menu
{
    public readonly bool IsYesNoConfirm;
    public readonly bool ClearMenus;
    private readonly bool m_confirmWithEnter;

    // True if IsYesNoConfirm and Y was pressed
    public event EventHandler<bool>? Cleared;

    public MessageMenu(IWindow window, IConfig config, HelionConsole console, SoundManager soundManager, ArchiveCollection archiveCollection,
        IList<string> text, bool isYesNoConfirm = false, bool clearMenus = true, string font = Constants.Fonts.Small, bool confirmWithEnter = false)
        : base(window, config, console, soundManager, archiveCollection, 90, clearOnClose: clearMenus)
    {
        IsYesNoConfirm = isYesNoConfirm;
        ClearMenus = clearMenus;
        m_confirmWithEnter = confirmWithEnter;

        int linePadding = text.Count > 5 ? 4 : 8;
        for (int i = 0; i < text.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(text[i]))
            {
                Components = Components.Add(new MenuPaddingComponent(linePadding + 2));
                continue;
            }

            Components = Components.Add(new MenuSmallTextComponent(text[i], font: font, lineWrap: true));
            if (i != text.Count - 1)
                Components = Components.Add(new MenuPaddingComponent(linePadding));
        }

        SetToFirstActiveComponent();
    }

    public bool ShouldClear(IConsumableInput input)
    {
        if (IsYesNoConfirm)
        {
            if (input.ConsumeKeyPressed(Key.Y) || input.ConsumeKeyPressed(Key.ButtonA) ||
                (m_confirmWithEnter && input.ConsumeKeyPressed(Key.Enter)))
            {
                Cleared?.Invoke(this, true);
                return true;
            }
            if (input.ConsumeKeyPressed(Key.N) || input.ConsumeKeyPressed(Key.ButtonB))
            {
                Cleared?.Invoke(this, false);
                return true;
            }
        }
        else if (input.Manager.HasAnyKeyPressed())
        {
            Cleared?.Invoke(this, false);
            return true;
        }

        return false;
    }
}
