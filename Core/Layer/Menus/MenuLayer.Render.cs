using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Menus;
using Helion.Menus.Base;
using Helion.Menus.Base.Text;
using Helion.Menus.Impl;
using Helion.Render.Common;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Render.Common.Textures;
using Helion.Resources.Definitions.ZDoom;
using Helion.Strings;
using Helion.Util;
using Helion.Util.Configs.Extensions;
using Helion.Util.Extensions;
using Helion.World.Save;
using Helion.World.Util;
using System;
using System.Collections.Generic;
using System.Globalization;
using static Helion.Render.Common.RenderDimensions;

namespace Helion.Layer.Menus;

public partial class MenuLayer
{
    const string StaticMenuImageName = "HELION_STATIC_MENU_IMAGE";
    const int StaticMenuWidth = 200;

    private bool m_resetMouse = true;
    private bool m_initMouse = true;
    private bool m_forceCheckMouse;
    private const int ActiveMillis = 500;
    private const int SelectedOffsetX = -32;
    private const int SelectedOffsetY = 5;

    private readonly static List<StringSlice> m_lineWrapLines = [];
    private readonly static Image StaticMenuImage = new((StaticMenuWidth, MainMenu.MenuItemHeight), ImageType.Argb);

    private IMenuComponent? m_previousSelectedComponent;
    private IRenderableTextureHandle? m_saveGameTexture;
    private SaveGameSummary? m_saveGameSummary;
    private Box2I m_dialogYesBox;
    private Box2I m_dialogNoBox;

    private bool ShouldDrawActive => (m_stopwatch.ElapsedMilliseconds % ActiveMillis) <= ActiveMillis / 2;

    public void Render(IHudRenderContext hud)
    {
        if (!hud.Textures.TryGet(StaticMenuImageName, out _))
            hud.Textures.CreateOrReplaceTexture(StaticMenuImageName, Resources.ResourceNamespace.Graphics, StaticMenuImage);

        Animation.Tick();
        if (TryPeekMenu(out Menu? topMenu) && topMenu is ModOptionMenu modMenu)
        {
            hud.FillBox((0, 0, hud.Width, hud.Height), Color.Black, alpha: 0.72f);
            m_mouseMenu.Clear();
            m_mouseMenu.SetLocked(modMenu.RowLocked);
            RenderModOptionMenu(hud, modMenu);
            FinalizeMenuMouse(modMenu, hud.Height / 200f);
            if (!m_window.GrabCursor)
                m_mouseMenu.Render(hud);
            return;
        }

        DrawDarkBackground(hud, topMenu);

        PushVirtualResolution(hud);
        m_renderVirtualHudAction(hud);
        hud.PopVirtualDimension();
        if (!m_window.GrabCursor)
            m_mouseMenu.Render(hud);
    }

    private void PushVirtualResolution(IHudRenderContext hud, Menu? menu = null)
    {
        var dimension = new Dimension(320, 200);
        var aspectRatio = Constants.DoomVirtualAspectRatio;

        if (menu != null || TryPeekMenu(out menu))
        {
            if (menu.CustomListMenu != null)
            {
                dimension = ComputeCustomListMenuVirtualDimension(menu, m_window.ClientDimension, out aspectRatio, out _);
            }
            else if (menu is MessageMenu { UseCleanScaling: true } or QuitGameMenu { UseCleanScaling: true })
            {
                int minHeight = EstimateCleanDialogMinHeight(menu);
                dimension = ComputeCleanVirtualDimension(m_window.ClientDimension, minHeight, out aspectRatio);
            }
            else if (menu.CurrentComponent is MenuSaveRowComponent || menu is MessageMenu)
            {
                // Save/load menu is rendering true type fonts which look terrible using Doom's stretched aspect ratio.
                // Use a normal 4:3 ratio instead.
                dimension = new(320, 240);
                aspectRatio = dimension.Width / (float)dimension.Height;
            }
            else if (menu is MainMenu || menu is NewGamePlayerClassMenu || menu is NewGameEpisodeMenu || menu is NewGameSkillMenu)
            {
                int requiredHeight = ComputeLegacyMenuRequiredHeight(menu);
                if (requiredHeight > 200)
                {
                    int virtualWidth = (int)Math.Round(requiredHeight * (320.0 / 200.0));
                    dimension = new(virtualWidth, requiredHeight);
                }
            }
        }

        hud.PushVirtualDimension(dimension, ResolutionScale.Center, aspectRatio);
    }

    public static int ComputeLegacyMenuRequiredHeight(Menu menu)
    {
        int y = menu.CustomListMenu != null
            ? (menu.CustomListMenu.PositionY ?? 64)
            : menu.TopPixelPadding;
        int maxBottom = 0;
        for (int i = 0; i < menu.Components.Count; i++)
        {
            switch (menu.Components[i])
            {
                case MenuImageComponent img:
                    if (img.AddToOffsetY)
                    {
                        y += img.PaddingTopY;
                        y += img.OverrideY ?? (MainMenu.MenuItemHeight + img.PaddingBottomY);
                        if (y > maxBottom)
                            maxBottom = y;
                    }
                    break;
                case MenuPaddingComponent pad:
                    y += pad.PixelAmount;
                    if (y > maxBottom)
                        maxBottom = y;
                    break;
            }
        }

        return maxBottom > 0 ? maxBottom + 6 : 200;
    }

    public static Dimension ComputeCustomListMenuVirtualDimension(
        Menu menu,
        Dimension clientDimension,
        out float aspectRatio,
        out bool useCleanScaling)
    {
        var listDef = menu.CustomListMenu!;
        int rowCount = 0;
        for (int i = 0; i < menu.Components.Count; i++)
        {
            if (menu.Components[i].HasAction)
                rowCount++;
        }

        int lineSpacing = listDef.LineSpacing ?? MainMenu.MenuItemHeight;
        bool isCleanMode = !string.IsNullOrEmpty(listDef.SizeMode) &&
            (listDef.SizeMode.Equals("Clean", StringComparison.OrdinalIgnoreCase) ||
             listDef.SizeMode.Equals("CleanNoMove", StringComparison.OrdinalIgnoreCase));

        if (listDef.VirtualWidth is > 0 and int explicitW && listDef.VirtualHeight is > 0 and int explicitH)
        {
            useCleanScaling = false;
            int startY = listDef.PositionY ?? 72;
            int requiredH = Math.Max(explicitH, startY + rowCount * lineSpacing + 8);
            int width = requiredH > explicitH
                ? (int)Math.Round(requiredH * (explicitW / (double)explicitH))
                : explicitW;
            aspectRatio = (explicitW == 320 && explicitH == 200)
                ? Constants.DoomVirtualAspectRatio
                : width / (float)requiredH;
            return new Dimension(width, requiredH);
        }

        if (isCleanMode)
        {
            // Match GZDoom V_UpdateModeSize CleanXfac/CleanYfac scaling for explicit "Size Clean" menus
            // (e.g. Project Brutality's MainMenu with M_DOOMPB StaticPatch 160, -2 + Position 85, 66).
            useCleanScaling = true;
            int minNeeded = 76 + rowCount * Math.Max(lineSpacing, 17) + 20;
            return ComputeCleanVirtualDimension(clientDimension, minNeeded, out aspectRatio);
        }

        // Default GZDoom ListMenu ("Size OptClean" / omitted Size, e.g. Doom EXP and Brutal Doom v21):
        // classic 320x200 virtual space with Doom 4:3 aspect ratio, expanding only when rows overflow 200.
        useCleanScaling = false;
        int defaultStartY = listDef.PositionY ?? 72;
        int requiredHeight = Math.Max(200, defaultStartY + rowCount * lineSpacing + 8);
        int virtualWidth = requiredHeight > 200
            ? (int)Math.Round(requiredHeight * (320.0 / 200.0))
            : 320;
        aspectRatio = Constants.DoomVirtualAspectRatio;
        return new Dimension(virtualWidth, requiredHeight);
    }

    public static Dimension ComputeCleanVirtualDimension(Dimension clientDimension, int minHeight, out float aspectRatio)
    {
        int clientW = Math.Max(320, clientDimension.Width);
        int clientH = Math.Max(200, clientDimension.Height);
        int cleanFac = Math.Max(Math.Min(clientW / 400, clientH / 240), 1);
        if (cleanFac >= 4)
            cleanFac--;
        int cleanW = Math.Max(320, clientW / cleanFac);
        int cleanH = Math.Max(200, clientH / cleanFac);
        if (minHeight > cleanH)
        {
            cleanH = minHeight;
            cleanW = (int)Math.Round(cleanH * (clientW / (double)clientH));
        }
        aspectRatio = cleanW / (float)cleanH;
        return new Dimension(cleanW, cleanH);
    }

