using System;
using System.Collections.Generic;
using System.Text.Json;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials;
using Helion.Maps.Specials.ZDoom;
using Helion.Resources;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Util;
using Helion.Util.Loggers;
using Helion.World;
using Helion.World.Blockmap;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Geometry.Sides;
using Helion.World.Geometry.Walls;
using Helion.World.Physics;
using Helion.World.Physics.Blockmap;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;
using NLog;

namespace Helion.ZScript.Bindings;

public static partial class ZScriptNativeRegistry
{
    internal sealed class DynamicValueInterpolatorState(int startVal, double changeFactor, int minChange, int maxChange)
    {
        public int Value = startVal;
        public readonly double ChangeFactor = Math.Max(0.001, changeFactor);
        public readonly int MinChange = Math.Max(1, minChange);
        public readonly int MaxChange = Math.Max(1, maxChange);

        public void Reset(int val) => Value = val;

        public void Update(int dest)
        {
            int diff = dest - Value;
            if (diff == 0)
                return;
            int step = (int)Math.Round(Math.Abs(diff) * ChangeFactor);
            step = Math.Clamp(step, MinChange, MaxChange);
            if (Math.Abs(diff) <= step)
                Value = dest;
            else
                Value += diff > 0 ? step : -step;
        }
    }

    private sealed class BrokenLinesState(List<string> lines, List<int> widths, string fontName)
    {
        public readonly List<string> Lines = lines;
        public readonly List<int> Widths = widths;
        public readonly string FontName = fontName;
    }

    private static string ResolveZScriptFontName(ZScriptWorldRuntime? rt, string? fontName)
    {
        if (string.IsNullOrEmpty(fontName))
            return Constants.Fonts.Small;
        if (fontName.Equals("smallfont", StringComparison.OrdinalIgnoreCase) ||
            fontName.Equals("newsmallfont", StringComparison.OrdinalIgnoreCase))
            return Constants.Fonts.Small;
        if (fontName.Equals("bigfont", StringComparison.OrdinalIgnoreCase))
            return Constants.Fonts.LargeHud;
        if (fontName.Equals("confont", StringComparison.OrdinalIgnoreCase) ||
            fontName.Equals("newconsolefont", StringComparison.OrdinalIgnoreCase))
            return Constants.Fonts.Console;
        if (rt != null && rt.World.ArchiveCollection.GetFont(fontName) != null)
            return fontName;
        return Constants.Fonts.Small;
    }

    private static int GetZScriptFontHeight(ZScriptVm vm, string fontName)
    {
        if (vm.UiContext is IZScriptScreenDrawer drawer)
            return drawer.GetFontHeight(fontName);

        var rt = GetRuntime(vm);
        string resolvedName = ResolveZScriptFontName(rt, fontName);
        var font = rt?.World.ArchiveCollection.GetFont(resolvedName);
        if (font != null)
        {
            if (font.LogicalMaxHeight > 0)
                return font.LogicalMaxHeight;
            if (font.MaxHeight > 0)
                return font.MaxHeight;
        }
        return resolvedName.Equals(Constants.Fonts.LargeHud, StringComparison.OrdinalIgnoreCase) ? 16 : 12;
    }

    private static int MeasureZScriptTextWidth(ZScriptVm vm, string fontName, string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        if (text.Contains('\x1c'))
            text = Helion.ACS.AcsHudState.StripColorCodes(text);
        if (string.IsNullOrEmpty(text))
            return 0;
        if (vm.UiContext is IZScriptScreenDrawer drawer)
            return drawer.MeasureTextWidth(fontName, text);

        var rt = GetRuntime(vm);
        string resolvedName = ResolveZScriptFontName(rt, fontName);
        var font = rt?.World.ArchiveCollection.GetFont(resolvedName);
        if (font != null)
        {
            int h = Math.Max(8, font.LogicalMaxHeight > 0 ? font.LogicalMaxHeight : font.MaxHeight);
            var rs = Helion.Render.OpenGL.Texture.Fonts.RenderableString.Get(text, font, h, Helion.Render.Common.Enums.TextAlign.Left, int.MaxValue);
            try
            {
                if (rs.DrawArea.Width > 0)
                    return rs.DrawArea.Width;
            }
            finally
            {
                rs.Free();
            }
        }
        int cw = resolvedName.Equals(Constants.Fonts.LargeHud, StringComparison.OrdinalIgnoreCase) ? 12 : 8;
        return text.Length * cw;
    }

