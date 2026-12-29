using Helion.ACS;
using Helion.Audio.Sounds;
using Helion.Graphics;
using Helion.Menus.Base;
using Helion.Menus.Base.Text;
using Helion.Resources.Archives.Collection;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Consoles;
using Helion.Window;
using Helion.Window.Input;
using Helion.ZScript.Compiler.Ast;
using System;
using System.Collections.Generic;

namespace Helion.Menus.Impl;

public class MessageMenu : Menu
{
    public readonly bool IsYesNoConfirm;
    public readonly bool ClearMenus;
    public readonly string DialogFontName;
    public readonly int DialogFontSize;
    public readonly bool UseCleanScaling;
    public int SelectedChoice;
    public bool ShowYesNoChoices => IsYesNoConfirm && UseCleanScaling;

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

        DialogFontName = ResolveDialogFont(archiveCollection, font, out DialogFontSize, out UseCleanScaling);

        int linePadding = UseCleanScaling ? 2 : (text.Count > 5 ? 4 : 8);
        int blankPadding = UseCleanScaling ? Math.Max(8, DialogFontSize / 2 + 2) : linePadding + 2;
        for (int i = 0; i < text.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(text[i]))
            {
                Components = Components.Add(new MenuPaddingComponent(blankPadding));
                continue;
            }