    private static int EstimateCleanDialogMinHeight(Menu menu)
    {
        int fontSize = menu is MessageMenu mm ? mm.DialogFontSize : (menu is QuitGameMenu qm ? qm.DialogFontSize : 14);
        bool showYesNo = menu is MessageMenu { ShowYesNoChoices: true } or QuitGameMenu { ShowYesNoChoices: true };
        int total = 24;
        for (int i = 0; i < menu.Components.Count; i++)
        {
            if (menu.Components[i] is MenuPaddingComponent pad)
                total += pad.PixelAmount;
            else if (menu.Components[i] is MenuTextComponent text)
            {
                int estLines = Math.Max(1, (int)Math.Ceiling(text.Text.Length / 36.0));
                total += estLines * fontSize;
            }
        }
        if (showYesNo)
            total += fontSize * 3 + 12;
        return total;
    }

    public static int FitLegacyMenuTextSize(
        IHudRenderContext hud,
        string text,
        string font,
        int defaultFontSize,
        int minFontSize,
        int maxWidth,
        out string displayText,
        out Dimension measured)
    {
        int fontSize = defaultFontSize;
        measured = hud.MeasureText(text, font, fontSize);
        if (measured.Width <= maxWidth)
        {
            displayText = text;
            return fontSize;
        }

        fontSize = Math.Max(minFontSize, (int)Math.Floor(defaultFontSize * (maxWidth / (double)measured.Width)));
        measured = hud.MeasureText(text, font, fontSize);
        while (fontSize > minFontSize && measured.Width > maxWidth)
        {
            fontSize--;
            measured = hud.MeasureText(text, font, fontSize);
        }

        if (measured.Width > maxWidth)
        {
            displayText = hud.GetEllipsesText(text, font, fontSize, maxWidth);
            measured = hud.MeasureText(displayText, font, fontSize);
        }
        else
        {
            displayText = text;
        }

        return fontSize;
    }

    private static void DrawDarkBackground(IHudRenderContext hud, Menu? menu = null)
    {
        float alpha = menu switch
        {
            MessageMenu => 0.78f,
            QuitGameMenu { UseCleanScaling: true } => 0.70f,
            SaveMenu => 0.58f,
            _ => 0.48f
        };
        hud.FillBox((0, 0, hud.Width, hud.Height), Color.Black, alpha: alpha);
    }

    private void RenderVirtualHud(IHudRenderContext hud)
    {
        if (!TryPeekMenu(out var menu))
            return;

        if (menu is MessageMenu && m_menus.Count > 1)
        {
            hud.PopVirtualDimension();
            PushVirtualResolution(hud, m_menus[^2]);
            RenderMenu(hud, m_menus[^2], checkMouse: false);
            hud.PopVirtualDimension();
            DrawDarkBackground(hud, menu);
            PushVirtualResolution(hud, menu);
        }

        RenderMenu(hud, menu, checkMouse: true);
        hud.PopOffset();
    }

    private void RenderMenu(IHudRenderContext hud, Menu menu, bool checkMouse)
    {
        if (menu.CustomListMenu != null)
        {
            RenderCustomListMenu(hud, menu, menu.CustomListMenu, checkMouse);
            return;
        }

        m_mouseMenu.Clear();
        m_mouseMenu.SetLocked(menu.RowLocked);
        m_dialogYesBox = default;
        m_dialogNoBox = default;

        var saveMenu = menu.CurrentComponent is MenuSaveRowComponent;
        var offsetY = menu.TopPixelPadding;
        bool isCleanDialog = menu is MessageMenu { UseCleanScaling: true } or QuitGameMenu { UseCleanScaling: true };
        bool showYesNoChoices = menu is MessageMenu { ShowYesNoChoices: true } or QuitGameMenu { ShowYesNoChoices: true };
        if (menu is MessageMenu || menu is QuitGameMenu)
        {
            int messageHeight = ComputeDialogTotalHeight(hud, menu, showYesNoChoices);
            if (isCleanDialog)
                offsetY = Math.Max(10, (hud.Dimension.Height - messageHeight) / 2);
            else if (offsetY + messageHeight > hud.Dimension.Height - 12)
                offsetY = Math.Max(12, (hud.Dimension.Height - messageHeight) / 2);
        }
        var detailsEnabled = m_config.Game.ExtendedSaveGameInfo;
        var firstRow = true;
        var isLegacyMenu = menu is MainMenu || menu is NewGamePlayerClassMenu || menu is NewGameEpisodeMenu || menu is NewGameSkillMenu;
        var legacyBaseOffsetX = isLegacyMenu && hud.Dimension.Width > 320
            ? (hud.Dimension.Width - 320) / 2
            : 0;

        var scaleWidth = m_window.ClientDimension.Width / (float)hud.Dimension.Width;
        var scaleHeight = m_window.ClientDimension.Height / (float)hud.Dimension.Height;

        if (saveMenu)
            DrawSaveMenuBox(hud, detailsEnabled);

        for (int i = 0; i < menu.Components.Count; i++)
        {
            var component = menu.Components[i];
            bool isSelected = ReferenceEquals(menu.CurrentComponent, component);
            bool wasSelected = ReferenceEquals(menu.CurrentComponent, m_previousSelectedComponent);

            Box2I drawArea = default;
            switch (component)
            {
                case MenuImageComponent imageComponent:
                    DrawImage(hud, imageComponent, isSelected, ref offsetY, imageComponent.UpscaleWithText ? m_config.Hud.FontUpscalingFactor : 1, isLegacyMenu, legacyBaseOffsetX, out drawArea);
                    break;
                case MenuPaddingComponent paddingComponent:
                    offsetY += paddingComponent.PixelAmount;
                    break;
                case MenuSmallTextComponent smallTextComponent:
                    DrawText(hud, smallTextComponent, ref offsetY);
                    break;
                case MenuLargeTextComponent largeTextComponent:
                    DrawText(hud, largeTextComponent, ref offsetY);
                    break;
                case MenuSaveRowComponent saveRowComponent:
                    if (firstRow)
                    {
                        offsetY++;
                        firstRow = false;
                    }
                    hud.PushOffset(GetSaveMenuOffset(hud));
                    DrawSaveRow(hud, (SaveMenu)menu, saveRowComponent, isSelected, wasSelected, ref offsetY, detailsEnabled, out drawArea);
                    break;
                default:
                    throw new Exception($"Unexpected menu component type for drawing: {component.GetType().FullName}");
            }

            if (component.HasAction && drawArea.Max.X != 0)
            {
                var scaleDrawArea = new Box2I(((int)(drawArea.Min.X * scaleWidth), (int)(drawArea.Min.Y * scaleHeight)),
                    ((int)(drawArea.Max.X * scaleWidth), (int)(drawArea.Max.Y * scaleHeight)));
                m_mouseMenu.Add(scaleDrawArea, i);
            }

            if (isSelected)
                m_previousSelectedComponent = menu.CurrentComponent;
        }

        if (showYesNoChoices)
            RenderDialogYesNoChoices(hud, menu, ref offsetY);

        if (saveMenu && m_saveGameSummary != null)
            RenderSaveGameDetails(hud);

        if (checkMouse)
            FinalizeMenuMouse(menu, scaleHeight);
    }

