using System;
using Helion.ACS;
using Helion.Audio.Sounds;
using Helion.Menus.Base;
using Helion.Menus.Base.Text;
using Helion.Resources.Archives.Collection;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Consoles;
using Helion.Util.RandomGenerators;
using Helion.Window;
using Helion.Window.Input;

namespace Helion.Menus.Impl;

public class QuitGameMenu : Menu
{
    public readonly string DialogFontName;
    public readonly int DialogFontSize;
    public readonly bool UseCleanScaling;
    public int SelectedChoice;
    public bool ShowYesNoChoices => UseCleanScaling;
    public bool CancelRequested { get; private set; }

    private readonly Func<Menu?> m_quitAction;

    public QuitGameMenu(IWindow window, IConfig config, HelionConsole console, SoundManager soundManager, ArchiveCollection archiveCollection) :
        base(window, config, console, soundManager, archiveCollection, 90)
    {
        DialogFontName = MessageMenu.ResolveDialogFont(archiveCollection, Constants.Fonts.Small, out DialogFontSize, out UseCleanScaling);

        m_quitAction = () =>
        {
            string soundLookup = archiveCollection.Definitions.MapInfoDefinition.GameDefinition.QuitSound;
            var soundInfo = archiveCollection.Definitions.SoundInfo.Lookup(soundLookup, new TrueRandom());
            if (soundInfo != null)
            {
                var audioSource = soundManager.PlayStaticSound(soundInfo.Name);
                if (audioSource != null)
                {
                    audioSource.Completed += AudioSource_Completed;
                    soundManager.Update();
                    return null;
                }
            }
            else
            {
                Exit();
            }

            return null;
        };

        var quitMessages = archiveCollection.Definitions.MapInfoDefinition.GameDefinition.QuitMessages;
        if (quitMessages.Count > 0)
        {
            var random = new TrueRandom();
            var lines = new System.Collections.Generic.List<string>(archiveCollection.Definitions.Language.GetMessages(quitMessages[random.NextByte() % quitMessages.Count]));
            int linePadding = UseCleanScaling ? 2 : 0;
            int sectionPadding = UseCleanScaling ? Math.Max(10, DialogFontSize) : 8;
            for (int i = 0; i < lines.Count; i++)
            {
                string cleanLine = AcsHudState.ParseLeadingColorAndStripCodes(lines[i], out _);
                Components = Components.Add(new MenuSmallTextComponent(cleanLine, font: DialogFontName, lineWrap: true, size: DialogFontSize));
                if (linePadding > 0 && i < lines.Count - 1)
                    Components = Components.Add(new MenuPaddingComponent(linePadding));
            }

            Components = Components.Add(new MenuPaddingComponent(sectionPadding));
            string dosy = AcsHudState.ParseLeadingColorAndStripCodes(archiveCollection.Definitions.Language.GetMessage("$DOSY"), out _);
            Components = Components.Add(new MenuSmallTextComponent(dosy, font: DialogFontName, lineWrap: true, size: DialogFontSize));
        }
        else
        {
            m_quitAction();
        }

        SetToFirstActiveComponent();
    }

    public void ConfirmQuit() => m_quitAction();

    public void RequestCancel() => CancelRequested = true;

    private void AudioSource_Completed(object? sender, EventArgs e) =>
        Exit();

    private void Exit() =>
        Console.SubmitInputText("exit");

    public override void HandleInput(IConsumableInput input)
    {
        if (ShowYesNoChoices)
        {
            if (input.ConsumeKeyPressed(Key.Up) || input.ConsumeKeyPressed(Key.DPadUp) ||
                input.ConsumeKeyPressed(Key.Down) || input.ConsumeKeyPressed(Key.DPadDown))
            {
                SelectedChoice = 1 - SelectedChoice;
                SoundManager.PlayStaticSound(Constants.MenuSounds.Cursor);
                return;
            }

            if (input.ConsumeKeyPressed(Key.Enter))
            {
                if (SelectedChoice == 0)
                    m_quitAction();
                else
                    CancelRequested = true;
                return;
            }

            if (input.ConsumeKeyPressed(Key.N))
            {
                CancelRequested = true;
                return;
            }
        }

        if (input.ConsumeKeyPressed(Key.Y) || input.ConsumeKeyPressed(Key.ButtonA) || (!ShowYesNoChoices && input.ConsumeKeyPressed(Key.MouseLeft)))
            m_quitAction();

        base.HandleInput(input);
    }
}