            string cleanLine = AcsHudState.ParseLeadingColorAndStripCodes(text[i], out _);
            Components = Components.Add(new MenuSmallTextComponent(cleanLine, font: DialogFontName, lineWrap: true, size: DialogFontSize));
            if (i != text.Count - 1)
                Components = Components.Add(new MenuPaddingComponent(linePadding));
        }

        SetToFirstActiveComponent();
    }

    public bool ConfirmChoice(bool yes)
    {
        Cleared?.Invoke(this, yes);
        return true;
    }

    public bool ShouldClear(IConsumableInput input)
    {
        if (IsYesNoConfirm)
        {
            if (ShowYesNoChoices &&
                (input.ConsumeKeyPressed(Key.Up) || input.ConsumeKeyPressed(Key.DPadUp) ||
                 input.ConsumeKeyPressed(Key.Down) || input.ConsumeKeyPressed(Key.DPadDown)))
            {
                SelectedChoice = 1 - SelectedChoice;
                SoundManager.PlayStaticSound(Constants.MenuSounds.Cursor);
                return false;
            }

            if (input.ConsumeKeyPressed(Key.Y) || input.ConsumeKeyPressed(Key.ButtonA))
            {
                Cleared?.Invoke(this, true);
                return true;
            }
            if (input.ConsumeKeyPressed(Key.N) || input.ConsumeKeyPressed(Key.ButtonB))
            {
                Cleared?.Invoke(this, false);
                return true;
            }
            if ((m_confirmWithEnter || ShowYesNoChoices) && input.ConsumeKeyPressed(Key.Enter))
            {
                Cleared?.Invoke(this, SelectedChoice == 0);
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

    public static string ResolveDialogFont(ArchiveCollection archiveCollection, string requestedFont, out int fontSize, out bool useCleanScaling)
    {
        fontSize = 8;
        useCleanScaling = false;

        if (!requestedFont.Equals(Constants.Fonts.Small, StringComparison.OrdinalIgnoreCase))
            return requestedFont;

        string messageBoxClass = archiveCollection.Definitions.MapInfoDefinition.GameDefinition.MessageBoxClass;
        if (!string.IsNullOrWhiteSpace(messageBoxClass))
        {
            string? classFont = TryExtractMessageBoxFontFromZScript(archiveCollection, messageBoxClass, out bool classUsesClean);
            if (!string.IsNullOrWhiteSpace(classFont))
            {
                var fontObj = archiveCollection.GetFont(classFont);
                if (fontObj != null)
                {
                    fontSize = fontObj.LogicalMaxHeight > 0 ? Math.Clamp(fontObj.LogicalMaxHeight, 10, 20) : 14;
                    useCleanScaling = classUsesClean;
                    return classFont;
                }
            }
        }

        return requestedFont;
    }

    public static void ResolveYesNoLabels(ArchiveCollection archiveCollection, out string yesText, out Color? yesColor, out string noText, out Color? noColor)
    {
        string rawYes = archiveCollection.Language.GetMessage("$TXT_YES");
        if (string.IsNullOrWhiteSpace(rawYes) ||
            rawYes.Equals("$TXT_YES", StringComparison.OrdinalIgnoreCase) ||
            rawYes.Equals("TXT_YES", StringComparison.OrdinalIgnoreCase))
        {
            rawYes = "Yes";
        }
        yesText = AcsHudState.ParseLeadingColorAndStripCodes(rawYes, out yesColor);
        if (string.IsNullOrWhiteSpace(yesText))
            yesText = "Yes";

        string rawNo = archiveCollection.Language.GetMessage("$TXT_NO");
        if (string.IsNullOrWhiteSpace(rawNo) ||
            rawNo.Equals("$TXT_NO", StringComparison.OrdinalIgnoreCase) ||
            rawNo.Equals("TXT_NO", StringComparison.OrdinalIgnoreCase))
        {
            rawNo = "No";
        }
        noText = AcsHudState.ParseLeadingColorAndStripCodes(rawNo, out noColor);
        if (string.IsNullOrWhiteSpace(noText))
            noText = "No";
    }

    private static string? TryExtractMessageBoxFontFromZScript(ArchiveCollection archiveCollection, string className, out bool usesClean)
    {
        usesClean = true;
        var program = archiveCollection.Definitions.ZScriptProgram;
        if (program == null)
            return null;

        var cls = program.FindClass(className);
        int guard = 0;
        while (cls != null && guard++ < 16)
        {
            var initMethod = cls.FindMethod("Init");
            if (initMethod?.AstDecl?.Body != null)
            {
                string? fontName = null;
                bool sawClean = false;
                ExtractMessageBoxInitFont(initMethod.AstDecl.Body, ref fontName, ref sawClean);
                if (!string.IsNullOrWhiteSpace(fontName))
                {
                    usesClean = sawClean || true;
                    return fontName;
                }
            }
            cls = cls.Parent;
        }

        return null;
    }

    private static void ExtractMessageBoxInitFont(ZScriptStmt stmt, ref string? fontName, ref bool sawClean)
    {
        switch (stmt)
        {
            case ZScriptBlockStmt block:
                for (int i = 0; i < block.Statements.Count; i++)
                    ExtractMessageBoxInitFont(block.Statements[i], ref fontName, ref sawClean);
                break;

            case ZScriptIfStmt ifStmt:
                // In GZDoom default (generic_ui == false), prefer the non-generic_ui branch so mods like
                // PB_MessageBox (if (generic_ui) textfont = newsmallfont; else textfont = Font.GetFont('PBSMALL');)
                // select their custom mod font.
                if (IsGenericUiCondition(ifStmt.Condition, out bool negated))
                {
                    ZScriptStmt? preferred = negated ? ifStmt.ThenBranch : ifStmt.ElseBranch;
                    if (preferred != null)
                        ExtractMessageBoxInitFont(preferred, ref fontName, ref sawClean);
                }
                else
                {
                    ExtractMessageBoxInitFont(ifStmt.ThenBranch, ref fontName, ref sawClean);
                    if (ifStmt.ElseBranch != null)
                        ExtractMessageBoxInitFont(ifStmt.ElseBranch, ref fontName, ref sawClean);
                }
                break;

            case ZScriptExprStmt exprStmt when exprStmt.Expression is BinaryExpr { Op: ZScriptBinaryOp.Assign } assign:
                string? targetName = ExtractFieldName(assign.Left);
                if (targetName == null)
                    break;
                if (targetName.Equals("destWidth", StringComparison.OrdinalIgnoreCase) ||
                    targetName.Equals("destHeight", StringComparison.OrdinalIgnoreCase))
                {
                    if (assign.Right is IdentifierExpr id && id.Name.StartsWith("Clean", StringComparison.OrdinalIgnoreCase))
                        sawClean = true;
                }
                else if (targetName.Equals("textfont", StringComparison.OrdinalIgnoreCase))
                {
                    string? extracted = ExtractGetFontCallName(assign.Right);
                    if (!string.IsNullOrWhiteSpace(extracted) &&
                        !extracted.Equals("newsmallfont", StringComparison.OrdinalIgnoreCase))
                    {
                        fontName = extracted;
                    }
                }
                break;
        }
    }

    private static bool IsGenericUiCondition(ZScriptExpr expr, out bool negated)
    {
        negated = false;
        while (expr is UnaryExpr { Op: ZScriptUnaryOp.LogicalNot } u)
        {
            negated = !negated;
            expr = u.Operand;
        }
        return expr is IdentifierExpr id && id.Name.Equals("generic_ui", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractFieldName(ZScriptExpr expr) => expr switch
    {
        IdentifierExpr id => id.Name,
        MemberAccessExpr ma => ma.MemberName,
        _ => null
    };

    private static string? ExtractGetFontCallName(ZScriptExpr expr)
    {
        if (expr is not CallExpr call || call.Arguments.Count < 1)
            return null;

        string? methodName = call.Callee switch
        {
            MemberAccessExpr ma => ma.MemberName,
            ScopeAccessExpr sa => sa.MemberName,
            IdentifierExpr id => id.Name,
            _ => null
        };
        if (methodName == null ||
            (!methodName.Equals("GetFont", StringComparison.OrdinalIgnoreCase) &&
             !methodName.Equals("FindFont", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return call.Arguments[0].Value switch
        {
            StringLiteralExpr s => s.Value,
            NameLiteralExpr n => n.Value,
            _ => null
        };
    }
}