    private void RenderDialogYesNoChoices(IHudRenderContext hud, Menu menu, ref int offsetY)
    {
        string fontName = menu is MessageMenu mm ? mm.DialogFontName : ((QuitGameMenu)menu).DialogFontName;
        int fontSize = menu is MessageMenu mm2 ? mm2.DialogFontSize : ((QuitGameMenu)menu).DialogFontSize;
        int selectedChoice = menu is MessageMenu mm3 ? mm3.SelectedChoice : ((QuitGameMenu)menu).SelectedChoice;

        MessageMenu.ResolveYesNoLabels(m_archiveCollection, out string yesText, out Color? yesInlineColor, out string noText, out Color? noInlineColor);
        var gameDef = m_archiveCollection.Definitions.MapInfoDefinition.GameDefinition;
        Color selectionColor = MenuDefDefinition.ResolveColor(gameDef.MenuFontColorSelection, new Color(64, 238, 248));
        Color labelColor = MenuDefDefinition.ResolveColor(gameDef.MenuFontColorLabel, new Color(224, 28, 24));

        int lineHeight = Math.Max(fontSize, hud.MeasureText("0", fontName, fontSize).Height);
        offsetY += lineHeight;

        int choiceX = hud.Dimension.Width / 2;
        int yesY = offsetY;
        int noY = yesY + lineHeight + 2;

        Color yesColor = yesInlineColor ?? (selectedChoice == 0 ? selectionColor : labelColor);
        Color noColor = noInlineColor ?? (selectedChoice == 1 ? selectionColor : labelColor);

        hud.Text(yesText, fontName, fontSize, (choiceX, yesY), out Dimension yesArea, both: Align.TopLeft, color: yesColor);
        hud.Text(noText, fontName, fontSize, (choiceX, noY), out Dimension noArea, both: Align.TopLeft, color: noColor);

        // Draw GZDoom-style blinking selector arrow to the left of the selected choice
        if (ShouldDrawActive)
        {
            int arrowY = selectedChoice == 0 ? yesY : noY;
            var arrowDim = hud.MeasureText(">", fontName, fontSize);
            int arrowX = choiceX - Math.Max(6, arrowDim.Width + 4);
            hud.Text(">", fontName, fontSize, (arrowX, arrowY), color: selectionColor, both: Align.TopLeft);
        }

        // Record window-space hitboxes for mouse hover/click
        float scaleX = m_window.ClientDimension.Width / (float)Math.Max(1, hud.Dimension.Width);
        float scaleY = m_window.ClientDimension.Height / (float)Math.Max(1, hud.Dimension.Height);
        int hitLeft = Math.Max(0, choiceX - 16);
        int hitRightYes = choiceX + Math.Max(40, yesArea.Width + 12);
        int hitRightNo = choiceX + Math.Max(40, noArea.Width + 12);
        m_dialogYesBox = new Box2I(((int)(hitLeft * scaleX), (int)(yesY * scaleY)), ((int)(hitRightYes * scaleX), (int)((yesY + lineHeight) * scaleY)));
        m_dialogNoBox = new Box2I(((int)(hitLeft * scaleX), (int)(noY * scaleY)), ((int)(hitRightNo * scaleX), (int)((noY + lineHeight) * scaleY)));

        offsetY = noY + lineHeight;
    }

    private void RenderCustomListMenu(IHudRenderContext hud, Menu menu, MenuDefListMenu listDef, bool checkMouse)
    {
        m_mouseMenu.Clear();
        m_mouseMenu.SetLocked(menu.RowLocked);

        ComputeCustomListMenuVirtualDimension(menu, m_window.ClientDimension, out float targetAspect, out bool useCleanScaling);
        int centerX = hud.Dimension.Width / 2;
        int centerY = hud.Dimension.Height / 2;
        int baseVirtW = listDef.VirtualWidth is > 0 and int vw ? vw : 320;
        int baseOffsetX = useCleanScaling ? 0 : (hud.Dimension.Width - baseVirtW) / 2;

        // Compute centered virtual viewport rectangle in window pixels for accurate widescreen mouse hit testing
        int clientW = m_window.ClientDimension.Width;
        int clientH = m_window.ClientDimension.Height;
        float clientAspect = clientW / (float)Math.Max(1, clientH);
        float viewW, viewH, viewX, viewY;
        if (clientAspect > targetAspect)
        {
            viewH = clientH;
            viewW = clientH * targetAspect;
            viewX = (clientW - viewW) * 0.5f;
            viewY = 0f;
        }
        else
        {
            viewW = clientW;
            viewH = clientW / targetAspect;
            viewX = 0f;
            viewY = (clientH - viewH) * 0.5f;
        }
        float scaleX = viewW / hud.Dimension.Width;
        float scaleY = viewH / hud.Dimension.Height;

        string fontName = ResolveCustomListMenuFont(listDef.FontName);
        var fontObj = m_archiveCollection.GetFont(fontName);
        int fontSize = fontObj != null && fontObj.LogicalMaxHeight > 0
            ? Math.Clamp(fontObj.LogicalMaxHeight, 12, 24)
            : 16;
        int lineSpacing = listDef.LineSpacing ?? Math.Max(MainMenu.MenuItemHeight, fontSize - 2);
        Color normalColor = MenuDefDefinition.ResolveColor(listDef.NormalColorName, new Color(224, 28, 24));
        Color selectedColor = MenuDefDefinition.ResolveColor(listDef.SelectedColorName, Color.White);

        // Draw static patches (e.g. StaticPatch 94, 2, "M_DOOM" or StaticPatch 160, -2, "M_DOOMPB", 1)
        int maxStaticPatchBottom = 0;
        for (int i = 0; i < listDef.StaticPatches.Count; i++)
        {
            var sp = listDef.StaticPatches[i];
            string resolvedPatch = ResolveAnimatedGraphic(sp.Patch);
            if (!hud.Textures.TryGet(resolvedPatch, out var patchHandle))
                continue;

            int drawW = patchHandle.LogicalDimension.Width > 0 ? patchHandle.LogicalDimension.Width : patchHandle.Dimension.Width;
            int drawH = patchHandle.LogicalDimension.Height > 0 ? patchHandle.LogicalDimension.Height : patchHandle.Dimension.Height;
            int px = useCleanScaling ? centerX + (sp.X - 160) : baseOffsetX + sp.X;
            if (sp.Centered)
                px -= drawW / 2;
            int py = useCleanScaling
                ? (sp.Y < 0 ? Math.Abs(sp.Y) : centerY + (sp.Y - 100))
                : Math.Abs(sp.Y);
            hud.Image(resolvedPatch, (px, py), both: Align.TopLeft);
            if (py + drawH > maxStaticPatchBottom)
                maxStaticPatchBottom = py + drawH;
        }

        int selectableCount = 0;
        for (int i = 0; i < menu.Components.Count; i++)
        {
            if (menu.Components[i].HasAction)
                selectableCount++;
        }

        int baseX = useCleanScaling
            ? centerX + ((listDef.PositionX ?? 85) - 160)
            : baseOffsetX + (listDef.PositionX ?? 97);
        int totalItemsHeight = selectableCount * lineSpacing;
        int rawStartY = useCleanScaling
            ? centerY + ((listDef.PositionY ?? 66) - 100)
            : (listDef.PositionY ?? 72);
        int minStartY = listDef.StaticTexts.Count > 0 ? 36 : 16;
        int maxStartY = Math.Max(minStartY, hud.Dimension.Height - totalItemsHeight - 8);
        int startY = Math.Clamp(rawStartY, minStartY, maxStartY);

        // Draw static texts (e.g. StaticTextCentered 160, 15, "Select Difficulty")
        for (int i = 0; i < listDef.StaticTexts.Count; i++)
        {
            var st = listDef.StaticTexts[i];
            string rawText = st.Text.StartsWith('$') ? m_archiveCollection.Language.GetMessage(st.Text) : st.Text;
            string label = ModOptionMenu.SanitizeMenuLabel(rawText);
            if (string.IsNullOrWhiteSpace(label))
                continue;

            Color textColor = MenuDefDefinition.ResolveColor(st.ColorName, normalColor);
            int maxTitleW = Math.Max(100, hud.Dimension.Width - 32);
            int titleSize = FitLegacyMenuTextSize(hud, label, fontName, fontSize, 10, maxTitleW, out string displayTitle, out Dimension measured);
            int tx = useCleanScaling ? centerX + (st.X - 160) : baseOffsetX + st.X;
            if (st.Centered)
                tx -= measured.Width / 2;
            int ty;
            if (useCleanScaling)
            {
                int relOffset = Math.Max(26, (listDef.PositionY ?? 50) - st.Y);
                ty = Math.Max(12, startY - relOffset);
            }
            else
            {
                ty = Math.Clamp(Math.Abs(st.Y), 4, Math.Max(4, startY - measured.Height - 4));
            }
            hud.Text(displayTitle, fontName, titleSize, (tx, ty), color: textColor, both: Align.TopLeft);
        }

        int y = startY;
        const int RightMargin = 16;
        int maxRowWidth = Math.Max(120, hud.Dimension.Width - baseX - RightMargin);

        for (int i = 0; i < menu.Components.Count; i++)
        {
            if (menu.Components[i] is not MenuImageComponent img || img.Action == null)
                continue;

            bool isSelected = ReferenceEquals(menu.CurrentComponent, img);
            int rowWidth = 140;

            if (!string.IsNullOrEmpty(img.ImageName) &&
                hud.Textures.TryGet(ResolveAnimatedGraphic(img.ImageName), out var itemHandle))
            {
                string itemTex = ResolveAnimatedGraphic(img.ImageName);
                var offset = TranslateDoomOffset(itemHandle.Offset);
                hud.Image(itemTex, (baseX + offset.X, y + offset.Y), both: Align.TopLeft);
                rowWidth = itemHandle.LogicalDimension.Width > 0 ? itemHandle.LogicalDimension.Width : itemHandle.Dimension.Width;
            }
            else if (!string.IsNullOrEmpty(img.Title))
            {
                int rowFontSize = FitLegacyMenuTextSize(hud, img.Title, fontName, fontSize, 10, maxRowWidth, out string displayText, out Dimension measured);
                Color itemColor = isSelected ? selectedColor : (img.TextColor ?? normalColor);
                int textY = y + Math.Max(0, (lineSpacing - measured.Height) / 2);
                hud.Text(displayText, fontName, rowFontSize, (baseX, textY), color: itemColor, both: Align.TopLeft);
                rowWidth = measured.Width;
            }

            if (isSelected)
            {
                string selectorBase = listDef.SelectorPatch ?? (ShouldDrawActive ? img.ActiveImage : img.InactiveImage) ?? "M_SKULL1";
                string selectorTex = ResolveAnimatedGraphic(selectorBase);
                if (hud.Textures.TryGet(selectorTex, out var selHandle))
                {
                    Vec2I selOffset = TranslateDoomOffset(selHandle.Offset);
                    Vec2I selPos = selOffset + (baseX + listDef.SelectorOffsetX, y + listDef.SelectorOffsetY);
                    hud.Image(selectorTex, selPos, both: Align.TopLeft);
                }
                m_previousSelectedComponent = img;
            }

            int hitRight = Math.Min(hud.Dimension.Width - RightMargin, baseX + Math.Max(140, rowWidth));
            var hitBox = new Box2I(
                ((int)(viewX + baseX * scaleX), (int)(viewY + y * scaleY)),
                ((int)(viewX + hitRight * scaleX), (int)(viewY + (y + lineSpacing) * scaleY)));
            m_mouseMenu.Add(hitBox, i);

            y += lineSpacing;
        }

        if (checkMouse)
            FinalizeMenuMouse(menu, scaleY);
    }