    private static string ExtractTrailingColorEscape(string text)
    {
        string active = string.Empty;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\x1c' || i + 1 >= text.Length)
                continue;
            char code = text[i + 1];
            if (code == '[')
            {
                int close = text.IndexOf(']', i + 2);
                if (close >= 0)
                {
                    active = text.Substring(i, close - i + 1);
                    i = close;
                    continue;
                }
            }
            active = code is '-' or '+' or '*' or '!' ? string.Empty : text.Substring(i, 2);
            i++;
        }
        return active;
    }

    private static void RegisterEventAndUiBindings(
        ZScriptClass worldEventCls, ZScriptClass renderEventCls, ZScriptClass playerEventCls,
        ZScriptClass consoleEventCls, ZScriptClass replaceEventCls, ZScriptClass replacedEventCls,
        ZScriptClass inputEventCls, ZScriptClass uiEventCls, ZScriptClass staticHandlerCls,
        ZScriptClass handlerCls, ZScriptClass screenCls, ZScriptClass statusBarCls,
        ZScriptClass fontCls, ZScriptClass texIdCls, ZScriptClass shape2DCls,
        ZScriptClass actorCls, ZScriptClass lineCls, ZScriptClass sectorCls, ZScriptClass playerInfoCls)
    {
        // WorldEvent fields
        AddScriptStructField(worldEventCls, "IsSaveGame", ZScriptType.Bool);
        AddScriptStructField(worldEventCls, "IsReopen", ZScriptType.Bool);
        AddScriptStructField(worldEventCls, "NextMap", ZScriptType.String);
        AddScriptStructField(worldEventCls, "Thing", ZScriptType.ForClass(actorCls));
        AddScriptStructField(worldEventCls, "Inflictor", ZScriptType.ForClass(actorCls));
        AddScriptStructField(worldEventCls, "Damage", ZScriptType.Int);
        AddScriptStructField(worldEventCls, "DamageSource", ZScriptType.ForClass(actorCls));
        AddScriptStructField(worldEventCls, "DamageType", ZScriptType.Name);
        AddScriptStructField(worldEventCls, "DamageFlags", ZScriptType.Int);
        AddScriptStructField(worldEventCls, "DamageAngle", ZScriptType.Double);
        AddScriptStructField(worldEventCls, "ActivatedLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(worldEventCls, "ActivationType", ZScriptType.Int);
        AddScriptStructField(worldEventCls, "ShouldActivate", ZScriptType.Bool);
        AddScriptStructField(worldEventCls, "DamageSector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(worldEventCls, "NewDamage", ZScriptType.Int);

        // RenderEvent fields
        AddScriptStructField(renderEventCls, "ViewPos", ZScriptType.Vector3);
        AddScriptStructField(renderEventCls, "ViewAngle", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "ViewPitch", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "ViewRoll", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "FracTic", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "Camera", ZScriptType.ForClass(actorCls));

        // PlayerEvent / ConsoleEvent / ReplaceEvent / InputEvent / UiEvent fields
        AddScriptStructField(playerEventCls, "PlayerNumber", ZScriptType.Int);
        AddScriptStructField(playerEventCls, "IsReturn", ZScriptType.Bool);
        AddScriptStructField(consoleEventCls, "Player", ZScriptType.Int);
        AddScriptStructField(consoleEventCls, "Name", ZScriptType.String);
        AddScriptStructField(consoleEventCls, "IsManual", ZScriptType.Bool);
        AddScriptStructField(consoleEventCls, "Args", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(replaceEventCls, "Replacee", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replaceEventCls, "Replacement", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replaceEventCls, "IsFinal", ZScriptType.Bool);
        AddScriptStructField(replacedEventCls, "Replacee", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replacedEventCls, "Replacement", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replacedEventCls, "IsFinal", ZScriptType.Bool);
        AddScriptStructField(inputEventCls, "Type", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "KeyScan", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "KeyChar", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "KeyString", ZScriptType.String);
        AddScriptStructField(inputEventCls, "MouseX", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "MouseY", ZScriptType.Int);
        inputEventCls.Constants["Type_None"] = ZScriptValue.FromInt(0);
        inputEventCls.Constants["Type_KeyDown"] = ZScriptValue.FromInt(1);
        inputEventCls.Constants["Type_KeyRepeat"] = ZScriptValue.FromInt(2);
        inputEventCls.Constants["Type_KeyUp"] = ZScriptValue.FromInt(3);
        inputEventCls.Constants["Type_Mouse"] = ZScriptValue.FromInt(4);
        inputEventCls.Constants["KEY_ENTER"] = ZScriptValue.FromInt((int)Helion.Window.Input.Key.Enter);
        inputEventCls.Constants["KEY_SPACE"] = ZScriptValue.FromInt((int)Helion.Window.Input.Key.Space);
        inputEventCls.Constants["KEY_ESCAPE"] = ZScriptValue.FromInt((int)Helion.Window.Input.Key.Escape);

        AddScriptStructField(uiEventCls, "Type", ZScriptType.Int);
        AddScriptStructField(uiEventCls, "MouseX", ZScriptType.Int);
        AddScriptStructField(uiEventCls, "MouseY", ZScriptType.Int);
        uiEventCls.Constants["Type_None"] = ZScriptValue.FromInt(0);
        uiEventCls.Constants["Type_KeyDown"] = ZScriptValue.FromInt(1);
        uiEventCls.Constants["Type_KeyRepeat"] = ZScriptValue.FromInt(2);
        uiEventCls.Constants["Type_KeyUp"] = ZScriptValue.FromInt(3);
        uiEventCls.Constants["Type_Char"] = ZScriptValue.FromInt(4);
        uiEventCls.Constants["Type_MouseMove"] = ZScriptValue.FromInt(5);
        uiEventCls.Constants["Type_LButtonDown"] = ZScriptValue.FromInt(6);
        uiEventCls.Constants["Type_LButtonUp"] = ZScriptValue.FromInt(7);
        uiEventCls.Constants["Type_MButtonDown"] = ZScriptValue.FromInt(8);
        uiEventCls.Constants["Type_MButtonUp"] = ZScriptValue.FromInt(9);
        uiEventCls.Constants["Type_RButtonDown"] = ZScriptValue.FromInt(10);
        uiEventCls.Constants["Type_RButtonUp"] = ZScriptValue.FromInt(11);
        uiEventCls.Constants["Type_WheelUp"] = ZScriptValue.FromInt(12);
        uiEventCls.Constants["Type_WheelDown"] = ZScriptValue.FromInt(13);

        // StaticEventHandler / EventHandler virtual hooks & fields
        AddScriptStructField(staticHandlerCls, "Order", ZScriptType.Int);
        AddScriptStructField(staticHandlerCls, "IsUiProcessor", ZScriptType.Bool);
        AddScriptStructField(staticHandlerCls, "RequireMouse", ZScriptType.Bool);
        AddMethod(staticHandlerCls, "SetOrder", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self != null && args.Length > 0 && staticHandlerCls.FindField("Order") is { } f)
                    self.SetScriptField(f, ZScriptValue.FromInt(args[0].AsInt()));
            }, ("order", ZScriptType.Int, null));
        AddField(staticHandlerCls, "IsEnabled", ZScriptType.Bool, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromBool(self == null || GetRuntime(vm)?.Events.IsHandlerEnabled(self) != false), readOnly: true);
        AddMethod(staticHandlerCls, "SetEnabled", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (self != null && args.Length > 0)
                    GetRuntime(vm)?.Events.SetHandlerEnabled(self, args[0].AsBool());
            }, ("enabled", ZScriptType.Bool, null));
        AddMethod(staticHandlerCls, "SendNetworkEvent", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = args[0].AsString();
                int arg1 = args.Length > 1 ? args[1].AsInt() : 0;
                int arg2 = args.Length > 2 ? args[2].AsInt() : 0;
                int arg3 = args.Length > 3 ? args[3].AsInt() : 0;
                rt.Events.OnNetworkEvent(rt.World.Player?.PlayerNumber ?? 0, name, isManual: false, arg0: arg1, arg1: arg2, arg2: arg3);
            }, ("name", ZScriptType.String, null), ("arg1", ZScriptType.Int, ZScriptValue.Zero),
               ("arg2", ZScriptType.Int, ZScriptValue.Zero), ("arg3", ZScriptType.Int, ZScriptValue.Zero));

        static void Noop(ZScriptVm vm, ZScriptObject? s, ReadOnlySpan<ZScriptValue> a, Span<ZScriptValue> r, out int rc) => rc = 0;
        static void RetFalse(ZScriptVm vm, ZScriptObject? s, ReadOnlySpan<ZScriptValue> a, Span<ZScriptValue> r, out int rc) { r[0] = ZScriptValue.FromBool(false); rc = 1; }

        AddMethod(staticHandlerCls, "OnRegister", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "OnUnregister", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "NewGame", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "WorldLoaded", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldUnloaded", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldTick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "WorldThingSpawned", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingDied", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingDestroyed", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingDamaged", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingRevived", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldLinePreActivated", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldLineActivated", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "PlayerEntered", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "PlayerSpawned", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "PlayerRespawned", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "PlayerDied", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "CheckReplacement", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(replaceEventCls), null));
        AddMethod(staticHandlerCls, "CheckReplacee", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(replacedEventCls), null));
        AddMethod(staticHandlerCls, "RenderOverlay", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(renderEventCls), null));
        AddMethod(staticHandlerCls, "RenderUnderlay", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(renderEventCls), null));
        AddMethod(staticHandlerCls, "UiTick", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "InputProcess", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual, RetFalse, ("e", ZScriptType.ForClass(inputEventCls), null));
        AddMethod(staticHandlerCls, "UiProcess", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual, RetFalse, ("e", ZScriptType.ForClass(uiEventCls), null));
        AddMethod(staticHandlerCls, "ConsoleProcess", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(consoleEventCls), null));
        AddMethod(staticHandlerCls, "InterfaceProcess", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(consoleEventCls), null));
        AddMethod(staticHandlerCls, "NetworkProcess", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(consoleEventCls), null));
        AddMethod(staticHandlerCls, "NetworkCommandProcess", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("cmd", ZScriptType.Null, null));

        var handlerFindMethod = AddMethod(handlerCls, "Find", ZScriptType.ForClass(staticHandlerCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.Events.FindHandler(name));
            }, ("type", ZScriptType.Null, null));
        handlerFindMethod.FastKind = ZScriptNativeMethodFastKind.EventHandlerFind;
        handlerFindMethod.IsTickQuiescencePure = true;

        // Screen UI drawing bindings (GetWidth/GetHeight are clearscope per UZDoom screen.zs!)
        AddMethod(screenCls, "GetWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(GetScreenWidth(vm)); });
        AddMethod(screenCls, "GetHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(GetScreenHeight(vm)); });
        AddMethod(screenCls, "Dim", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 6)
                    drawer.Dim((uint)args[0].AsInt(), (float)args[1].AsDouble(), args[2].AsInt(), args[3].AsInt(), args[4].AsInt(), args[5].AsInt());
            }, ("col", ZScriptType.Color, null), ("amount", ZScriptType.Double, null), ("x", ZScriptType.Int, null),
               ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null), ("h", ZScriptType.Int, null));

        AddMethod(screenCls, "Clear", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 5)
                    drawer.Clear(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt(), unchecked((uint)args[4].AsInt()));
            }, ("left", ZScriptType.Int, null), ("top", ZScriptType.Int, null), ("right", ZScriptType.Int, null),
               ("bottom", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("palcolor", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(screenCls, "DrawLine", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 5)
                    drawer.DrawLine(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt(),
                        unchecked((uint)args[4].AsInt()), args.Length > 5 ? args[5].AsInt() : 255);
            }, ("x0", ZScriptType.Int, null), ("y0", ZScriptType.Int, null), ("x1", ZScriptType.Int, null),
               ("y1", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("alpha", ZScriptType.Int, ZScriptValue.FromInt(255)));

        AddMethod(screenCls, "DrawThickLine", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 6)
                    drawer.DrawThickLine(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt(),
                        args[4].AsDouble(), unchecked((uint)args[5].AsInt()), args.Length > 6 ? args[6].AsInt() : 255);
            }, ("x0", ZScriptType.Int, null), ("y0", ZScriptType.Int, null), ("x1", ZScriptType.Int, null),
               ("y1", ZScriptType.Int, null), ("thickness", ZScriptType.Double, null), ("color", ZScriptType.Color, null),
               ("alpha", ZScriptType.Int, ZScriptValue.FromInt(255)));

        AddMethod(screenCls, "SetClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 4)
                    drawer.SetClipRect(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt());
            }, ("x", ZScriptType.Int, null), ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null), ("h", ZScriptType.Int, null));

        AddMultiReturnMethod(screenCls, "GetClipRect",
            [ZScriptType.Int, ZScriptType.Int, ZScriptType.Int, ZScriptType.Int],
            ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 4;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                {
                    drawer.GetClipRect(out int cx, out int cy, out int cw, out int ch);
                    res[0] = ZScriptValue.FromInt(cx);
                    res[1] = ZScriptValue.FromInt(cy);
                    res[2] = ZScriptValue.FromInt(cw);
                    res[3] = ZScriptValue.FromInt(ch);
                }
                else
                {
                    res[0] = ZScriptValue.Zero;
                    res[1] = ZScriptValue.Zero;
                    res[2] = ZScriptValue.FromInt(GetScreenWidth(vm));
                    res[3] = ZScriptValue.FromInt(GetScreenHeight(vm));
                }
            });

        AddMethod(screenCls, "ClearClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                    drawer.ClearClipRect();
            });

        AddMethod(screenCls, "DrawText", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 5) return;
                string fontName = args[0].RefVal is ZScriptObject fo && fo.NativeHost is string fn ? fn : args[0].AsString();
                var opts = args.Length > 5 ? ParseDtaOptions(args[5..]) : ZScriptDrawOptions.Default;
                drawer.DrawText(fontName, args[1].AsInt(), args[2].AsDouble(), args[3].AsDouble(), args[4].AsString(), in opts);
            }, ("font", ZScriptType.Null, null), ("color", ZScriptType.Int, null), ("x", ZScriptType.Double, null),
               ("y", ZScriptType.Double, null), ("text", ZScriptType.String, null));

        AddMethod(screenCls, "DrawTexture", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 4) return;
                int texIdx = GetTextureIndex(args[0]);
                var opts = args.Length > 4 ? ParseDtaOptions(args[4..]) : ZScriptDrawOptions.Default;
                drawer.DrawTexture(texIdx, args[2].AsDouble(), args[3].AsDouble(), in opts);
            }, ("tex", ZScriptType.Null, null), ("animate", ZScriptType.Bool, null), ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));

        AddMethod(screenCls, "DrawShape", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 3) return;
                int texIdx = GetTextureIndex(args[0]);
                if (args[2].RefVal is ZScriptObject shObj && shObj.NativeHost is ZScriptShape2D sh)
                {
                    var opts = args.Length > 3 ? ParseDtaOptions(args[3..]) : ZScriptDrawOptions.Default;
                    drawer.DrawShape(texIdx, sh, in opts);
                }
            }, ("tex", ZScriptType.Null, null), ("animate", ZScriptType.Bool, null), ("shape", ZScriptType.ForClass(shape2DCls), null));

        // BaseStatusBar virtual hooks & full drawing/query API
        AddField(statusBarCls, "CPlayer", ZScriptType.ForClass(playerInfoCls), ZScriptScope.Ui,
            (vm, _) =>
            {
                var rt = GetRuntime(vm);
                return ZScriptValue.FromRef(rt?.World.Player != null ? rt.WrapPlayer(rt.World.Player) : null);
            }, readOnly: true);

        AddMethod(statusBarCls, "Init", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(statusBarCls, "NewGame", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(statusBarCls, "Draw", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop,
            ("state", ZScriptType.Int, null), ("TicFrac", ZScriptType.Double, null));
        AddMethod(statusBarCls, "Tick", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(statusBarCls, "GetTopOfStatusBar", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                int top = vm.UiContext is IZScriptScreenDrawer drawer
                    ? drawer.StatusBarTop
                    : (GetRuntime(vm)?.LastStatusBarTop ?? 910);
                res[0] = ZScriptValue.FromInt(top);
            });

        AddMethod(statusBarCls, "SetSize", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null) return;
                if (args.Length > 0) rt.StatusBarRelTop = args[0].AsInt();
                int w = args.Length > 1 && args[1].AsInt() > 0 ? args[1].AsInt() : 320;
                int h = args.Length > 2 && args[2].AsInt() > 0 ? args[2].AsInt() : 200;
                int hw = args.Length > 3 && args[3].AsInt() > 0 ? args[3].AsInt() : w;
                int hh = args.Length > 4 && args[4].AsInt() > 0 ? args[4].AsInt() : h;
                rt.StatusBarBaseWidth = w;
                rt.StatusBarBaseHeight = h;
                rt.StatusBarHudWidth = hw;
                rt.StatusBarHudHeight = hh;
                rt.StatusBarVirtualWidth = w;
                rt.StatusBarVirtualHeight = h;
                rt.StatusBarVirtualWidthF = w;
                rt.StatusBarVirtualHeightF = h;
            }, ("relh", ZScriptType.Int, null), ("width", ZScriptType.Int, ZScriptValue.FromInt(320)),
               ("height", ZScriptType.Int, ZScriptValue.FromInt(200)), ("hhres", ZScriptType.Int, ZScriptValue.FromInt(-1)),
               ("hvres", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(statusBarCls, "BeginHUD", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null) return;
                rt.StatusBarAlpha = args.Length > 0 ? Math.Clamp(args[0].AsDouble(), 0.0, 1.0) : 1.0;
                bool forceScaled = args.Length > 1 && args[1].AsBool();
                int rw = args.Length > 2 ? args[2].AsInt() : -1;
                int rh = args.Length > 3 ? args[3].AsInt() : -1;
                if (forceScaled && rw > 0 && rh > 0)
                {
                    rt.StatusBarFullscreenOffsets = false;
                    rt.StatusBarKeepRatio = true;
                    rt.StatusBarVirtualWidth = rw;
                    rt.StatusBarVirtualHeight = rh;
                    rt.StatusBarVirtualWidthF = rw;
                    rt.StatusBarVirtualHeightF = rh;
                }
                else
                {
                    int sw = GetScreenWidth(vm);
                    int sh = Math.Max(1, GetScreenHeight(vm));
                    double baseH = rh > 0 ? rh : Math.Max(1, rt.StatusBarHudHeight);
                    double scale = Math.Max(0.25, sh / baseH);
                    double vw = sw / scale;
                    double vh = sh / scale;
                    rt.StatusBarFullscreenOffsets = true;
                    rt.StatusBarKeepRatio = false;
                    rt.StatusBarVirtualWidthF = vw;
                    rt.StatusBarVirtualHeightF = vh;
                    rt.StatusBarVirtualWidth = Math.Max(1, (int)Math.Round(vw));
                    rt.StatusBarVirtualHeight = Math.Max(1, (int)Math.Round(vh));
                }
            }, ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)), ("forcescaled", ZScriptType.Bool, ZScriptValue.FromBool(false)),
               ("resW", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("resH", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(statusBarCls, "BeginStatusBar", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null) return;
                rt.StatusBarAlpha = 1.0;
                rt.StatusBarFullscreenOffsets = false;
                rt.StatusBarKeepRatio = true;
                int rw = args.Length > 1 ? args[1].AsInt() : -1;
                int rh = args.Length > 2 ? args[2].AsInt() : -1;
                int w = rw > 0 ? rw : rt.StatusBarBaseWidth;
                int h = rh > 0 ? rh : rt.StatusBarBaseHeight;
                rt.StatusBarVirtualWidth = w;
                rt.StatusBarVirtualHeight = h;
                rt.StatusBarVirtualWidthF = w;
                rt.StatusBarVirtualHeightF = h;
            }, ("forceScaled", ZScriptType.Bool, ZScriptValue.FromBool(false)),
               ("resW", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("resH", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        static (double X, double Y) ResolveStatusBarPosXY(ZScriptWorldRuntime rt, double x, double y, int flags)
        {
            double vw = rt.StatusBarVirtualWidthF > 0 ? rt.StatusBarVirtualWidthF : rt.StatusBarVirtualWidth;
            double vh = rt.StatusBarVirtualHeightF > 0 ? rt.StatusBarVirtualHeightF : rt.StatusBarVirtualHeight;
            bool manual = (flags & 0x00080000) != 0;
            if (!manual && rt.StatusBarFullscreenOffsets)
            {
                if (x < 0) x += vw;
                if (y < 0) y += vh;
                return (x, y);
            }

            int hAlign = flags & 0x0C00;
            int vAlign = flags & 0x0300;
            if (hAlign == 0x0400) x += vw * 0.5;
            else if (hAlign == 0x0800) x += vw;
            if (vAlign == 0x0100) y += vh * 0.5;
            else if (vAlign == 0x0200) y += vh;
            return (x, y);
        }

        static (double X, double Y) ResolveStatusBarPos(ZScriptWorldRuntime rt, ZScriptVec2 pos, int flags) =>
            ResolveStatusBarPosXY(rt, pos.X, pos.Y, flags);

        var zeroVec2 = new ZScriptVec2(0, 0);
        var oneVec2 = new ZScriptVec2(1, 1);

        static void ApplyStatusBarItemFlags(ref ZScriptDrawOptions opts, int flags, int texOffsetX, int texOffsetY)
        {
            int itemH = flags & 0x00C00000;
            int itemV = flags & 0x00300000;
            opts.HasItemAnchor = true;
            opts.ItemAnchorX = itemH switch
            {
                0x00400000 => 0.0,   // DI_ITEM_LEFT
                0x00800000 => 1.0,   // DI_ITEM_RIGHT
                0x00C00000 => 0.0,   // DI_ITEM_HOFFSET
                _ => 0.5             // DI_ITEM_HCENTER (default 0)
            };
            opts.ItemAnchorY = itemV switch
            {
                0x00100000 => 0.0,   // DI_ITEM_TOP
                0x00200000 => 0.5,   // DI_ITEM_VCENTER
                0x00300000 => 0.0,   // DI_ITEM_VOFFSET
                _ => 1.0             // DI_ITEM_BOTTOM (default 0)
            };
            if (itemH == 0x00C00000)
                opts.LeftOffset = texOffsetX;
            if (itemV == 0x00300000)
                opts.TopOffset = texOffsetY;
            opts.FlipX = (flags & 0x4000) != 0;
            opts.FlipY = (flags & 0x10000) != 0;
        }

        static void DrawStatusBarTextureCore(
            ZScriptWorldRuntime rt, IZScriptScreenDrawer drawer, int texIdx,
            ZScriptVec2 pos, int flags, double alpha, ZScriptVec2? box, ZScriptVec2 scale, int style, uint col)
        {
            if (texIdx <= 0 || alpha <= 0.0)
                return;

            rt.TryGetTextureInfo(texIdx, out _, out int texW, out int texH, out int texOfsX, out int texOfsY);
            double sx = scale.X > 0 ? scale.X : 1.0;
            double sy = scale.Y > 0 ? scale.Y : 1.0;
            if (box != null && box.X > 0 && box.Y > 0 && texW > 0 && texH > 0)
            {
                double curW = texW * sx;
                double curH = texH * sy;
                bool forceFill = (flags & 0x8000) != 0;
                if (forceFill || curW > box.X || curH > box.Y)
                {
                    double fit = Math.Min(box.X / curW, box.Y / curH);
                    sx *= fit;
                    sy *= fit;
                }
            }

            var (px, py) = ResolveStatusBarPos(rt, pos, flags);
            var opts = ZScriptDrawOptions.Default;
            opts.Alpha = (float)Math.Clamp(alpha, 0.0, 1.0);
            opts.VirtualWidth = rt.StatusBarVirtualWidth;
            opts.VirtualHeight = rt.StatusBarVirtualHeight;
            opts.VirtualWidthF = rt.StatusBarVirtualWidthF;
            opts.VirtualHeightF = rt.StatusBarVirtualHeightF;
            opts.KeepRatio = rt.StatusBarKeepRatio;
            opts.ScaleX = sx;
            opts.ScaleY = sy;
            opts.LegacyRenderStyle = style;
            if (col != 0 && col != 0xFFFFFFFFu && col != 0x00FFFFFFu)
            {
                opts.HasColor = true;
                opts.Color = col;
            }
            ApplyStatusBarItemFlags(ref opts, flags, texOfsX, texOfsY);
            drawer.DrawTexture(texIdx, px, py, in opts);
        }

        AddMethod(statusBarCls, "DrawImage", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 2) return;
                string texName = args[0].AsString();
                int texIdx = rt.ResolveTextureHandle(texName);
                var pos = args[1].RefVal as ZScriptVec2 ?? zeroVec2;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                double alpha = (args.Length > 3 ? args[3].AsDouble() : 1.0) * rt.StatusBarAlpha;
                var box = args.Length > 4 ? args[4].RefVal as ZScriptVec2 : null;
                var scale = args.Length > 5 && args[5].RefVal is ZScriptVec2 sc ? sc : oneVec2;
                int style = args.Length > 6 ? args[6].AsInt() : 1;
                uint col = args.Length > 7 ? unchecked((uint)args[7].AsInt()) : 0xFFFFFFFFu;
                DrawStatusBarTextureCore(rt, drawer, texIdx, pos, flags, alpha, box, scale, style, col);
            }, ("texture", ZScriptType.String, null), ("pos", ZScriptType.Vector2, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
               ("box", ZScriptType.Vector2, ZScriptValue.Null), ("scale", ZScriptType.Vector2, ZScriptValue.Null),
               ("style", ZScriptType.Int, ZScriptValue.FromInt(1)), ("col", ZScriptType.Color, ZScriptValue.FromInt(unchecked((int)0xFFFFFFFFu))));

        AddMethod(statusBarCls, "DrawTexture", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 2) return;
                int texIdx = GetTextureIndex(args[0]);
                var pos = args[1].RefVal as ZScriptVec2 ?? zeroVec2;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                double alpha = (args.Length > 3 ? args[3].AsDouble() : 1.0) * rt.StatusBarAlpha;
                var box = args.Length > 4 ? args[4].RefVal as ZScriptVec2 : null;
                var scale = args.Length > 5 && args[5].RefVal is ZScriptVec2 sc ? sc : oneVec2;
                int style = args.Length > 6 ? args[6].AsInt() : 1;
                uint col = args.Length > 7 ? unchecked((uint)args[7].AsInt()) : 0xFFFFFFFFu;
                DrawStatusBarTextureCore(rt, drawer, texIdx, pos, flags, alpha, box, scale, style, col);
            }, ("texture", ZScriptType.Null, null), ("pos", ZScriptType.Vector2, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
               ("box", ZScriptType.Vector2, ZScriptValue.Null), ("scale", ZScriptType.Vector2, ZScriptValue.Null),
               ("style", ZScriptType.Int, ZScriptValue.FromInt(1)), ("col", ZScriptType.Color, ZScriptValue.FromInt(unchecked((int)0xFFFFFFFFu))));

        AddMethod(statusBarCls, "DrawString", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 3) return;
                string fontName = Constants.Fonts.Small;
                if (args[0].RefVal is ZScriptObject fo)
                {
                    if (fo.NativeHost is string fn)
                        fontName = fn;
                    else if (fo.NativeHost is ZScriptObject innerFont && innerFont.NativeHost is string innerFn)
                        fontName = innerFn;
                }
                else if (args[0].Kind is ZScriptRegKind.String or ZScriptRegKind.Int)
                {
                    string fn = ReadStringOrName(vm, args[0]);
                    if (!string.IsNullOrEmpty(fn)) fontName = fn;
                }
                string str = args[1].AsString();
                if (string.IsNullOrEmpty(str)) return;
                var pos = args[2].RefVal as ZScriptVec2 ?? zeroVec2;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                int translation = args.Length > 4 ? args[4].AsInt() : 11;
                double alpha = (args.Length > 5 ? args[5].AsDouble() : 1.0) * rt.StatusBarAlpha;
                if (alpha <= 0.0) return;
                var scale = args.Length > 8 && args[8].RefVal is ZScriptVec2 sc ? sc : oneVec2;
                var (px, py) = ResolveStatusBarPos(rt, pos, flags);
                double sx = scale.X > 0 ? scale.X : 1.0;
                double sy = scale.Y > 0 ? scale.Y : 1.0;
                if ((flags & 0x2000) != 0) // DI_TEXT_ALIGN_CENTER
                    px -= drawer.MeasureTextWidth(fontName, str) * 0.5 * sx;
                else if ((flags & 0x1000) != 0) // DI_TEXT_ALIGN_RIGHT
                    px -= drawer.MeasureTextWidth(fontName, str) * sx;
                var opts = ZScriptDrawOptions.Default;
                opts.Alpha = (float)Math.Clamp(alpha, 0.0, 1.0);
                opts.VirtualWidth = rt.StatusBarVirtualWidth;
                opts.VirtualHeight = rt.StatusBarVirtualHeight;
                opts.VirtualWidthF = rt.StatusBarVirtualWidthF;
                opts.VirtualHeightF = rt.StatusBarVirtualHeightF;
                opts.KeepRatio = rt.StatusBarKeepRatio;
                opts.ScaleX = sx;
                opts.ScaleY = sy;
                drawer.DrawText(fontName, translation, px, py, str, in opts);
            }, ("font", ZScriptType.Null, null), ("str", ZScriptType.String, null), ("pos", ZScriptType.Vector2, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("translation", ZScriptType.Int, ZScriptValue.FromInt(11)),
               ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)), ("wrapwidth", ZScriptType.Int, ZScriptValue.FromInt(-1)),
               ("linespacing", ZScriptType.Int, ZScriptValue.FromInt(4)), ("scale", ZScriptType.Vector2, ZScriptValue.Null));

        AddMethod(statusBarCls, "DrawBar", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 5) return;
                string onGfx = args[0].AsString();
                string offGfx = args[1].AsString();
                double curVal = args[2].AsDouble();
                double maxVal = args[3].AsDouble();
                double frac = maxVal > 0.0 ? Math.Clamp(curVal / maxVal, 0.0, 1.0) : 0.0;
                var pos = args[4].RefVal as ZScriptVec2 ?? zeroVec2;
                int vertical = args.Length > 6 ? args[6].AsInt() : 0;
                int flags = args.Length > 7 ? args[7].AsInt() : 0;
                double alpha = (args.Length > 8 ? args[8].AsDouble() : 1.0) * rt.StatusBarAlpha;
                if (alpha <= 0.0) return;
                var (px, py) = ResolveStatusBarPos(rt, pos, flags);

                var opts = ZScriptDrawOptions.Default;
                opts.Alpha = (float)Math.Clamp(alpha, 0.0, 1.0);
                opts.VirtualWidth = rt.StatusBarVirtualWidth;
                opts.VirtualHeight = rt.StatusBarVirtualHeight;
                opts.VirtualWidthF = rt.StatusBarVirtualWidthF;
                opts.VirtualHeightF = rt.StatusBarVirtualHeightF;
                opts.KeepRatio = rt.StatusBarKeepRatio;

                int offIdx = rt.ResolveTextureHandle(offGfx);
                if (offIdx > 0)
                {
                    rt.TryGetTextureInfo(offIdx, out _, out _, out _, out int offOx, out int offOy);
                    var offOpts = opts;
                    ApplyStatusBarItemFlags(ref offOpts, flags, offOx, offOy);
                    drawer.DrawTexture(offIdx, px, py, in offOpts);
                }

                int onIdx = rt.ResolveTextureHandle(onGfx);
                if (onIdx > 0 && frac > 0.0 && rt.TryGetTextureInfo(onIdx, out _, out int tw, out int th, out int onOx, out int onOy) && tw > 0 && th > 0)
                {
                    var onOpts = opts;
                    ApplyStatusBarItemFlags(ref onOpts, flags, onOx, onOy);
                    // Anchor full bar first, then clip the filled portion without squishing pixels
                    double barLeft = px - onOpts.LeftOffset - tw * onOpts.ItemAnchorX;
                    double barTop = py - onOpts.TopOffset - th * onOpts.ItemAnchorY;
                    onOpts.HasItemAnchor = true;
                    onOpts.ItemAnchorX = 0.0;
                    onOpts.ItemAnchorY = 0.0;
                    onOpts.LeftOffset = 0;
                    onOpts.TopOffset = 0;
                    onOpts.HasSourceCrop = true;

                    bool isVert = (vertical & 2) != 0;
                    bool isRev = (vertical & 1) != 0;
                    double drawX = barLeft;
                    double drawY = barTop;
                    double drawW = tw;
                    double drawH = th;
                    if (!isVert)
                    {
                        double fillW = tw * frac;
                        if (isRev)
                        {
                            drawX = barLeft + (tw - fillW);
                            drawW = fillW;
                            onOpts.SourceCropMinX = 1.0 - frac;
                            onOpts.SourceCropMaxX = 1.0;
                        }
                        else
                        {
                            drawW = fillW;
                            onOpts.SourceCropMinX = 0.0;
                            onOpts.SourceCropMaxX = frac;
                        }
                        onOpts.SourceCropMinY = 0.0;
                        onOpts.SourceCropMaxY = 1.0;
                    }
                    else
                    {
                        double fillH = th * frac;
                        if (!isRev) // SHADER_VERT = bottom-to-top
                        {
                            drawY = barTop + (th - fillH);
                            drawH = fillH;
                            onOpts.SourceCropMinY = 1.0 - frac;
                            onOpts.SourceCropMaxY = 1.0;
                        }
                        else // SHADER_VERT | SHADER_REVERSE = top-to-bottom
                        {
                            drawH = fillH;
                            onOpts.SourceCropMinY = 0.0;
                            onOpts.SourceCropMaxY = frac;
                        }
                        onOpts.SourceCropMinX = 0.0;
                        onOpts.SourceCropMaxX = 1.0;
                    }

                    onOpts.DestWidthF = Math.Max(0.5, drawW);
                    onOpts.DestHeightF = Math.Max(0.5, drawH);
                    drawer.DrawTexture(onIdx, drawX, drawY, in onOpts);
                }
            }, ("onimage", ZScriptType.String, null), ("offimage", ZScriptType.String, null),
               ("curval", ZScriptType.Double, null), ("maxval", ZScriptType.Double, null),
               ("pos", ZScriptType.Vector2, null), ("border", ZScriptType.Int, ZScriptValue.Zero),
               ("vertical", ZScriptType.Int, ZScriptValue.Zero), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(statusBarCls, "Fill", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 5) return;
                uint col = unchecked((uint)args[0].AsInt());
                double x = args[1].AsDouble(), y = args[2].AsDouble(), w = args[3].AsDouble(), h = args[4].AsDouble();
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                var (px, py) = ResolveStatusBarPosXY(rt, x, y, flags);
                double vw = Math.Max(1.0, rt.StatusBarVirtualWidthF > 0 ? rt.StatusBarVirtualWidthF : rt.StatusBarVirtualWidth);
                double vh = Math.Max(1.0, rt.StatusBarVirtualHeightF > 0 ? rt.StatusBarVirtualHeightF : rt.StatusBarVirtualHeight);
                double sx = drawer.Width / vw;
                double sy = drawer.Height / vh;
                double scaleX = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sx;
                double scaleY = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sy;
                double ofsX = rt.StatusBarKeepRatio ? (drawer.Width - vw * scaleX) * 0.5 : 0.0;
                double ofsY = rt.StatusBarKeepRatio ? (drawer.Height - vh * scaleY) * 0.5 : 0.0;
                float a = (((col >> 24) & 0xFF) == 0 ? 1.0f : ((col >> 24) & 0xFF) / 255f) * (float)rt.StatusBarAlpha;
                drawer.Dim(col, a, (int)Math.Round(ofsX + px * scaleX), (int)Math.Round(ofsY + py * scaleY),
                    Math.Max(1, (int)Math.Round(w * scaleX)), Math.Max(1, (int)Math.Round(h * scaleY)));
            }, ("col", ZScriptType.Color, null), ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null),
               ("w", ZScriptType.Double, null), ("h", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(statusBarCls, "GetAmount", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                res[0] = rt?.World.Player != null && args.Length > 0
                    ? ZScriptValue.FromInt(ZScriptWorldRuntime.CountScriptInventory(rt.World.Player, ReadStringOrName(vm, args[0])))
                    : ZScriptValue.Zero;
            }, ("item", ZScriptType.Null, null));

        AddMethod(statusBarCls, "GetMaxAmount", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int maxAmt = 0;
                if (rt?.World.Player != null && args.Length > 0)
                {
                    string name = ReadStringOrName(vm, args[0]);
                    if (name.Equals("BasicArmor", StringComparison.OrdinalIgnoreCase))
                    {
                        int saveAmt = rt.World.Player.ArmorDefinition?.Properties.Armor.SaveAmount ?? 0;
                        maxAmt = saveAmt > 0 ? saveAmt : Math.Max(100, rt.World.Player.Armor);
                    }
                    else
                    {
                        var def = rt.World.EntityManager.DefinitionComposer.GetAmmoDefinition(name)
                            ?? rt.World.EntityManager.DefinitionComposer.GetByName(name);
                        if (def != null)
                            maxAmt = def.IsType(Inventory.AmmoClassName)
                                ? rt.World.Player.GetAmmoCapacity(def)
                                : def.Properties.Inventory.MaxAmount;
                        else if (rt.FindScriptInventory(rt.World.Player, name)?.NativeHost is ZScriptAttachedInventory att)
                            maxAmt = att.MaxAmount;
                    }
                }
                res[0] = ZScriptValue.FromInt(maxAmt);
            }, ("item", ZScriptType.Null, null));

        AddMethod(statusBarCls, "FormatNumber", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                int num = args.Length > 0 ? args[0].AsInt() : 0;
                int minLen = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                int maxLen = args.Length > 2 ? Math.Max(0, args[2].AsInt()) : 0;
                string prefix = args.Length > 4 ? args[4].AsString() : string.Empty;
                string s = ZScriptValuePools.FormatInt(num);
                if (maxLen > 0 && s.Length > maxLen)
                    s = new string('9', maxLen);
                if (minLen > 0 && s.Length < minLen)
                    s = s.PadLeft(minLen, '0');
                res[0] = ZScriptValue.FromString(string.IsNullOrEmpty(prefix) ? s : prefix + s);
            }, ("number", ZScriptType.Int, null), ("minlen", ZScriptType.Int, ZScriptValue.Zero),
               ("maxlen", ZScriptType.Int, ZScriptValue.Zero), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("prefix", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        _ = fontCls;
        _ = texIdCls;
    }

    private static void RegisterMenuBindings(
        ZScriptClass menuCls, ZScriptClass optMenuCls, ZScriptClass menuDescCls,
        ZScriptClass optMenuDescCls, ZScriptClass optMenuItemCls,
        ZScriptClass optMenuItemOptCls, ZScriptClass optMenuItemSliderCls,
        ZScriptClass optMenuItemCtrlCls, ZScriptClass optMenuItemCmdCls,
        ZScriptClass optMenuSettingsCls, ZScriptClass cvarCls, ZScriptClass fontCls)
    {
        AddMethod(menuCls, "SetMenu", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length > 0)
                    GetRuntime(vm)?.SetActiveMenu(ReadStringOrName(vm, args[0]));
            }, ("mnu", ZScriptType.Null, null), ("param", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(menuCls, "GetCurrentMenu", ZScriptType.ForClass(menuCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.GetCurrentMenu());
            });

        AddMethod(menuCls, "Close", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                GetRuntime(vm)?.CloseCurrentMenu();
            });

        AddMethod(menuCls, "Drawer", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; });

        AddMethod(menuCls, "Ticker", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; });

        AddMethod(optMenuCls, "Init", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; },
            ("parent", ZScriptType.ForClass(menuCls), ZScriptValue.Null),
            ("desc", ZScriptType.ForClass(optMenuDescCls), ZScriptValue.Null));

        AddMethod(optMenuCls, "OptionFont", ZScriptType.ForClass(fontCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromRef(rt?.SmallFontObject ?? rt?.CreateFont(Constants.Fonts.Small));
            });

        AddField(optMenuCls, "mDesc", ZScriptType.ForClass(optMenuDescCls), ZScriptScope.Ui,
            (vm, self) =>
            {
                string name = self?.NativeHost as string ?? self?.Class.Name ?? "OptionMenu";
                return ZScriptValue.FromRef(GetRuntime(vm)?.GetOrCreateMenuDescriptor(name));
            });

        AddMethod(menuDescCls, "GetDescriptor", ZScriptType.ForClass(menuDescCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.GetOrCreateMenuDescriptor(name));
            }, ("name", ZScriptType.Null, null));

        AddScriptStructField(optMenuDescCls, "mTitle", ZScriptType.String);
        AddScriptStructField(optMenuDescCls, "mSelectedItem", ZScriptType.Int);
        AddScriptStructField(optMenuDescCls, "mPosition", ZScriptType.Int);
        AddScriptStructField(optMenuDescCls, "mItems", ZScriptType.ForArray(ZScriptType.ForClass(optMenuItemCls)));

        AddScriptStructField(optMenuItemCls, "mLabel", ZScriptType.String);
        AddScriptStructField(optMenuItemCls, "mAction", ZScriptType.String);

        AddMethod(optMenuItemOptCls, "Init", ZScriptType.ForClass(optMenuItemOptCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            },
            ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null),
            ("values", ZScriptType.Null, null), ("graycheck", ZScriptType.ForClass(cvarCls), null),
            ("center", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(optMenuItemSliderCls, "Init", ZScriptType.ForClass(optMenuItemSliderCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            },
            ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null),
            ("min", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("max", ZScriptType.Double, ZScriptValue.FromFloat(1)),
            ("step", ZScriptType.Double, ZScriptValue.FromFloat(0.1)), ("showval", ZScriptType.Int, ZScriptValue.FromInt(1)),
            ("graycheck", ZScriptType.ForClass(cvarCls), ZScriptValue.Null));

        AddMethod(optMenuItemCtrlCls, "Init", ZScriptType.ForClass(optMenuItemCtrlCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            }, ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null));

        AddMethod(optMenuItemCmdCls, "Init", ZScriptType.ForClass(optMenuItemCmdCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            }, ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null), ("centered", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(optMenuItemCmdCls, "Activate", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(true);
                if (self != null && optMenuItemCls.FindField("mAction") is { } f)
                {
                    string cmd = self.GetScriptField(f).AsString();
                    GetRuntime(vm)?.ExecuteConsoleCommand(cmd);
                }
            });

        // OptionMenuSettings static fields
        AddField(optMenuSettingsCls, "mFontColorValue", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(5), readOnly: true); // CR_GOLD
        AddField(optMenuSettingsCls, "mFontColor", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(9), readOnly: true);      // CR_WHITE
        AddField(optMenuSettingsCls, "mFontColorSelection", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(6), readOnly: true); // CR_RED
        AddField(optMenuSettingsCls, "mLinespacing", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(12), readOnly: true);
    }


    private static int GetScreenWidth(ZScriptVm vm) =>
        vm.UiContext is IZScriptScreenDrawer d ? d.Width : (GetRuntime(vm)?.LastScreenWidth ?? 1920);

    private static int GetScreenHeight(ZScriptVm vm) =>
        vm.UiContext is IZScriptScreenDrawer d ? d.Height : (GetRuntime(vm)?.LastScreenHeight ?? 1080);

    private static int GetTextureIndex(ZScriptObject? texObj)
    {
        if (texObj == null) return -1;
        if (texObj.NativeHost is int idx) return idx;
        if (texObj.Class.FindField("TexIndex") is { } f) return texObj.GetScriptField(f).AsInt();
        return -1;
    }

    private static int GetTextureIndex(in ZScriptValue val) =>
        val.Kind == ZScriptRegKind.Int ? val.AsInt() : GetTextureIndex(val.RefVal as ZScriptObject);

    private static ZScriptDrawOptions ParseDtaOptions(ReadOnlySpan<ZScriptValue> tags)
    {
        var opts = ZScriptDrawOptions.Default;
        for (int i = 0; i + 1 < tags.Length; i += 2)
        {
            int tag = tags[i].AsInt();
            var val = tags[i + 1];
            switch (tag)
            {
                case DtaAlpha: opts.Alpha = (float)val.AsDouble(); break;
                case DtaVirtualWidth:
                case DtaVirtualWidthF: opts.VirtualWidth = (int)Math.Round(val.AsDouble()); break;
                case DtaVirtualHeight:
                case DtaVirtualHeightF: opts.VirtualHeight = (int)Math.Round(val.AsDouble()); break;
                case DtaKeepRatio: opts.KeepRatio = val.AsBool(); break;
                case DtaCleanNoMove1: opts.CleanNoMove1 = val.AsBool(); break;
                case DtaClean:
                case DtaCleanNoMove: opts.Clean = val.AsBool(); break;
                case DtaColorOverlay: opts.ColorOverlay = unchecked((uint)val.AsInt()); break;
                case DtaColor: opts.Color = unchecked((uint)val.AsInt()); opts.HasColor = true; break;
                case DtaFillColor: opts.FillColor = unchecked((uint)val.AsInt()); opts.HasFillColor = true; break;
                case DtaFlipX: opts.FlipX = val.AsBool(); break;
                case DtaFlipY: opts.FlipY = val.AsBool(); break;
                case DtaCenterOffset: opts.CenterOffset = val.AsBool(); break;
                case DtaCenterBottomOffset: opts.CenterBottomOffset = val.AsBool(); break;
                case DtaLeftOffset:
                case DtaLeftOffsetF: opts.LeftOffset = (int)Math.Round(val.AsDouble()); break;
                case DtaTopOffset:
                case DtaTopOffsetF: opts.TopOffset = (int)Math.Round(val.AsDouble()); break;
                case DtaDestWidth: opts.DestWidth = val.AsInt(); break;
                case DtaDestHeight: opts.DestHeight = val.AsInt(); break;
                case DtaDestWidthF: opts.DestWidthF = val.AsDouble(); break;
                case DtaDestHeightF: opts.DestHeightF = val.AsDouble(); break;
                case DtaRotate: opts.Rotate = val.AsDouble(); break;
                case DtaScaleX: opts.ScaleX = val.AsDouble(); break;
                case DtaScaleY: opts.ScaleY = val.AsDouble(); break;
                case DtaClipLeft: opts.ClipLeft = val.AsInt(); opts.HasClipRect = true; break;
                case DtaClipTop: opts.ClipTop = val.AsInt(); opts.HasClipRect = true; break;
                case DtaClipRight: opts.ClipRight = val.AsInt(); opts.HasClipRect = true; break;
                case DtaClipBottom: opts.ClipBottom = val.AsInt(); opts.HasClipRect = true; break;
                case DtaFullscreen: opts.Fullscreen = val.AsBool(); break;
                case DtaLegacyRenderStyle: opts.LegacyRenderStyle = val.AsInt(); break;
                case DtaTranslationIndex: opts.TranslationIndex = val.AsInt(); break;
            }
        }
        return opts;
    }


    private static void RegisterExtendedUiAndUtilityBindings(
        ZScriptCompiledProgram program,
        ZScriptClass fontCls, ZScriptClass hudFontCls, ZScriptClass brokenLinesCls,
        ZScriptClass dynValInterpCls, ZScriptClass bindingsCls, ZScriptClass shaderCls, ZScriptClass ppShaderCls,
        ZScriptClass netCmdCls, ZScriptClass handlerCls, ZScriptClass screenCls, ZScriptClass statusBarCls,
        ZScriptClass statusScreenCls, ZScriptClass playerInfoCls, ZScriptClass texIdCls)
    {
        // DynamicValueInterpolator
        AddMethod(dynValInterpCls, "Create", ZScriptType.ForClass(dynValInterpCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int start = args.Length > 0 ? args[0].AsInt() : 0;
                double factor = args.Length > 1 ? args[1].AsDouble() : 0.25;
                int min = args.Length > 2 ? args[2].AsInt() : 1;
                int max = args.Length > 3 ? args[3].AsInt() : 8;
                var state = new DynamicValueInterpolatorState(start, factor, min, max);
                res[0] = ZScriptValue.FromRef(dynValInterpCls.CreateInstance(vm.Thinkers.AllocateObjectId(), state));
            }, ("startval", ZScriptType.Int, ZScriptValue.Zero), ("changefactor", ZScriptType.Double, ZScriptValue.FromFloat(0.25)),
               ("minchange", ZScriptType.Int, ZScriptValue.FromInt(1)), ("maxchange", ZScriptType.Int, ZScriptValue.FromInt(8)));

        AddMethod(dynValInterpCls, "Reset", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is DynamicValueInterpolatorState s && args.Length > 0)
                    s.Reset(args[0].AsInt());
            }, ("value", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(dynValInterpCls, "Update", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is DynamicValueInterpolatorState s && args.Length > 0)
                    s.Update(args[0].AsInt());
            }, ("destvalue", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(dynValInterpCls, "GetValue", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is DynamicValueInterpolatorState s ? s.Value : 0);
            });

        // Font.GetFont & Font.BreakLines & BrokenLines & HUDFont
        AddMethod(fontCls, "GetFont", ZScriptType.ForClass(fontCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : Constants.Fonts.Small;
                if (string.IsNullOrEmpty(name)) name = Constants.Fonts.Small;
                res[0] = ZScriptValue.FromRef(fontCls.CreateInstance(0, name));
            }, ("fontname", ZScriptType.Null, null));

        AddMethod(fontCls, "BreakLines", ZScriptType.ForClass(brokenLinesCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                string text = args.Length > 0 ? args[0].AsString() : string.Empty;
                int maxWidth = args.Length > 1 ? Math.Max(16, args[1].AsInt()) : 320;
                string fontName = self?.NativeHost as string ?? Constants.Fonts.Small;
                var lines = new List<string>();
                var widths = new List<int>();
                string activeColor = string.Empty;

                void AddLine(string lineText)
                {
                    lines.Add(lineText);
                    widths.Add(MeasureZScriptTextWidth(vm, fontName, lineText));
                    activeColor = ExtractTrailingColorEscape(lineText);
                }

                foreach (string rawParagraph in text.Split('\n'))
                {
                    string para = rawParagraph.TrimEnd('\r');
                    if (para.Length == 0)
                    {
                        AddLine(string.Empty);
                        continue;
                    }

                    string candidatePara = activeColor.Length > 0 && !para.StartsWith('\x1c') ? activeColor + para : para;
                    if (MeasureZScriptTextWidth(vm, fontName, candidatePara) <= maxWidth)
                    {
                        AddLine(candidatePara);
                        continue;
                    }

                    // Word-boundary wrap matching GZDoom V_BreakLines
                    string[] words = para.Split(' ');
                    string current = activeColor;
                    bool hasWordOnLine = false;

                    for (int wIdx = 0; wIdx < words.Length; wIdx++)
                    {
                        string word = words[wIdx];
                        string next = hasWordOnLine ? current + " " + word : current + word;
                        if (MeasureZScriptTextWidth(vm, fontName, next) <= maxWidth)
                        {
                            current = next;
                            hasWordOnLine = true;
                            continue;
                        }

                        if (hasWordOnLine)
                        {
                            AddLine(current);
                            current = activeColor + word;
                            hasWordOnLine = true;
                            if (MeasureZScriptTextWidth(vm, fontName, current) <= maxWidth)
                                continue;
                        }
                        else
                        {
                            current = next;
                        }

                        // Single word exceeds maxWidth: split across lines by character width
                        string rem = current;
                        while (rem.Length > 0 && MeasureZScriptTextWidth(vm, fontName, rem) > maxWidth)
                        {
                            int cut = 1;
                            while (cut < rem.Length && MeasureZScriptTextWidth(vm, fontName, rem[..(cut + 1)]) <= maxWidth)
                                cut++;
                            AddLine(rem[..cut]);
                            rem = activeColor + rem[cut..];
                        }
                        current = rem;
                        hasWordOnLine = rem.Length > activeColor.Length;
                    }

                    if (hasWordOnLine || lines.Count == 0)
                        AddLine(current);
                }

                res[0] = ZScriptValue.FromRef(brokenLinesCls.CreateInstance(0, new BrokenLinesState(lines, widths, fontName)));
            }, ("text", ZScriptType.String, ZScriptValue.FromString(string.Empty)), ("maxlen", ZScriptType.Int, ZScriptValue.FromInt(320)));

        AddMethod(brokenLinesCls, "Count", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is BrokenLinesState b ? b.Lines.Count : 0);
            });
        AddMethod(brokenLinesCls, "StringAt", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                res[0] = ZScriptValue.FromString(self?.NativeHost is BrokenLinesState b && idx >= 0 && idx < b.Lines.Count ? b.Lines[idx] : string.Empty);
            }, ("line", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(brokenLinesCls, "StringWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                int w = self?.NativeHost is BrokenLinesState b && idx >= 0 && idx < b.Widths.Count ? b.Widths[idx] : 0;
                res[0] = ZScriptValue.FromInt(w);
            }, ("line", ZScriptType.Int, ZScriptValue.Zero));

        AddField(hudFontCls, "mFont", ZScriptType.ForClass(fontCls), ZScriptScope.Ui,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost as ZScriptObject),
            (_, self, val) => { if (self != null) self.NativeHost = val.RefVal; });

        AddMethod(hudFontCls, "Create", ZScriptType.ForClass(hudFontCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                ZScriptObject? fontObj = null;
                if (args.Length > 0)
                {
                    if (args[0].RefVal is ZScriptObject existingFont)
                    {
                        fontObj = existingFont;
                    }
                    else if (args[0].Kind is ZScriptRegKind.String or ZScriptRegKind.Int)
                    {
                        string fontName = ReadStringOrName(vm, args[0]);
                        if (!string.IsNullOrEmpty(fontName))
                            fontObj = fontCls.CreateInstance(0, fontName);
                    }
                }
                fontObj ??= GetRuntime(vm)?.SmallFontObject;
                res[0] = ZScriptValue.FromRef(hudFontCls.CreateInstance(0, fontObj));
            }, ("font", ZScriptType.Null, null), ("spacing", ZScriptType.Int, ZScriptValue.Zero),
               ("monospacing", ZScriptType.Int, ZScriptValue.Zero), ("shadowx", ZScriptType.Int, ZScriptValue.Zero), ("shadowy", ZScriptType.Int, ZScriptValue.Zero));

        // Screen.GetAspectRatio
        AddMethod(screenCls, "GetAspectRatio", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                int w = GetScreenWidth(vm);
                int h = Math.Max(1, GetScreenHeight(vm));
                res[0] = ZScriptValue.FromFloat((double)w / h);
            });

        // BaseStatusBar.GetHUDScale & MugShot helper
        AddMethod(statusBarCls, "GetHUDScale", ZScriptType.Vector2, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                double baseH = rt != null && rt.StatusBarHudHeight > 0 ? rt.StatusBarHudHeight : 200.0;
                double s = Math.Max(0.25, GetScreenHeight(vm) / baseH);
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(s, s));
            });

        var mugShotCls = EnsureClass(program, "MugShot", null, ZScriptScope.Ui, isStruct: true);
        mugShotCls.Constants["STANDARD"] = ZScriptValue.FromInt(0);
        mugShotCls.Constants["XDEATHFACE"] = ZScriptValue.FromInt(1);
        mugShotCls.Constants["ANIMATEDGODMODE"] = ZScriptValue.FromInt(2);
        mugShotCls.Constants["DISABLEGRIN"] = ZScriptValue.FromInt(4);
        mugShotCls.Constants["DISABLEOUCH"] = ZScriptValue.FromInt(8);
        mugShotCls.Constants["DISABLEPAIN"] = ZScriptValue.FromInt(16);
        mugShotCls.Constants["DISABLERAMPAGE"] = ZScriptValue.FromInt(32);
        mugShotCls.Constants["CUSTOM"] = ZScriptValue.FromInt(64);
        AddMethod(statusBarCls, "GetMugShot", ZScriptType.ForClass(texIdCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int accuracy = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 1, 9) : 5;
                int stateFlags = args.Length > 1 ? args[1].AsInt() : 0;
                string face = args.Length > 2 ? args[2].AsString() : "STF";
                if (string.IsNullOrEmpty(face)) face = "STF";
                int idx = 0;
                if (rt != null)
                {
                    var p = rt.World.Player;
                    int hp = p?.Health ?? 100;
                    int maxHp = Math.Max(1, p?.Definition.Properties.Health ?? 100);
                    int dmgLevel = hp >= maxHp ? 0 : Math.Clamp((int)((1.0 - Math.Clamp(hp / (double)maxHp, 0.0, 1.0)) * accuracy), 0, accuracy - 1);

                    if (p != null && p.Health <= 0)
                    {
                        if ((stateFlags & 1) != 0 && p.Health <= -maxHp) // XDEATHFACE
                            idx = rt.ResolveTextureHandle(face + "XDTH0");
                        if (idx <= 0)
                            idx = rt.ResolveTextureHandle(face + "DEAD0");
                    }
                    else
                    {
                        if (p != null && p.ScriptMugshotTics > 0 && !string.IsNullOrEmpty(p.ScriptMugshotState))
                            idx = ResolveScriptMugshotTexture(rt, face, p.ScriptMugshotState, dmgLevel);

                        if (idx <= 0 && p != null && (p.IsInvulnerable || p.Flags.Invulnerable()))
                        {
                            if ((stateFlags & 2) != 0) // ANIMATEDGODMODE (e.g. PB SGDSG00..42 / SGISG00..42)
                            {
                                int godLookDir = (int)((rt.World.Gametick / 17) % 3);
                                idx = rt.ResolveTextureHandle($"{face}SG{dmgLevel}{godLookDir}");
                                if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}SG{dmgLevel}1");
                                if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}SG0{godLookDir}");
                                if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}SG00");
                            }
                            if (idx <= 0)
                                idx = rt.ResolveTextureHandle(face + "GOD0");
                            if (idx <= 0)
                                idx = rt.ResolveTextureHandle("STFGOD0");
                        }

                        if (idx <= 0)
                        {
                            int lookDir = (int)((rt.World.Gametick / 35) % 3); // 0=left, 1=straight, 2=right
                            idx = rt.ResolveTextureHandle($"{face}ST{dmgLevel}{lookDir}");
                            if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}ST{dmgLevel}1");
                            if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}ST01");
                            if (idx <= 0) idx = rt.ResolveTextureHandle("STFST01");
                        }
                    }
                }
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, ("accuracy", ZScriptType.Int, ZScriptValue.FromInt(5)), ("stateflags", ZScriptType.Int, ZScriptValue.Zero),
               ("default_face", ZScriptType.String, ZScriptValue.FromString("STF")));

        // Bindings helper (backed by live Helion Config.Keys with GZDoom command translation for Gearbox & PB)
        AddMethod(bindingsCls, "GetAllKeysForCommand", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 2 || args[0].RefVal is not ZScriptArray arr) return;
                string cmd = args[1].AsString();
                arr.Clear();
                foreach (var key in FindKeysForZDoomCommand(rt, cmd))
                    arr.Push(ZScriptValue.FromInt((int)key));
            }, ("keys", ZScriptType.ForArray(ZScriptType.Int), null), ("cmd", ZScriptType.String, ZScriptValue.FromString(string.Empty)));
        AddMethod(bindingsCls, "NameAllKeys", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length == 0 || args[0].RefVal is not ZScriptArray arr || arr.Size == 0)
                {
                    res[0] = ZScriptValue.FromString(string.Empty);
                    return;
                }
                var names = new List<string>(arr.Size);
                for (int i = 0; i < arr.Size; i++)
                {
                    var key = (Helion.Window.Input.Key)arr.Get(i).AsInt();
                    names.Add(FormatKeyDisplayName(key));
                }
                res[0] = ZScriptValue.FromString(string.Join(", ", names));
            }, ("keys", ZScriptType.ForArray(ZScriptType.Int), null), ("colored", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMultiReturnMethod(bindingsCls, "GetKeysForCommand", [ZScriptType.Int, ZScriptType.Int], ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 2;
                var rt = GetRuntime(vm);
                string cmd = args.Length > 0 ? args[0].AsString() : string.Empty;
                var keys = rt != null ? FindKeysForZDoomCommand(rt, cmd) : [];
                res[0] = keys.Count > 0 ? ZScriptValue.FromInt((int)keys[0]) : ZScriptValue.Zero;
                res[1] = keys.Count > 1 ? ZScriptValue.FromInt((int)keys[1]) : ZScriptValue.Zero;
            }, ("cmd", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        // EventHandler.SendInterfaceEvent & SendNetworkBuffer
        AddMethod(handlerCls, "SendInterfaceEvent", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 2) return;
                int plr = args[0].AsInt();
                string name = ReadStringOrName(vm, args[1]);
                int a1 = args.Length > 2 ? args[2].AsInt() : 0;
                int a2 = args.Length > 3 ? args[3].AsInt() : 0;
                int a3 = args.Length > 4 ? args[4].AsInt() : 0;
                rt.Events.OnInterfaceEvent(plr, name, a1, a2, a3);
            }, ("playerNum", ZScriptType.Int, ZScriptValue.Zero), ("name", ZScriptType.String, null),
               ("arg1", ZScriptType.Int, ZScriptValue.Zero), ("arg2", ZScriptType.Int, ZScriptValue.Zero), ("arg3", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(handlerCls, "SendNetworkBuffer", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string cmd = ReadStringOrName(vm, args[0]);
                List<ZScriptValue> payload;
                if (args.Length == 2 && args[1].RefVal is ZScriptObject bufObj && bufObj.NativeHost is List<ZScriptValue> bufItems)
                {
                    payload = [.. bufItems];
                }
                else
                {
                    payload = new List<ZScriptValue>(Math.Max(0, args.Length - 1));
                    for (int i = 1; i < args.Length; i++)
                        payload.Add(args[i]);
                }
                rt.QueueNetworkCommand(rt.World.Player?.PlayerNumber ?? 0, cmd, payload);
            }, ("command", ZScriptType.Null, null));

        // NetworkCommand reader
        AddField(netCmdCls, "Command", ZScriptType.Name, ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.Command : string.Empty)), readOnly: true);
        AddField(netCmdCls, "Player", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.Player : 0), readOnly: true);
        AddMethod(netCmdCls, "ReadString", ZScriptType.String, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.ReadNext().AsString() : string.Empty); });
        AddMethod(netCmdCls, "ReadInt", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.ReadNext().AsInt() : 0); });
        AddMethod(netCmdCls, "ReadFloat", ZScriptType.Double, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.ReadNext().AsDouble() : 0.0); });
        AddMethod(netCmdCls, "ReadBool", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is ZScriptNetworkCommandBuffer b && b.ReadNext().AsBool()); });
        AddMethod(netCmdCls, "ReadName", ZScriptType.Name, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(self?.NativeHost is ZScriptNetworkCommandBuffer b ? ReadStringOrName(vm, b.ReadNext()) : string.Empty)); });
        AddMethod(netCmdCls, "EndOfStream", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is not ZScriptNetworkCommandBuffer b || b.EndOfStream); });

        // Shader & PPShader runtime bindings (GLDEFS HardwareShader PostProcess)
        static bool IsLocalPlayerInfo(ZScriptVm vm, ZScriptValue playerVal)
        {
            if (playerVal.RefVal is not ZScriptObject pObj || pObj.NativeHost is not Player p)
                return true;
            var players = GetRuntime(vm)?.World.EntityManager.Players;
            if (players == null || players.Count == 0)
                return true;
            return ReferenceEquals(p, players[0]) || p.PlayerNumber == 0;
        }

        AddMethod(shaderCls, "SetEnabled", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3 && IsLocalPlayerInfo(vm, args[0]))
                    GetRuntime(vm)?.PostProcessShaders.SetEnabled(ReadStringOrName(vm, args[1]), args[2].AsBool());
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("enable", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(shaderCls, "SetUniform1f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]))
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1f(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), (float)args[3].AsDouble());
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(shaderCls, "SetUniform2f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]) && args[3].RefVal is ZScriptVec2 v2)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform2f(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), (float)v2.X, (float)v2.Y);
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector2, null));
        AddMethod(shaderCls, "SetUniform3f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]) && args[3].RefVal is ZScriptVec3 v3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform3f(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), (float)v3.X, (float)v3.Y, (float)v3.Z);
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector3, null));
        AddMethod(shaderCls, "SetUniform1i", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]))
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1i(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), args[3].AsInt());
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(ppShaderCls, "SetEnabled", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 2)
                    GetRuntime(vm)?.PostProcessShaders.SetEnabled(ReadStringOrName(vm, args[0]), args[1].AsBool());
            },
            ("shaderName", ZScriptType.String, null), ("enable", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(ppShaderCls, "SetUniform1f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1f(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), (float)args[2].AsDouble());
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(ppShaderCls, "SetUniform2f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3 && args[2].RefVal is ZScriptVec2 v2)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform2f(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), (float)v2.X, (float)v2.Y);
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector2, null));
        AddMethod(ppShaderCls, "SetUniform3f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3 && args[2].RefVal is ZScriptVec3 v3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform3f(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), (float)v3.X, (float)v3.Y, (float)v3.Z);
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector3, null));
        AddMethod(ppShaderCls, "SetUniform1i", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1i(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), args[2].AsInt());
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Int, ZScriptValue.Zero));

        // SystemTime utility + Object.MsTimeF()
        AddMethod(program.FindClass("Object")!, "MsTimeF", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency); });

        var sysTimeCls = EnsureClass(program, "SystemTime", null, ZScriptScope.Data, isStruct: true);
        AddMethod(sysTimeCls, "Now", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()); });
        AddMethod(sysTimeCls, "Format", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString(DateTime.Now.ToString("HH:mm:ss")); },
            ("fmt", ZScriptType.String, ZScriptValue.FromString("%H:%M:%S")), ("time", ZScriptType.Int, ZScriptValue.Zero));

        // StatusScreen / DoomStatusScreen / wbstartstruct / wbplayerstruct
        var wbPlayerCls = EnsureClass(program, "wbplayerstruct", null, ZScriptScope.Ui, isStruct: true);
        AddScriptStructField(wbPlayerCls, "in", ZScriptType.Bool);
        AddScriptStructField(wbPlayerCls, "skills", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "sitems", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "ssecret", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "stime", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "fragcount", ZScriptType.Int);

        var wbStartCls = EnsureClass(program, "wbstartstruct", null, ZScriptScope.Ui, isStruct: true);
        AddScriptStructField(wbStartCls, "epsd", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "pnum", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxkills", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxitems", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxsecret", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxfrags", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "partime", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "totaltime", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "LName0", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(wbStartCls, "LName1", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(wbStartCls, "last", ZScriptType.String);
        AddScriptStructField(wbStartCls, "next", ZScriptType.String);
        AddScriptStructField(wbStartCls, "plyr", ZScriptType.ForArray(ZScriptType.ForClass(wbPlayerCls)));

        AddScriptStructField(statusScreenCls, "bcnt", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "sp_state", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "me", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_kills", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(statusScreenCls, "cnt_items", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(statusScreenCls, "cnt_secret", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(statusScreenCls, "cnt_time", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_par", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_total_time", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "wbs", ZScriptType.ForClass(wbStartCls));
        AddScriptStructField(statusScreenCls, "Plrs", ZScriptType.ForArray(ZScriptType.ForClass(wbPlayerCls)));

        AddMethod(statusScreenCls, "Start", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;

                if (args.Length > 0 && args[0].RefVal is ZScriptObject wbsObj)
                {
                    SetStructField(self, "wbs", ZScriptValue.FromRef(wbsObj));
                    if (wbsObj.Class.FindField("plyr") is { } plyrField && wbsObj.GetScriptField(plyrField).RefVal is ZScriptArray plyrArr)
                        SetStructField(self, "Plrs", ZScriptValue.FromRef(plyrArr));
                    if (wbsObj.Class.FindField("pnum") is { } pnumField)
                        SetStructField(self, "me", wbsObj.GetScriptField(pnumField));
                }

                SetStructField(self, "bcnt", ZScriptValue.Zero);
                SetStructField(self, "sp_state", ZScriptValue.FromInt(1));
                SetStructField(self, "CurState", ZScriptValue.Zero); // StatCount
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(35));
                SetStructField(self, "acceleratestage", ZScriptValue.Zero);
                SetStructField(self, "cnt_time", ZScriptValue.Zero);
                SetStructField(self, "cnt_par", ZScriptValue.Zero);
                SetStructField(self, "cnt_total_time", ZScriptValue.Zero);
                SetStructField(self, "scaleFactorX", ZScriptValue.FromFloat(1.0));
                SetStructField(self, "scaleFactorY", ZScriptValue.FromFloat(1.0));
                SetStructField(self, "wrapwidth", ZScriptValue.FromInt(320));

                var killsArr = new ZScriptArray(ZScriptType.Int);
                killsArr.Resize(8);
                SetStructField(self, "cnt_kills", ZScriptValue.FromRef(killsArr));

                var itemsArr = new ZScriptArray(ZScriptType.Int);
                itemsArr.Resize(8);
                SetStructField(self, "cnt_items", ZScriptValue.FromRef(itemsArr));

                var secretsArr = new ZScriptArray(ZScriptType.Int);
                secretsArr.Resize(8);
                SetStructField(self, "cnt_secret", ZScriptValue.FromRef(secretsArr));
            }, ("wbstartstruct", ZScriptType.ForClass(wbStartCls), null));

        AddMethod(statusScreenCls, "Ticker", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "Drawer", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;

                int curState = self.Class.FindField("CurState") is { } f ? self.GetScriptField(f).AsInt() : 0;
                string methodName = curState == 0 ? "drawStats" : "drawEL";
                var method = self.Class.FindMethod(methodName);
                if (method != null && method.NativeImpl == null)
                    vm.InvokeMethod(method, self, ReadOnlySpan<ZScriptValue>.Empty);
            });
        AddMethod(statusScreenCls, "OnEvent", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(statusScreenCls, "updateStats", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "drawStats", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "DrawName", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, args, res, out rc) => { rc = 1; res[0] = args.Length > 0 ? args[0] : ZScriptValue.Zero; });
        AddMethod(statusScreenCls, "DrawLF", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "DrawEL", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
    }

    private static int ResolveScriptMugshotTexture(ZScriptWorldRuntime rt, string face, string state, int dmgLevel)
    {
        if (state.Equals("Grin", StringComparison.OrdinalIgnoreCase) || state.Equals("EvilGrin", StringComparison.OrdinalIgnoreCase))
        {
            int idx = rt.ResolveTextureHandle($"{face}EVL{dmgLevel}0");
            if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}EVL{dmgLevel}");
            if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}EVL0");
            return idx;
        }
        if (state.Equals("SoulsphereGrin", StringComparison.OrdinalIgnoreCase))
            return rt.ResolveTextureHandle($"{face}SOL0");
        if (state.Equals("MegasphereGrin", StringComparison.OrdinalIgnoreCase))
            return rt.ResolveTextureHandle($"{face}MEG0");
        if (state.Equals("BerserkGrin", StringComparison.OrdinalIgnoreCase))
            return rt.ResolveTextureHandle($"{face}BER0");
        return 0;
    }

    private static void ParseZScriptColor(ZScriptValue val, out byte r, out byte g, out byte b)
    {
        if (val.Kind == ZScriptRegKind.String)
        {
            uint argb = ZScriptColor.Parse(val.AsString());
            r = (byte)((argb >> 16) & 0xFF);
            g = (byte)((argb >> 8) & 0xFF);
            b = (byte)(argb & 0xFF);
            return;
        }
        int c = val.AsInt();
        r = (byte)((c >> 16) & 0xFF);
        g = (byte)((c >> 8) & 0xFF);
        b = (byte)(c & 0xFF);
    }

    private static string? MapZDoomCommandToHelion(string zdoomCmd)
    {
        return zdoomCmd.Trim().ToLowerInvariant() switch
        {
            "+attack" => Constants.Input.Attack,
            "+altattack" => Constants.Input.AltAttack,
            "+use" => Constants.Input.Use,
            "+jump" => Constants.Input.Jump,
            "+crouch" => Constants.Input.Crouch,
            "+forward" => Constants.Input.Forward,
            "+back" => Constants.Input.Backward,
            "+moveleft" => Constants.Input.Left,
            "+moveright" => Constants.Input.Right,
            "+left" => Constants.Input.TurnLeft,
            "+right" => Constants.Input.TurnRight,
            "+speed" => Constants.Input.Run,
            "+strafe" => Constants.Input.Strafe,
            "weapnext" => Constants.Input.NextWeapon,
            "weapprev" => Constants.Input.PreviousWeapon,
            "slot 0" => Constants.Input.WeaponSlot0,
            "slot 1" => Constants.Input.WeaponSlot1,
            "slot 2" => Constants.Input.WeaponSlot2,
            "slot 3" => Constants.Input.WeaponSlot3,
            "slot 4" => Constants.Input.WeaponSlot4,
            "slot 5" => Constants.Input.WeaponSlot5,
            "slot 6" => Constants.Input.WeaponSlot6,
            "slot 7" => Constants.Input.WeaponSlot7,
            "slot 8" => Constants.Input.WeaponSlot8,
            "slot 9" => Constants.Input.WeaponSlot9,
            "togglemap" => Constants.Input.Automap,
            _ => null
        };
    }

    private static string MapHelionCommandToZDoom(string helionCmd)
    {
        if (string.IsNullOrEmpty(helionCmd))
            return string.Empty;
        return helionCmd switch
        {
            Constants.Input.Attack => "+attack",
            Constants.Input.AltAttack => "+altattack",
            Constants.Input.Use => "+use",
            Constants.Input.Jump => "+jump",
            Constants.Input.Crouch => "+crouch",
            Constants.Input.Forward => "+forward",
            Constants.Input.Backward => "+back",
            Constants.Input.Left => "+moveleft",
            Constants.Input.Right => "+moveright",
            Constants.Input.TurnLeft => "+left",
            Constants.Input.TurnRight => "+right",
            Constants.Input.Run => "+speed",
            Constants.Input.Strafe => "+strafe",
            Constants.Input.NextWeapon => "weapnext",
            Constants.Input.PreviousWeapon => "weapprev",
            Constants.Input.WeaponSlot0 => "slot 0",
            Constants.Input.WeaponSlot1 => "slot 1",
            Constants.Input.WeaponSlot2 => "slot 2",
            Constants.Input.WeaponSlot3 => "slot 3",
            Constants.Input.WeaponSlot4 => "slot 4",
            Constants.Input.WeaponSlot5 => "slot 5",
            Constants.Input.WeaponSlot6 => "slot 6",
            Constants.Input.WeaponSlot7 => "slot 7",
            Constants.Input.WeaponSlot8 => "slot 8",
            Constants.Input.WeaponSlot9 => "slot 9",
            Constants.Input.Automap => "togglemap",
            _ => helionCmd
        };
    }

    private static List<Helion.Window.Input.Key> FindKeysForZDoomCommand(ZScriptWorldRuntime rt, string zdoomCmd)
    {
        var results = new List<Helion.Window.Input.Key>();
        if (string.IsNullOrWhiteSpace(zdoomCmd))
            return results;

        string target = zdoomCmd.Trim();
        string? mappedHelion = MapZDoomCommandToHelion(target);
        var mappings = rt.World.Config.Keys.GetEffectiveKeyMapping();
        var keyConf = rt.World.ArchiveCollection.Definitions.KeyConf;

        for (int i = 0; i < mappings.Count; i++)
        {
            var item = mappings[i];
            if (item.Key == Helion.Window.Input.Key.Unknown)
                continue;

            bool match = item.Command.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                (mappedHelion != null && item.Command.Equals(mappedHelion, StringComparison.OrdinalIgnoreCase));

            if (!match && keyConf.Aliases.TryGetValue(item.Command.Trim(), out string? expansion) &&
                expansion.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                match = true;
            }

            if (match && !results.Contains(item.Key))
                results.Add(item.Key);
        }

        return results;
    }

    private static string FormatKeyDisplayName(Helion.Window.Input.Key key) => key switch
    {
        Helion.Window.Input.Key.Zero => "0",
        Helion.Window.Input.Key.One => "1",
        Helion.Window.Input.Key.Two => "2",
        Helion.Window.Input.Key.Three => "3",
        Helion.Window.Input.Key.Four => "4",
        Helion.Window.Input.Key.Five => "5",
        Helion.Window.Input.Key.Six => "6",
        Helion.Window.Input.Key.Seven => "7",
        Helion.Window.Input.Key.Eight => "8",
        Helion.Window.Input.Key.Nine => "9",
        Helion.Window.Input.Key.MouseLeft => "Mouse1",
        Helion.Window.Input.Key.MouseRight => "Mouse2",
        Helion.Window.Input.Key.MouseMiddle => "Mouse3",
        Helion.Window.Input.Key.MouseWheelUp => "MWheelUp",
        Helion.Window.Input.Key.MouseWheelDown => "MWheelDown",
        Helion.Window.Input.Key.AltLeft => "Alt",
        Helion.Window.Input.Key.AltRight => "RAlt",
        Helion.Window.Input.Key.ShiftLeft => "Shift",
        Helion.Window.Input.Key.ShiftRight => "RShift",
        Helion.Window.Input.Key.ControlLeft => "Ctrl",
        Helion.Window.Input.Key.ControlRight => "RCtrl",
        _ => key.ToString()
    };

    private static void RegisterExtendedUiMenuBindings2(
        ZScriptCompiledProgram program, ZScriptClass actorCls, ZScriptClass ammoCls,
        ZScriptClass staticHandlerCls, ZScriptClass statusScreenCls,
        ZScriptClass optMenuCls, ZScriptClass optMenuItemCls, ZScriptClass cvarCls,
        ZScriptClass statusBarCls, ZScriptClass fontCls, ZScriptClass screenCls,
        ZScriptClass texIdCls, ZScriptClass texManCls, ZScriptClass bindingsCls,
        ZScriptClass consoleCls)
    {
        // StaticEventHandler.Find
        var staticHandlerFindMethod = AddMethod(staticHandlerCls, "Find", ZScriptType.ForClass(staticHandlerCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string clsName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                var found = rt.Events.FindHandler(clsName);
                res[0] = found != null ? ZScriptValue.FromRef(found) : ZScriptValue.Null;
            }, ("type", ZScriptType.ForClassRef(staticHandlerCls), null));
        staticHandlerFindMethod.FastKind = ZScriptNativeMethodFastKind.EventHandlerFind;
        staticHandlerFindMethod.IsTickQuiescencePure = true;

        // StatusScreen / DoomStatusScreen enums, fields, and methods
        statusScreenCls.Constants["StatCount"] = ZScriptValue.FromInt(0);
        statusScreenCls.Constants["ShowNextLoc"] = ZScriptValue.FromInt(1);
        statusScreenCls.Constants["NoState"] = ZScriptValue.FromInt(2);
        statusScreenCls.Constants["LeavingIntermission"] = ZScriptValue.FromInt(3);

        var interFontCls = EnsureClass(program, "__InterFontHolder", null, ZScriptScope.Ui, isStruct: true);
        AddField(interFontCls, "mFont", ZScriptType.ForClass(fontCls), ZScriptScope.Ui,
            (vm, _) => GetRuntime(vm) is { } rt ? ZScriptValue.FromRef(rt.CreateFont(Constants.Fonts.LargeHud)) : ZScriptValue.Null, readOnly: true);
        AddScriptStructField(interFontCls, "mColor", ZScriptType.Int);

        var interBgCls = EnsureClass(program, "InterBackground", "Object", ZScriptScope.Ui, isStruct: false);
        AddMethod(interBgCls, "updateAnimatedBack", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None, NoOpNative);

        AddScriptStructField(statusScreenCls, "CurState", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "acceleratestage", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_pause", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "scaleFactorX", ZScriptType.Double);
        AddScriptStructField(statusScreenCls, "scaleFactorY", ZScriptType.Double);
        AddScriptStructField(statusScreenCls, "wrapwidth", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "lnametexts", ZScriptType.ForArray(ZScriptType.String));
        AddField(statusScreenCls, "mapname", ZScriptType.ForClass(interFontCls), ZScriptScope.Ui,
            (_, _) => ZScriptValue.FromRef(interFontCls.CreateInstance(0)), readOnly: true);
        AddField(statusScreenCls, "bg", ZScriptType.ForClass(interBgCls), ZScriptScope.Ui,
            (_, _) => ZScriptValue.FromRef(interBgCls.CreateInstance(0)), readOnly: true);
        AddMethod(statusScreenCls, "PlaySound", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length == 0)
                    return;
                string snd = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(snd))
                    return;
                if (self?.NativeHost is ZScriptStatusScreenHost host && host.PlaySound != null)
                    host.PlaySound(snd);
                else
                    GetRuntime(vm)?.World.SoundManager.PlayStaticSound(snd);
            }, ("snd", ZScriptType.Name, null));
        AddMethod(statusScreenCls, "StartMusic", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptStatusScreenHost host)
                    host.StartMusic?.Invoke();
                else
                    GetRuntime(vm)?.ActiveStatusScreenHost?.StartMusic?.Invoke();
            });
        AddMethod(statusScreenCls, "updateNoState", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;
                int pause = self.Class.FindField("cnt_pause") is { } pf ? self.GetScriptField(pf).AsInt() : 0;
                pause--;
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(pause));
                if (pause <= 0)
                    SetStructField(self, "CurState", ZScriptValue.FromInt(3)); // LeavingIntermission
            });
        AddMethod(statusScreenCls, "updateShowNextLoc", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;
                int pause = self.Class.FindField("cnt_pause") is { } pf ? self.GetScriptField(pf).AsInt() : 0;
                int accel = self.Class.FindField("acceleratestage") is { } af ? self.GetScriptField(af).AsInt() : 0;
                pause--;
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(pause));
                if (pause <= 0 || accel != 0)
                    SetStructField(self, "CurState", ZScriptValue.FromInt(3)); // LeavingIntermission
            });
        AddMethod(statusScreenCls, "initShowNextLoc", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;
                SetStructField(self, "acceleratestage", ZScriptValue.Zero);
                if (self.NativeHost is ZScriptStatusScreenHost host && !host.HasNextMap)
                {
                    SetStructField(self, "CurState", ZScriptValue.FromInt(3)); // LeavingIntermission
                    return;
                }
                SetStructField(self, "CurState", ZScriptValue.FromInt(1)); // ShowNextLoc
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(35 * 4));
            });

        // OptionMenu / OptionMenuItem fields & methods
        AddScriptStructField(optMenuItemCls, "mGrayCheck", ZScriptType.ForClass(cvarCls));
        AddMethod(optMenuItemCls, "DrawLabel", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, args, res, out rc) => { rc = 1; res[0] = args.Length > 0 ? args[0] : ZScriptValue.Zero; });
        AddMethod(optMenuItemCls, "GetAction", ZScriptType.Name, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string act = self != null && self.Class.FindField("mAction") is { } f ? self.GetScriptField(f).AsString() : string.Empty;
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(act));
            });
        AddMethod(optMenuCls, "OptionHeight", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(16); });

        // BaseStatusBar methods (PB_Hud_ZS + Gearbox)
        AddMethod(statusBarCls, "CheckInventory", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var p = rt?.World.Player;
                if (p == null || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string itemName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                int minAmt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(ZScriptWorldRuntime.CountScriptInventory(p, itemName) >= minAmt);
            });
        AddMethod(statusBarCls, "CheckWeaponSelected", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var p = GetRuntime(vm)?.World.Player;
                if (p?.Weapon == null || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string wName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                res[0] = ZScriptValue.FromBool(p.Weapon.Definition.IsType(wName));
            });
        AddMethod(statusBarCls, "SetClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 4) return;
                double x = args[0].AsDouble(), y = args[1].AsDouble(), w = args[2].AsDouble(), h = args[3].AsDouble();
                int flags = args.Length > 4 ? args[4].AsInt() : 0;
                double vw = Math.Max(1.0, rt.StatusBarVirtualWidthF > 0 ? rt.StatusBarVirtualWidthF : rt.StatusBarVirtualWidth);
                double vh = Math.Max(1.0, rt.StatusBarVirtualHeightF > 0 ? rt.StatusBarVirtualHeightF : rt.StatusBarVirtualHeight);
                bool manual = (flags & 0x00080000) != 0;
                if (!manual && rt.StatusBarFullscreenOffsets)
                {
                    if (x < 0) x += vw;
                    if (y < 0) y += vh;
                }
                else
                {
                    int hAlign = flags & 0x0C00;
                    int vAlign = flags & 0x0300;
                    if (hAlign == 0x0400) x += vw * 0.5;
                    else if (hAlign == 0x0800) x += vw;
                    if (vAlign == 0x0100) y += vh * 0.5;
                    else if (vAlign == 0x0200) y += vh;
                }
                double sx = drawer.Width / vw;
                double sy = drawer.Height / vh;
                double scaleX = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sx;
                double scaleY = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sy;
                double ofsX = rt.StatusBarKeepRatio ? (drawer.Width - vw * scaleX) * 0.5 : 0.0;
                double ofsY = rt.StatusBarKeepRatio ? (drawer.Height - vh * scaleY) * 0.5 : 0.0;
                drawer.SetClipRect(
                    (int)Math.Round(ofsX + x * scaleX),
                    (int)Math.Round(ofsY + y * scaleY),
                    Math.Max(0, (int)Math.Round(w * scaleX)),
                    Math.Max(0, (int)Math.Round(h * scaleY)));
            }, ("x", ZScriptType.Double, ZScriptValue.Zero), ("y", ZScriptType.Double, ZScriptValue.Zero),
               ("w", ZScriptType.Double, ZScriptValue.Zero), ("h", ZScriptType.Double, ZScriptValue.Zero),
               ("flags", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(statusBarCls, "ClearClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                    drawer.ClearClipRect();
            });
        AddMethod(statusBarCls, "DrawInventoryBar", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None, NoOpNative);
        AddMethod(statusBarCls, "IsInventoryBarVisible", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(statusBarCls, "IsInvulnerable", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var p = GetRuntime(vm)?.World.Player;
                res[0] = ZScriptValue.FromBool(p != null && (p.IsInvulnerable || p.Flags.Invulnerable()));
            });
        AddMethod(statusBarCls, "GetAirTime", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(700); });
        AddMethod(statusBarCls, "GetArmorSavePercent", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var p = GetRuntime(vm)?.World.Player;
                int pct = p != null && p.Armor > 0 && p.ArmorDefinition != null
                    ? (int)Math.Round(p.ArmorDefinition.Properties.Armor.SavePercent)
                    : 0;
                res[0] = ZScriptValue.FromInt(pct);
            });
        AddMultiReturnMethod(statusBarCls, "GetCurrentAmmo",
            [ZScriptType.ForClass(ammoCls), ZScriptType.ForClass(ammoCls)],
            ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 2;
                var rt = GetRuntime(vm);
                var p = rt?.World.Player;
                var w = p?.Weapon;
                if (rt == null || p == null || w == null)
                {
                    res[0] = ZScriptValue.Null;
                    res[1] = ZScriptValue.Null;
                    return;
                }
                string? ammo1 = !string.IsNullOrEmpty(w.Definition.Properties.Weapons.AmmoType1)
                    ? w.Definition.Properties.Weapons.AmmoType1
                    : w.Definition.Properties.Weapons.AmmoType;
                string? ammo2 = w.Definition.Properties.Weapons.AmmoType2;
                res[0] = ZScriptValue.FromRef(!string.IsNullOrEmpty(ammo1) ? rt.WrapPlayerAmmo(p, ammo1) : null);
                res[1] = ZScriptValue.FromRef(!string.IsNullOrEmpty(ammo2) ? rt.WrapPlayerAmmo(p, ammo2) : null);
            });
        AddMethod(statusBarCls, "GetInventoryIcon", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                var e = GetEntity(args[0].RefVal as ZScriptObject);
                string icon = e?.Definition.Properties.Inventory.Icon ?? string.Empty;
                int texIdx = !string.IsNullOrEmpty(icon) &&
                    (rt.World.ArchiveCollection.TextureManager.TryGet(icon, ResourceNamespace.Sprites, out var tex) ||
                     rt.World.ArchiveCollection.TextureManager.TryGet(icon, ResourceNamespace.Graphics, out tex) ||
                     rt.World.ArchiveCollection.TextureManager.TryGet(icon, ResourceNamespace.Global, out tex))
                    ? tex.Index
                    : 0;
                res[0] = ZScriptValue.FromRef(rt.CreateTextureId(texIdx));
            });

        // Font, Screen, TexMan, Bindings, Console methods
        AddMethod(fontCls, "FindFontColor", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string colorName = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                int idx = MapStandardFontColorName(colorName);
                if (idx < 0)
                {
                    var rt = GetRuntime(vm);
                    idx = rt != null ? rt.ResolveCustomFontColorIndex(colorName) : -1;
                }
                res[0] = ZScriptValue.FromInt(idx >= 0 ? idx : 11);
            }, ("name", ZScriptType.Null, null));
        AddMethod(fontCls, "GetGlyphHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string fontName = self?.NativeHost as string ?? Constants.Fonts.Small;
                res[0] = ZScriptValue.FromInt(GetZScriptFontHeight(vm, fontName));
            });

        AddMultiReturnMethod(screenCls, "GetViewWindow",
            [ZScriptType.Int, ZScriptType.Int, ZScriptType.Int, ZScriptType.Int],
            ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 4;
                var drawer = vm.UiContext as IZScriptScreenDrawer;
                res[0] = ZScriptValue.Zero;
                res[1] = ZScriptValue.Zero;
                res[2] = ZScriptValue.FromInt(drawer?.Width ?? 1280);
                res[3] = ZScriptValue.FromInt(drawer?.Height ?? 720);
            });
        AddMultiReturnMethod(screenCls, "VirtualToRealCoords",
            [ZScriptType.Vector2, ZScriptType.Vector2],
            ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 2;
                var drawer = vm.UiContext as IZScriptScreenDrawer;
                double sw = drawer?.Width ?? 1280.0;
                double sh = drawer?.Height ?? 720.0;
                var pos = args.Length > 0 && args[0].RefVal is ZScriptVec2 p ? p : new ZScriptVec2(0, 0);
                var sz = args.Length > 1 && args[1].RefVal is ZScriptVec2 s ? s : new ZScriptVec2(640, 400);
                var vsz = args.Length > 2 && args[2].RefVal is ZScriptVec2 v ? v : new ZScriptVec2(640, 400);
                double sx = vsz.X > 0 ? sw / vsz.X : 1.0;
                double sy = vsz.Y > 0 ? sh / vsz.Y : 1.0;
                // Preserve 4:3 pillarboxed aspect ratio when virtual resolution is classic 4:3/16:10 on widescreen
                double targetW = sw;
                double targetH = sh;
                double offX = 0.0;
                double offY = 0.0;
                if (vsz.X > 0 && vsz.Y > 0)
                {
                    double virtualAspect = (vsz.X == 640 && vsz.Y == 400) || (vsz.X == 320 && vsz.Y == 200)
                        ? 4.0 / 3.0
                        : vsz.X / vsz.Y;
                    double screenAspect = sw / Math.Max(1.0, sh);
                    if (screenAspect > virtualAspect + 0.01)
                    {
                        targetW = sh * virtualAspect;
                        offX = (sw - targetW) * 0.5;
                    }
                    else if (screenAspect < virtualAspect - 0.01)
                    {
                        targetH = sw / virtualAspect;
                        offY = (sh - targetH) * 0.5;
                    }
                    sx = targetW / vsz.X;
                    sy = targetH / vsz.Y;
                }
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(offX + pos.X * sx, offY + pos.Y * sy));
                res[1] = ZScriptValue.FromRef(new ZScriptVec2(sz.X * sx, sz.Y * sy));
            });

        AddMethod(texManCls, "CheckRealHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length > 0 && args[0].RefVal is ZScriptObject to && to.NativeHost is int texIdx && texIdx > 0)
                {
                    var tex = rt.World.ArchiveCollection.TextureManager.GetTexture(texIdx);
                    res[0] = ZScriptValue.FromInt(tex.Image?.Height ?? 16);
                }
                else res[0] = ZScriptValue.FromInt(16);
            });

        AddMethod(bindingsCls, "GetBinding", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromString(string.Empty);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                var targetKey = (Helion.Window.Input.Key)args[0].AsInt();
                if (targetKey == Helion.Window.Input.Key.Unknown) return;
                var mappings = rt.World.Config.Keys.GetEffectiveKeyMapping();
                for (int i = 0; i < mappings.Count; i++)
                {
                    if (mappings[i].Key == targetKey)
                    {
                        res[0] = ZScriptValue.FromString(MapHelionCommandToZDoom(mappings[i].Command));
                        return;
                    }
                }
            }, ("key", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(consoleCls, "MidPrint", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static, NoOpNative);
    }

    private static int MapStandardFontColorName(string name) => name.ToLowerInvariant() switch
    {
        "brick" => 0,
        "tan" => 1,
        "gray" or "grey" => 2,
        "green" => 3,
        "brown" => 4,
        "gold" => 5,
        "red" => 6,
        "blue" => 7,
        "orange" => 8,
        "white" => 9,
        "yellow" => 10,
        "untranslated" => 11,
        "black" => 12,
        "lightblue" => 13,
        "cream" => 14,
        "olive" => 15,
        "darkgreen" => 16,
        "darkred" => 17,
        "darkbrown" => 18,
        "purple" => 20,
        "darkgray" or "darkgrey" => 21,
        "cyan" => 22,
        _ => -1
    };
}