    private string ResolveCustomListMenuFont(string? fontName)
    {
        if (!string.IsNullOrWhiteSpace(fontName) && m_archiveCollection.GetFont(fontName) != null)
            return fontName;
        return Constants.Fonts.Small;
    }

    private string ResolveAnimatedGraphic(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;
        return m_archiveCollection.Animdefs.ResolveAnimatedGraphicFrame(name, m_stopwatch.Elapsed.TotalSeconds);
    }

    private void FinalizeMenuMouse(Menu menu, float scaleHeight)
    {
        if (m_resetMouse)
        {
            m_window.SetGrabCursor(false);
            m_resetMouse = false;
        }

        if (m_initMouse)
        {
            m_initMouse = false;
            m_mouseMenu.SetMousePosition((m_window.ClientDimension.Width / 2, (int)(16 * scaleHeight)));
        }

        if (menu is not ModOptionMenu { IsCapturingKey: true } &&
            (m_forceCheckMouse || m_mouseMenu.MousePositionChanged()) &&
            m_mouseMenu.GetSelectedIndex(out var selectedIndex))
        {
            menu.SetComponentIndex(selectedIndex);
            m_forceCheckMouse = false;
        }
    }

    private void RenderModOptionMenu(IHudRenderContext hud, ModOptionMenu menu)
    {
        const string MenuFont = Constants.Fonts.Options;

        int screenW = Math.Max(320, hud.Width);
        int screenH = Math.Max(200, hud.Height);

        int outerMarginX = Math.Max(16, screenW / 24);
        int outerMarginY = Math.Max(16, screenH / 28);
        int maxPanelWidth = Math.Min(screenW - outerMarginX * 2, Math.Max(720, (int)(screenH * 1.48)));
        int minPanelWidth = Math.Min(maxPanelWidth, Math.Max(480, (int)(screenW * 0.48)));
        int maxPanelHeight = Math.Max(180, screenH - outerMarginY * 2);

        int rowFontSize = Math.Clamp(
            m_config.Window.GetMenuMediumFontSize(),
            Math.Max(14, screenH / 52),
            Math.Max(18, screenH / 40));

        int padX = Math.Max(16, rowFontSize);
        int accentBarW = Math.Max(3, rowFontSize / 9);
        int chevronPadLeft = Math.Max(8, rowFontSize / 3);
        int chevronGapAfter = Math.Max(10, rowFontSize / 2);
        int colGap = Math.Max(28, rowFontSize * 2);
        int scrollBarTrackW = Math.Max(8, rowFontSize / 4);
        int scrollBarMargin = Math.Max(10, rowFontSize / 3);
        int maxInnerWidth = Math.Max(200, maxPanelWidth - padX * 2 - scrollBarTrackW - scrollBarMargin);

        // Measure the widest row so we can auto-fit font size and never chop off upgrade names or prices.
        int chevronGlyphW = hud.MeasureText(">", MenuFont, rowFontSize).Width;
        int chevronWidth = accentBarW + chevronPadLeft + chevronGlyphW + chevronGapAfter;
        int maxContentWidth = MeasureMaxModMenuContentWidth(hud, menu, MenuFont, rowFontSize, chevronWidth, colGap);
        if (maxContentWidth > maxInnerWidth && rowFontSize > 12)
        {
            double shrink = maxInnerWidth / (double)maxContentWidth;
            rowFontSize = Math.Max(12, (int)Math.Floor(rowFontSize * shrink));
            padX = Math.Max(14, rowFontSize);
            accentBarW = Math.Max(3, rowFontSize / 9);
            chevronPadLeft = Math.Max(6, rowFontSize / 3);
            chevronGapAfter = Math.Max(8, rowFontSize / 2);
            colGap = Math.Max(20, (int)(rowFontSize * 1.6));
            chevronGlyphW = hud.MeasureText(">", MenuFont, rowFontSize).Width;
            chevronWidth = accentBarW + chevronPadLeft + chevronGlyphW + chevronGapAfter;
            maxInnerWidth = Math.Max(200, maxPanelWidth - padX * 2 - scrollBarTrackW - scrollBarMargin);
            maxContentWidth = MeasureMaxModMenuContentWidth(hud, menu, MenuFont, rowFontSize, chevronWidth, colGap);
        }

        int titleFontSize = Math.Clamp((int)Math.Round(rowFontSize * 1.28), rowFontSize + 3, Math.Max(22, screenH / 30));
        int titleMeasuredWidth = hud.MeasureText(menu.MenuTitle, MenuFont, titleFontSize).Width;
        if (titleMeasuredWidth > maxInnerWidth && titleFontSize > rowFontSize)
        {
            titleFontSize = Math.Max(rowFontSize, (int)Math.Floor(titleFontSize * (maxInnerWidth / (double)titleMeasuredWidth)));
            titleMeasuredWidth = hud.MeasureText(menu.MenuTitle, MenuFont, titleFontSize).Width;
        }

        string? resourceSummary = menu.GetFormattedResourceSummary();
        int metaFontSize = Math.Max(12, (int)Math.Round(rowFontSize * 0.85));
        int resourceWidth = resourceSummary != null ? hud.MeasureText(resourceSummary, MenuFont, metaFontSize).Width : 0;
        if (resourceWidth > maxInnerWidth && metaFontSize > 10)
        {
            metaFontSize = Math.Max(10, (int)Math.Floor(metaFontSize * (maxInnerWidth / (double)resourceWidth)));
            resourceWidth = hud.MeasureText(resourceSummary!, MenuFont, metaFontSize).Width;
        }

        int desiredInnerWidth = Math.Max(maxContentWidth, Math.Max(titleMeasuredWidth, resourceWidth));
        int panelWidth = Math.Clamp(desiredInnerWidth + padX * 2 + scrollBarTrackW + scrollBarMargin, minPanelWidth, maxPanelWidth);

        int rowTextHeight = Math.Max(rowFontSize, hud.MeasureText("Ag", MenuFont, rowFontSize).Height);
        int rowHeight = Math.Max(rowTextHeight + 8, (int)Math.Round(rowTextHeight * 1.44));
        int spacerHeight = Math.Max(6, rowHeight / 2);

        int titleTextHeight = Math.Max(titleFontSize, hud.MeasureText("Ag", MenuFont, titleFontSize).Height);
        int headerPadTop = Math.Max(14, rowFontSize / 2);
        int headerPadBottom = Math.Max(10, rowFontSize / 3);
        int headerHeight = headerPadTop + titleTextHeight + headerPadBottom;

        int resourceBarHeight = 0;
        if (resourceSummary != null)
        {
            int metaTextHeight = Math.Max(metaFontSize, hud.MeasureText("Ag", MenuFont, metaFontSize).Height);
            resourceBarHeight = metaTextHeight + Math.Max(14, metaFontSize / 2);
        }

        int hintFontSize = Math.Max(12, (int)Math.Round(rowFontSize * 0.72));
        int hintTextHeight = Math.Max(hintFontSize, hud.MeasureText("Ag", MenuFont, hintFontSize).Height);
        int footerHeight = hintTextHeight + Math.Max(16, hintFontSize / 2);

        int listPadY = Math.Max(10, rowFontSize / 3);
        int chromeHeight = headerHeight + resourceBarHeight + footerHeight + listPadY * 2;
        int maxListHeight = Math.Max(rowHeight, maxPanelHeight - chromeHeight);

        int totalRowsHeight = 0;
        for (int i = 0; i < menu.Components.Count; i++)
            totalRowsHeight += GetModRowHeight(menu.Components[i], rowHeight, spacerHeight);

        int listHeight = Math.Min(totalRowsHeight, maxListHeight);
        int panelHeight = Math.Min(maxPanelHeight, chromeHeight + listHeight);
        int panelX = (screenW - panelWidth) / 2;
        int panelY = (screenH - panelHeight) / 2;

        // Draw Doom EXP themed dark obsidian panel with crimson top accent bar (matches GAMEINFO/ZMAPINFO palette)
        hud.FillBox((panelX, panelY, panelX + panelWidth, panelY + panelHeight), new Color(14, 14, 16), alpha: 0.94f);
        hud.BorderBox(new HudBox((panelX, panelY), (panelX + panelWidth, panelY + panelHeight)), new Color(96, 88, 88), 2);
        int accentH = Math.Max(3, rowFontSize / 10);
        hud.FillBox((panelX + 2, panelY + 2, panelX + panelWidth - 2, panelY + 2 + accentH), new Color(185, 32, 32), alpha: 0.96f);

        // Title (ZMAPINFO: menufontcolor_title = "Red")
        Color titleColor = new Color(230, 58, 50);
        string titleText = hud.GetEllipsesText(menu.MenuTitle, MenuFont, titleFontSize, panelWidth - padX * 2);
        int titleW = hud.MeasureText(titleText, MenuFont, titleFontSize).Width;
        hud.Text(titleText, MenuFont, titleFontSize, (panelX + (panelWidth - titleW) / 2, panelY + headerPadTop), color: titleColor, both: Align.TopLeft);

        int curY = panelY + headerHeight;
        hud.FillBox((panelX + padX, curY, panelX + panelWidth - padX, curY + 1), new Color(84, 76, 76), alpha: 0.78f);

        // Live Doom EXP resource bar (strictly Doom EXP White/Gold/Green palette — no off-theme colors)
        if (resourceSummary != null && menu.TryGetPlayerResources(out int xp, out int powerNodes, out int keys, out int extraLives))
        {
            hud.FillBox((panelX + 2, curY + 1, panelX + panelWidth - 2, curY + resourceBarHeight), new Color(22, 20, 22), alpha: 0.96f);
            RenderModMenuResourceBar(hud, MenuFont, metaFontSize, panelX + padX, curY + 1, panelWidth - padX * 2, resourceBarHeight - 1, xp, powerNodes, keys, extraLives);
            curY += resourceBarHeight;
            hud.FillBox((panelX + padX, curY, panelX + panelWidth - padX, curY + 1), new Color(84, 76, 76), alpha: 0.78f);
        }

        int listTop = curY + listPadY;
        int listBottom = panelY + panelHeight - footerHeight - listPadY;
        int visibleHeight = Math.Max(rowHeight, listBottom - listTop);

        // Synchronize scroll window with the actual number of full rows that fit in this viewport
        int estimatedVisibleRows = Math.Max(1, visibleHeight / rowHeight);
        menu.VisibleRowCount = estimatedVisibleRows;
        menu.EnsureSelectedVisible();

        int start = menu.ScrollOffset;
        int contentLeft = panelX + padX;
        int contentRight = panelX + panelWidth - padX - (totalRowsHeight > visibleHeight ? scrollBarTrackW + scrollBarMargin : 0);
        int labelLeft = contentLeft + chevronWidth;
        int y = listTop;
        int renderedCount = 0;
        int zebraIndex = 0;

        for (int i = start; i < menu.Components.Count; i++)
        {
            if (menu.Components[i] is not MenuModRowComponent row)
                continue;

            int itemH = GetModRowHeight(row, rowHeight, spacerHeight);
            if (y + itemH > listBottom + 1 && renderedCount > 0)
                break;

            renderedCount++;

            if (row.IsSpacer)
            {
                y += itemH;
                continue;
            }

            if (row.IsDivider)
            {
                int lineY = y + itemH / 2;
                hud.FillBox((labelLeft, lineY, contentRight, lineY + 1), new Color(96, 86, 86), alpha: 0.75f);
                y += itemH;
                continue;
            }

            bool isSelected = ReferenceEquals(menu.CurrentComponent, row);
            bool? canAfford = row.HasParsedCost ? menu.CanAfford(row) : null;
            int textY = y + (itemH - rowTextHeight) / 2;

            if (isSelected)
            {
                hud.FillBox((contentLeft, y, contentRight, y + itemH - 2), new Color(153, 24, 24), alpha: 0.80f);
                hud.FillBox((contentLeft, y, contentLeft + accentBarW, y + itemH - 2), new Color(240, 198, 76), alpha: 0.98f);
                hud.Text(">", MenuFont, rowFontSize, (contentLeft + accentBarW + chevronPadLeft, textY), color: new Color(245, 210, 88), both: Align.TopLeft);
            }
            else if (row.Action != null)
            {
                if ((zebraIndex & 1) == 1)
                    hud.FillBox((contentLeft, y, contentRight, y + itemH - 2), Color.White, alpha: 0.035f);
                zebraIndex++;
            }

            // Right column: Cost badge, Option/Slider/Control value, or Submenu arrow
            string? rightText = null;
            Color rightColor = new Color(240, 198, 76);

            if (row.CostBadge != null)
            {
                rightText = row.CostBadge;
                if (row.IsSellItem)
                {
                    // Doom EXP terminal green (\cd / BYSCC) for available sell trades; Doom red when unavailable
                    rightColor = canAfford == false
                        ? (isSelected ? new Color(255, 180, 165) : new Color(224, 88, 78))
                        : new Color(118, 214, 108);
                }
                else
                {
                    // Doom EXP Gold (\cf / menufontcolor_value) when affordable; Doom Red when insufficient resources
                    rightColor = canAfford == false
                        ? (isSelected ? new Color(255, 180, 165) : new Color(224, 88, 78))
                        : new Color(240, 198, 76);
                }
            }
            else if (row.ValueProvider != null)
            {
                rightText = row.ValueProvider();
                rightColor = row.IsControl && menu.IsCapturingKey && isSelected
                    ? new Color(255, 224, 110)
                    : rightText.Equals("None", StringComparison.OrdinalIgnoreCase) || rightText.Equals("Off", StringComparison.OrdinalIgnoreCase)
                        ? new Color(172, 168, 164)
                        : new Color(240, 198, 76);
            }
            else if (row.IsSubmenu)
            {
                rightText = ">";
                rightColor = isSelected ? new Color(245, 210, 88) : new Color(178, 174, 170);
            }

            int rightPad = Math.Max(10, rowFontSize / 3);
            int rightTextWidth = 0;
            if (!string.IsNullOrEmpty(rightText))
            {
                rightTextWidth = hud.MeasureText(rightText, MenuFont, rowFontSize).Width;
                int rightX = Math.Max(labelLeft + colGap, contentRight - rightPad - rightTextWidth);
                hud.Text(rightText, MenuFont, rowFontSize, (rightX, textY), color: rightColor, both: Align.TopLeft);
            }

            // Left column: Primary label (never truncated unless screen is extremely narrow)
            int drawLabelX = row.IsHeader ? contentLeft + accentBarW + chevronPadLeft : labelLeft;
            int maxLabelWidth = rightTextWidth > 0
                ? Math.Max(80, (contentRight - rightPad - rightTextWidth) - drawLabelX - colGap)
                : Math.Max(80, contentRight - rightPad - drawLabelX);

            Color labelColor;
            if (isSelected)
                labelColor = new Color(255, 234, 140);
            else if (row.IsSectionHeader)
                labelColor = new Color(228, 66, 56);
            else if (row.IsHeader)
                labelColor = new Color(196, 192, 188);
            else if (canAfford == false)
                labelColor = new Color(198, 194, 190);
            else
                labelColor = Color.White;

            string displayLabel = hud.GetEllipsesText(row.DisplayLabel, MenuFont, rowFontSize, maxLabelWidth);
            hud.Text(displayLabel, MenuFont, rowFontSize, (drawLabelX, textY), color: labelColor, both: Align.TopLeft);

            if (row.IsSectionHeader)
            {
                int underY = y + itemH - 3;
                hud.FillBox((drawLabelX, underY, contentRight - rightPad, underY + 1), new Color(210, 52, 46), alpha: 0.45f);
            }

            if (row.Action != null)
            {
                var rowBox = new Box2I((contentLeft, y), (contentRight, y + itemH - 2));
                m_mouseMenu.Add(rowBox, i);
            }

            if (isSelected)
                m_previousSelectedComponent = row;

            y += itemH;
        }

        // Scrollbar when list overflows viewport
        bool needsScroll = start > 0 || start + renderedCount < menu.Components.Count;
        if (needsScroll && menu.Components.Count > 0)
        {
            int trackX = panelX + panelWidth - padX - scrollBarTrackW;
            int trackY = listTop;
            int trackH = Math.Max(20, listBottom - listTop);
            hud.FillBox((trackX, trackY, trackX + scrollBarTrackW, trackY + trackH), new Color(36, 34, 36), alpha: 0.9f);

            int visibleForBar = Math.Max(1, renderedCount);
            int thumbH = Math.Clamp((int)Math.Round(trackH * (visibleForBar / (double)menu.Components.Count)), Math.Max(18, rowHeight / 2), trackH);
            int maxScroll = Math.Max(1, menu.Components.Count - visibleForBar);
            double ratio = Math.Clamp(start / (double)maxScroll, 0.0, 1.0);
            int thumbY = trackY + (int)Math.Round((trackH - thumbH) * ratio);
            hud.FillBox((trackX, thumbY, trackX + scrollBarTrackW, thumbY + thumbH), new Color(168, 160, 160), alpha: 0.92f);
        }

        // Footer bar with crisp context-sensitive controls hint
        int footerTop = panelY + panelHeight - footerHeight;
        hud.FillBox((panelX + padX, footerTop, panelX + panelWidth - padX, footerTop + 1), new Color(84, 76, 76), alpha: 0.78f);

        string footerHint;
        Color footerColor = new Color(176, 172, 168);
        bool currentSupportsKeepOpen = menu.CurrentComponent is MenuModRowComponent { SupportsKeepOpen: true };
        if (menu.IsEditingText)
        {
            footerHint = "Type value   |   Backspace: Delete   |   Enter: Save   |   Esc: Cancel";
            footerColor = new Color(245, 210, 88);
        }
        else if (menu.CurrentComponent is MenuModRowComponent { IsControl: true })
        {
            footerHint = menu.IsCapturingKey
                ? "Press any key to bind   |   Esc: Cancel"
                : !string.IsNullOrEmpty((menu.CurrentComponent as MenuModRowComponent)?.Tooltip)
                    ? (menu.CurrentComponent as MenuModRowComponent)!.Tooltip!
                    : "Enter: Rebind   |   Backspace / Del: Unbind   |   Esc: Back";
            if (menu.IsCapturingKey)
                footerColor = new Color(245, 210, 88);
        }
        else if (menu.TryGetActiveStatusFeedback(out string statusMsg, out bool statusIsError))
        {
            footerHint = currentSupportsKeepOpen
                ? $"{statusMsg}   |   Shift + Enter: Stay Open   |   Esc: Back"
                : statusMsg;
            footerColor = statusIsError ? new Color(245, 110, 98) : new Color(118, 224, 112);
        }
        else if (menu.CurrentComponent is MenuModRowComponent { Tooltip: { Length: > 0 } tooltip })
        {
            footerHint = currentSupportsKeepOpen
                ? $"{tooltip}   |   Shift + Enter: Stay Open"
                : tooltip;
            footerColor = new Color(240, 216, 136);
        }
        else if (menu.CurrentComponent is MenuModRowComponent { IsSlider: true })
        {
            footerHint = "Left / Right (Hold or Shift: Fast)   |   Up / Down: Navigate   |   Esc: Back";
        }
        else if (menu.CurrentComponent is MenuModRowComponent { LeftAction: not null })
        {
            footerHint = "Left / Right: Change   |   Up / Down / Wheel: Navigate   |   Esc: Back";
        }
        else if (currentSupportsKeepOpen)
        {
            footerHint = needsScroll
                ? "Enter: Select   |   Shift + Enter: Stay Open   |   Wheel: Scroll   |   Esc: Back"
                : "Enter: Select   |   Shift + Enter: Stay Open   |   Esc: Back";
        }
        else
        {
            footerHint = needsScroll
                ? "Enter / Click: Select   |   Up / Down / Wheel: Scroll   |   Esc: Back"
                : "Enter / Click: Select   |   Up / Down: Navigate   |   Esc: Back";
        }

        footerHint = hud.GetEllipsesText(footerHint, MenuFont, hintFontSize, panelWidth - padX * 2);
        int hintW = hud.MeasureText(footerHint, MenuFont, hintFontSize).Width;
        int hintY = footerTop + (footerHeight - hintTextHeight) / 2;
        hud.Text(footerHint, MenuFont, hintFontSize, (panelX + (panelWidth - hintW) / 2, hintY), color: footerColor, both: Align.TopLeft);
    }

    private static int GetModRowHeight(IMenuComponent component, int rowHeight, int spacerHeight) =>
        component is MenuModRowComponent { IsSpacer: true } or MenuModRowComponent { IsDivider: true }
            ? spacerHeight
            : rowHeight;

    private static int MeasureMaxModMenuContentWidth(
        IHudRenderContext hud,
        ModOptionMenu menu,
        string font,
        int fontSize,
        int chevronWidth,
        int colGap)
    {
        int maxWidth = 0;
        int rightPad = Math.Max(10, fontSize / 3);
        for (int i = 0; i < menu.Components.Count; i++)
        {
            if (menu.Components[i] is not MenuModRowComponent row || row.IsSpacer || row.IsDivider)
                continue;

            int leftW = hud.MeasureText(row.DisplayLabel, font, fontSize).Width;
            int rightW = 0;
            if (row.CostBadge != null)
                rightW = hud.MeasureText(row.CostBadge, font, fontSize).Width;
            else if (row.ValueProvider != null)
                rightW = hud.MeasureText(row.ValueProvider(), font, fontSize).Width;
            else if (row.IsSubmenu)
                rightW = hud.MeasureText(">", font, fontSize).Width;

            int totalW = (row.IsHeader ? Math.Max(6, chevronWidth / 2) : chevronWidth) +
                         leftW +
                         (rightW > 0 ? colGap + rightW : 0) +
                         rightPad;
            if (totalW > maxWidth)
                maxWidth = totalW;
        }

        return maxWidth;
    }

    private static void RenderModMenuResourceBar(
        IHudRenderContext hud,
        string font,
        int fontSize,
        int leftX,
        int topY,
        int availWidth,
        int barHeight,
        int xp,
        int powerNodes,
        int keys,
        int extraLives)
    {
        // Strictly use Doom EXP's own HUD/menu colors:
        // labels in crisp neutral light-gray (White/Silver), values in Doom EXP Gold (\cf / menufontcolor_value = Gold).
        const string XpLabel = "XP: ";
        const string NodesLabel = "Power Nodes: ";
        const string KeysLabel = "Keys: ";
        const string LivesLabel = "Extra Lives: ";
        const string Sep = "   |   ";

        string xpVal = xp.ToString("N0", CultureInfo.InvariantCulture);
        string nodesVal = powerNodes.ToString("N0", CultureInfo.InvariantCulture);
        string keysVal = keys.ToString("N0", CultureInfo.InvariantCulture);
        string? livesVal = extraLives > 0 ? extraLives.ToString("N0", CultureInfo.InvariantCulture) : null;

        int sepW = hud.MeasureText(Sep, font, fontSize).Width;
        int xpLabelW = hud.MeasureText(XpLabel, font, fontSize).Width;
        int xpValW = hud.MeasureText(xpVal, font, fontSize).Width;
        int nodesLabelW = hud.MeasureText(NodesLabel, font, fontSize).Width;
        int nodesValW = hud.MeasureText(nodesVal, font, fontSize).Width;
        int keysLabelW = hud.MeasureText(KeysLabel, font, fontSize).Width;
        int keysValW = hud.MeasureText(keysVal, font, fontSize).Width;
        int livesLabelW = livesVal != null ? hud.MeasureText(LivesLabel, font, fontSize).Width : 0;
        int livesValW = livesVal != null ? hud.MeasureText(livesVal, font, fontSize).Width : 0;

        int totalW = xpLabelW + xpValW + sepW + nodesLabelW + nodesValW + sepW + keysLabelW + keysValW +
                     (livesVal != null ? sepW + livesLabelW + livesValW : 0);
        int textH = Math.Max(fontSize, hud.MeasureText("Ag", font, fontSize).Height);
        int y = topY + (barHeight - textH) / 2;
        int x = leftX + Math.Max(0, (availWidth - totalW) / 2);

        Color labelColor = new Color(196, 192, 188);
        Color valueColor = new Color(240, 198, 76);
        Color sepColor = new Color(108, 100, 100);

        hud.Text(XpLabel, font, fontSize, (x, y), color: labelColor, both: Align.TopLeft);
        x += xpLabelW;
        hud.Text(xpVal, font, fontSize, (x, y), color: valueColor, both: Align.TopLeft);
        x += xpValW;

        hud.Text(Sep, font, fontSize, (x, y), color: sepColor, both: Align.TopLeft);
        x += sepW;

        hud.Text(NodesLabel, font, fontSize, (x, y), color: labelColor, both: Align.TopLeft);
        x += nodesLabelW;
        hud.Text(nodesVal, font, fontSize, (x, y), color: valueColor, both: Align.TopLeft);
        x += nodesValW;

        hud.Text(Sep, font, fontSize, (x, y), color: sepColor, both: Align.TopLeft);
        x += sepW;

        hud.Text(KeysLabel, font, fontSize, (x, y), color: labelColor, both: Align.TopLeft);
        x += keysLabelW;
        hud.Text(keysVal, font, fontSize, (x, y), color: valueColor, both: Align.TopLeft);
        x += keysValW;

        if (livesVal != null)
        {
            hud.Text(Sep, font, fontSize, (x, y), color: sepColor, both: Align.TopLeft);
            x += sepW;
            hud.Text(LivesLabel, font, fontSize, (x, y), color: labelColor, both: Align.TopLeft);
            x += livesLabelW;
            hud.Text(livesVal, font, fontSize, (x, y), color: valueColor, both: Align.TopLeft);
        }
    }

    private static int ComputeDialogTotalHeight(IHudRenderContext hud, Menu menu, bool showYesNoChoices)
    {
        int totalHeight = 0;
        int maxWrapWidth = Math.Max(64, Math.Min(320, hud.Dimension.Width - 24));
        for (int i = 0; i < menu.Components.Count; i++)
        {
            switch (menu.Components[i])
            {
                case MenuPaddingComponent padding:
                    totalHeight += padding.PixelAmount;
                    break;
                case MenuTextComponent text:
                    if (text.LineWrap)
                    {
                        hud.LineWrap(text.Text, text.FontName, text.Size, maxWrapWidth, m_lineWrapLines, out int wrappedHeight);
                        totalHeight += wrappedHeight + text.Offset.Y;
                    }
                    else
                    {
                        totalHeight += hud.MeasureText(text.Text, text.FontName, text.Size).Height + text.Offset.Y;
                    }
                    break;
            }
        }
        if (showYesNoChoices)
        {
            string fontName = menu is MessageMenu mm ? mm.DialogFontName : ((QuitGameMenu)menu).DialogFontName;
            int fontSize = menu is MessageMenu mm2 ? mm2.DialogFontSize : ((QuitGameMenu)menu).DialogFontSize;
            int lineHeight = Math.Max(fontSize, hud.MeasureText("0", fontName, fontSize).Height);
            totalHeight += lineHeight * 3 + 2;
        }
        return totalHeight;
    }

    private static void DrawText(IHudRenderContext hud, MenuTextComponent text, ref int offsetY)
    {
        var align = text.Align ?? Align.TopMiddle;
        if (align != Align.TopMiddle)
            offsetY = 0;

        int addHeight;
        if (text.LineWrap)
        {
            int rowHeight = 0;
            var height = hud.MeasureText("0", text.FontName, text.Size).Height;
            int maxWrapWidth = Math.Max(64, Math.Min(320, hud.Dimension.Width - 24));
            hud.LineWrap(text.Text, text.FontName, text.Size, maxWrapWidth, m_lineWrapLines, out addHeight);

            foreach (var line in m_lineWrapLines)
            {
                hud.Text(line.AsSpan(), text.FontName, text.Size, (0, offsetY + rowHeight) + text.Offset, out _, both: align);
                rowHeight += height;
            }
        }
        else
        {
            hud.Text(text.Text, text.FontName, text.Size, (0, offsetY) + text.Offset, out Dimension area, both: align);
            addHeight = area.Height;
        }

        if (align == Align.TopMiddle)
            offsetY += addHeight + text.Offset.Y;
    }

    private void DrawImage(IHudRenderContext hud, MenuImageComponent image, bool isSelected, ref int offsetY, int upscalingFactor, bool isLegacyMenu, int legacyBaseOffsetX, out Box2I drawArea)
    {
        drawArea = default;
        int drawY = image.PaddingTopY + offsetY;
        if (image.AddToOffsetY)
            offsetY += image.PaddingTopY;

        bool renderTitleText = !hud.Textures.TryGet(image.ImageName,  out var handle, upscalingFactor: upscalingFactor) && !string.IsNullOrEmpty(image.Title);
        if (renderTitleText)
        {
            const int DefaultFontSize = 12;
            const int MinFontSize = 7;
            const int RightMargin = 8;
            if (image.ImageAlign == Align.TopMiddle)
            {
                int headerMaxWidth = Math.Max(40, hud.Dimension.Width - RightMargin * 2);
                int headerFontSize = FitLegacyMenuTextSize(hud, image.Title, Constants.Fonts.Small, DefaultFontSize, MinFontSize, headerMaxWidth, out string headerText, out Dimension headerDims);
                int headerRowStep = image.OverrideY ?? (headerDims.Height + 2);
                int headerDrawY = drawY + Math.Max(0, (headerRowStep - headerDims.Height) / 2);
                hud.Text(headerText, Constants.Fonts.Small, headerFontSize, (0, headerDrawY), both: Align.TopMiddle, color: new Color(255, 64, 64));
                offsetY += headerRowStep + image.PaddingBottomY;
                return;
            }

            int textOffsetX = (isLegacyMenu && image.OffsetX > 0 ? image.OffsetX : 48) + legacyBaseOffsetX;
            int maxWidth = Math.Max(40, hud.Dimension.Width - textOffsetX - RightMargin);
            int fontSize = FitLegacyMenuTextSize(hud, image.Title, Constants.Fonts.Small, DefaultFontSize, MinFontSize, maxWidth, out string displayText, out Dimension textDimensions);
            int rowStep = image.OverrideY ?? (textDimensions.Height + 2);
            int drawTextY = drawY + Math.Max(0, (rowStep - textDimensions.Height) / 2);
            hud.Text(displayText, Constants.Fonts.Small, fontSize, (textOffsetX, drawTextY), color: image.TextColor, both: image.ImageAlign);
            offsetY += rowStep;
            int hitRight = Math.Min(hud.Dimension.Width - RightMargin, textOffsetX + Math.Max(StaticMenuWidth, textDimensions.Width));
            drawArea = new((textOffsetX, drawY), (hitRight, drawY + rowStep));

            if (isSelected)
                DrawSelectedImage(hud, image, drawY, textOffsetX);
            return;
        }

        var useImageName = image.ImageName;
        if (handle == null)
        {
            useImageName = StaticMenuImageName;
            if (!hud.Textures.TryGet(StaticMenuImageName, out handle))
                return;
        }

        var offset = TranslateDoomOffset(handle.Offset);
        var offsetX = offset.X + image.OffsetX + legacyBaseOffsetX;

        hud.Image(useImageName, (offsetX, drawY + offset.Y), out HudBox area, both: image.ImageAlign, upscalingFactor: upscalingFactor);
        drawArea = new(area.Min, area.Max);

        // Always use static draw area
        if (isLegacyMenu && useImageName != StaticMenuImageName)
        {
            hud.Image(StaticMenuImageName, ((hud.Dimension.Width - StaticMenuWidth) / 2, drawY + offset.Y), out area, both: Align.TopLeft);
            drawArea = new(area.Min, area.Max);
        }

        if (isSelected)
            DrawSelectedImage(hud, image, drawY, offsetX);

        if (!image.AddToOffsetY)
            return;

        if (image.OverrideY == null)
            offsetY += area.Height + offset.Y + image.PaddingBottomY;
        else
            offsetY += image.OverrideY.Value;        
    }

    private void DrawSelectedImage(IHudRenderContext hud, MenuImageComponent image, int drawY, int offsetX)
    {
        string rawName = (ShouldDrawActive ? image.ActiveImage : image.InactiveImage) ?? "";
        string selectedName = ResolveAnimatedGraphic(rawName);
        if (!hud.Textures.TryGet(selectedName, out var selectedHandle))
            return;

        offsetX += SelectedOffsetX;
        Vec2I selectedOffset = TranslateDoomOffset(selectedHandle.Offset);
        Vec2I drawPosition = selectedOffset + (offsetX, drawY - SelectedOffsetY);
        hud.Image(selectedName, drawPosition, both: image.ImageAlign);
    }

    private static int GetSaveRowWidth(bool detailsEnabled) => detailsEnabled ? 218 : 301;

    private void DrawSaveRow(IHudRenderContext hud, SaveMenu saveMenu, MenuSaveRowComponent saveRowComponent, bool isSelected,
        bool wasPreviouslySelected, ref int offsetY, bool detailsEnabled, out Box2I drawArea)
    {
        bool isTypingTarget = isSelected && saveMenu.IsTypingName;

        var tokenSpaceCount = 0;
        var tokenIndex = -1;
        var verifiedSave = saveRowComponent.VerificationResult == SaveVerificationResult.Success || isTypingTarget;
        var fontName = Constants.Fonts.Options;
        var textColor = verifiedSave ? Color.White : Color.Gray;
        var legacyPrefix = saveRowComponent.SaveGameVersion < 1;

        if (saveRowComponent.TextColor != null)
        {
            textColor = saveRowComponent.TextColor.Value;
        }
        else if (legacyPrefix && saveRowComponent.SaveGameType != SaveGameType.Default)
        {
            foreach (var prefix in SaveGameManager.LegacyPrefixes)
            {
                if (!saveRowComponent.Text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                tokenSpaceCount = SaveGameManager.MaxLegacyPrefixLength - prefix.Length;
                tokenIndex = prefix.Length - 1;
            }
        }

        var fontSize = 8;
        int menuRowWidth = GetSaveRowWidth(detailsEnabled);

        var textDimension = hud.MeasureText("_", fontName, fontSize);
        var textHeight = textDimension.Height;

        string saveText;
        var textRowWidth = menuRowWidth - 8;
        if (isTypingTarget)
        {
            var typedTextRowWidth = textRowWidth;
            //Account for cursor flashing
            if (!saveRowComponent.Text.EndsWith('_'))
                typedTextRowWidth -= textDimension.Width;
            saveText = hud.GetTypedText(saveRowComponent.Text, fontName, fontSize, typedTextRowWidth);
        }
        else
        {
            saveText = saveRowComponent.Text;
        }
        
        var rowHeight = textHeight + 2;
        var offset = new Vec2I(17, 0);
        hud.AddOffset(offset);

        HudBox box = new((0, offsetY), (textRowWidth, offsetY + rowHeight));
        drawArea = new(box.Min, box.Max);

        if (isSelected)
        {
            hud.PushAlpha(0.5f);
            hud.FillBox(box, new Color(0, 128, 255));
            hud.PopAlpha();
        }

        var textPos = new Vec2I(1, offsetY + 1);
        if (tokenIndex != -1)
        {
            hud.Text(saveText.AsSpan(0, tokenIndex), fontName, fontSize, textPos, out var textTokenArea, 
                color: verifiedSave ? Color.Orange : textColor);

            var offsetX = textDimension.Width * tokenSpaceCount;
            textPos.X += offsetX + textTokenArea.Width;

            if (saveText.Length > tokenIndex + 1)
            {
                var postText = hud.GetEllipsesTextSpan(saveText.AsSpan(tokenIndex + 1), fontName, fontSize, textRowWidth - offsetX - textTokenArea.Width);
                hud.Text(postText, fontName, fontSize, textPos, color: textColor);
            }
        }
        else
        {
            var offsetX = 0;
            var prefix = SaveGameManager.GetPrefix(saveRowComponent.SaveGameType);
            if (!legacyPrefix && prefix.Length > 0)
            {
                hud.Text(prefix, fontName, fontSize, textPos, out var prefixArea,
                    color: verifiedSave ? Color.Orange : textColor);

                tokenSpaceCount = SaveGameManager.MaxPrefixLength - prefix.Length;
                offsetX += prefixArea.Width + textDimension.Width + (tokenSpaceCount * textDimension.Width);
            }

            saveText = hud.GetEllipsesText(saveText, fontName, fontSize, textRowWidth - offsetX);
            textPos.X += offsetX;
            hud.Text(saveText, fontName, fontSize, textPos, color: textColor);
        }

        offsetY += rowHeight;

        if (isSelected && detailsEnabled && !wasPreviouslySelected)
        {
            m_saveGameSummary = saveRowComponent.SaveGame == null
                ? null
                : new SaveGameSummary(saveRowComponent.SaveGame);

            var saveFilter = m_config.Render.Filter.Texture.Value;
            m_config.Render.Filter.Texture.Set(FilterType.Bilinear, false);
            m_saveGameTexture = m_saveGameSummary?.UpdateSaveGameTexture(hud);
            m_config.Render.Filter.Texture.Set(saveFilter, false);
        }

        hud.PopOffset();
    }

    private static void DrawSaveMenuBox(IHudRenderContext hud, bool detailsEnabled)
    {
        int height = 202;
        hud.PushOffset((16, 20));
        hud.AddOffset(GetSaveMenuOffset(hud));
        int saveRowWidth = GetSaveRowWidth(detailsEnabled);
        var box = new HudBox((0, 0), (saveRowWidth - 6, height));
        hud.PushAlpha(0.65f);
        hud.BorderBox(box, Color.DarkGray, 1);
        box = new HudBox((1, 1), (saveRowWidth - 7, height - 1));
        hud.FillBox(box, Color.Black);
        hud.PopAlpha();
        hud.PopOffset();
    }

    private static bool SaveMenuWide(IHudRenderContext hud) =>
        hud.WindowDimension.Width > 320 && hud.WindowDimension.AspectRatio > 1.45f;

    private static Vec2I GetSaveMenuOffset(IHudRenderContext hud)
    {
        if (SaveMenuWide(hud))
            return (-28, 0);
        return Vec2I.Zero;
    }

    private void RenderSaveGameDetails(IHudRenderContext hud)
    {
        if (m_saveGameSummary == null)
            return;

        var verifiedSave = m_saveGameSummary.VerificationResult == SaveVerificationResult.Success;
        var fontName = Constants.Fonts.Options;
        var fontColor = verifiedSave ? Color.White : Color.Gray;
        const float ImageAspect = 4 / 3f;

        var wideScreen = SaveMenuWide(hud);
        var textSize = 6;
        var boxWidth = wideScreen ? 128 : 80;
        var thumbnailHeight = (int)(boxWidth / ImageAspect);
        var boxHeight = thumbnailHeight + textSize * (verifiedSave ? 5 : 7) + 3;

        var centerOffset = GetSaveMenuOffset(hud);
        hud.LineWrap(m_saveGameSummary.MapName, fontName, textSize, boxWidth - 4, m_lineWrapLines, 
            out var requiredHeight);
        boxHeight += requiredHeight;

        Vec2I boxUpperLeftBorder = (229, 20) + centerOffset;
        Vec2I boxLowerRightBorder = boxUpperLeftBorder + (boxWidth + 2, boxHeight + 2);

        Vec2I boxUpperLeft = (230, 21) + centerOffset;
        Vec2I boxLowerRight = boxUpperLeft + (boxWidth, boxHeight);

        hud.PushAlpha(0.65f);
        hud.BorderBox(new HudBox(boxUpperLeftBorder, boxLowerRightBorder), Color.DarkGray, 1);
        hud.FillBox((boxUpperLeft, boxLowerRight), Color.Black);
        hud.PopAlpha();

        if (m_saveGameTexture == null)
        {
            hud.PushOffset(boxUpperLeft);
            var size = hud.MeasureText("No Image", fontName, textSize);
            hud.Text("No Image", fontName, textSize, (boxWidth / 2 - size.Width / 2, thumbnailHeight / 2 - size.Height / 2), textAlign: TextAlign.Center);
            hud.PopOffset();
        }
        else
        {
            var imageBoxBottom = boxUpperLeft + (boxWidth, thumbnailHeight);
            var imageBox = new HudBox(boxUpperLeft, imageBoxBottom);
            hud.Image(SaveGameSummary.TEXTURENAME, imageBox);
        }

        hud.AddOffset((0, 1));
        Vec2I offset = boxUpperLeft + (2, thumbnailHeight);

        for (int i = 0; i < m_lineWrapLines.Count; i++)
        {
            hud.Text(m_lineWrapLines[i].AsSpan(), fontName, textSize, offset, out _, color: fontColor);
            offset += (0, textSize);
        }

        hud.Text(m_saveGameSummary.Date, fontName, textSize, offset, out var area, color: fontColor);
        offset += (0, area.Height);
        offset += (0, area.Height);

        foreach (string str in m_saveGameSummary.Stats ?? [])
        {
            hud.Text(str, fontName, textSize, offset, out area, color: fontColor);
            offset += (0, area.Height);
        }
        if (!verifiedSave)
        {
            offset += (0, area.Height);
            var result = GetResultString(m_saveGameSummary.VerificationResult);
            hud.Text(result, fontName, textSize, offset, out _, color: fontColor);
        }
    }

    private static string GetResultString(SaveVerificationResult result)
    {
        return result switch
        {
            SaveVerificationResult.DifferentIwad => "Different IWADs",
            SaveVerificationResult.DifferentFiles => "Different WADs",
            SaveVerificationResult.IncorrectOrder => "Incorrect WAD order",
            _ => "Invalid save",
        };
    }
}
