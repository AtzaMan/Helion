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
    private static void RegisterSystemBindings(
        ZScriptClass cvarCls, ZScriptClass consoleCls, ZScriptClass quatCls,
        ZScriptClass texIdCls, ZScriptClass texManCls, ZScriptClass canvasCls, ZScriptClass wadsCls,
        ZScriptClass fontCls, ZScriptClass shape2DCls, ZScriptClass shape2DTransformCls, ZScriptClass stringTableCls)
    {
        var findCvarMethod = AddMethod(cvarCls, "FindCVar", ZScriptType.ForClass(cvarCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length > 0)
                {
                    if (args[0].Kind == ZScriptRegKind.Int)
                    {
                        var wrapper = rt.FindCVarWrapperByNameId((int)args[0].IntVal, cvarCls, out var foundCvar);
                        if (vm.TraceTickPurity)
                            vm.RecordTraceCVarRead(foundCvar);
                        res[0] = ZScriptValue.FromRef(wrapper);
                        return;
                    }
                    string name = ReadStringOrName(vm, args[0]);
                    if (rt.TryGetCVar(name, out var cvar))
                    {
                        if (vm.TraceTickPurity)
                            vm.RecordTraceCVarRead(cvar);
                        if (cvar.CachedWrapper == null || cvar.CachedWrapper.IsDestroyed || !ReferenceEquals(cvar.CachedWrapper.Class, cvarCls))
                            cvar.CachedWrapper = cvarCls.CreateInstance(0, cvar);
                        res[0] = ZScriptValue.FromRef(cvar.CachedWrapper);
                        return;
                    }
                }
                if (vm.TraceTickPurity)
                    vm.RecordTraceCVarRead(null);
                res[0] = ZScriptValue.Null;
            }, ("name", ZScriptType.Null, null));
        findCvarMethod.IsTickQuiescencePure = true;
        findCvarMethod.FastKind = ZScriptNativeMethodFastKind.CVarFindCVar;

        AddMethod(cvarCls, "GetCVar", ZScriptType.ForClass(cvarCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetCVar(name, out var cvar))
                {
                    if (vm.TraceTickPurity)
                        vm.RecordTraceCVarRead(cvar);
                    if (cvar.CachedWrapper == null || cvar.CachedWrapper.IsDestroyed || !ReferenceEquals(cvar.CachedWrapper.Class, cvarCls))
                        cvar.CachedWrapper = cvarCls.CreateInstance(0, cvar);
                    res[0] = ZScriptValue.FromRef(cvar.CachedWrapper);
                }
                else
                {
                    if (vm.TraceTickPurity)
                        vm.RecordTraceCVarRead(null);
                    res[0] = ZScriptValue.Null;
                }
            }, ("name", ZScriptType.Null, null), ("player", ZScriptType.Null, null)).IsTickQuiescencePure = true;

        var cvarGetInt = AddMethod(cvarCls, "GetInt", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var cv = self?.NativeHost as ZScriptCVar;
                if (vm.TraceTickPurity && cv != null) vm.RecordTraceCVarRead(cv);
                res[0] = ZScriptValue.FromInt(cv?.IntValue ?? 0);
            });
        cvarGetInt.IsTickQuiescencePure = true;
        cvarGetInt.FastKind = ZScriptNativeMethodFastKind.CVarGetInt;
        var cvarGetBool = AddMethod(cvarCls, "GetBool", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var cv = self?.NativeHost as ZScriptCVar;
                if (vm.TraceTickPurity && cv != null) vm.RecordTraceCVarRead(cv);
                res[0] = ZScriptValue.FromBool(cv?.BoolValue ?? false);
            });
        cvarGetBool.IsTickQuiescencePure = true;
        cvarGetBool.FastKind = ZScriptNativeMethodFastKind.CVarGetBool;
        var cvarGetFloat = AddMethod(cvarCls, "GetFloat", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var cv = self?.NativeHost as ZScriptCVar;
                if (vm.TraceTickPurity && cv != null) vm.RecordTraceCVarRead(cv);
                res[0] = ZScriptValue.FromFloat(cv?.FloatValue ?? 0.0);
            });
        cvarGetFloat.IsTickQuiescencePure = true;
        cvarGetFloat.FastKind = ZScriptNativeMethodFastKind.CVarGetFloat;
        AddMethod(cvarCls, "GetString", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var cv = self?.NativeHost as ZScriptCVar;
                if (vm.TraceTickPurity && cv != null) vm.RecordTraceCVarRead(cv);
                res[0] = ZScriptValue.FromString(cv?.StringValue ?? string.Empty);
            }).IsTickQuiescencePure = true;
        AddMethod(cvarCls, "SetInt", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetInt(args[0].AsInt()); }, ("val", ZScriptType.Int, null));
        AddMethod(cvarCls, "SetBool", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetBool(args[0].AsBool()); }, ("val", ZScriptType.Bool, null));
        AddMethod(cvarCls, "SetFloat", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetFloat(args[0].AsDouble()); }, ("val", ZScriptType.Double, null));
        AddMethod(cvarCls, "SetString", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetString(args[0].AsString()); }, ("val", ZScriptType.String, null));
        AddMethod(cvarCls, "ResetToDefault", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; (self?.NativeHost as ZScriptCVar)?.ResetToDefault(); });
        AddMethod(cvarCls, "GetDefaultInt", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCVar)?.DefaultIntValue ?? 0); });
        AddMethod(cvarCls, "GetDefaultBool", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool((self?.NativeHost as ZScriptCVar)?.DefaultBoolValue ?? false); });
        AddMethod(cvarCls, "GetDefaultFloat", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat((self?.NativeHost as ZScriptCVar)?.DefaultFloatValue ?? 0.0); });
        AddMethod(cvarCls, "GetDefaultString", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString((self?.NativeHost as ZScriptCVar)?.DefaultValue ?? string.Empty); });

        AddMethod(consoleCls, "Printf", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length == 0) return;
                string msg = args.Length == 1
                    ? args[0].AsString()
                    : ZScriptVm.FormatZScriptString(args[0].AsString(), args[1..]);
                if (vm.PrintHandler != null) vm.PrintHandler(msg);
                else HelionLog.Info($"[ZScript] {msg}");
            }, ("fmt", ZScriptType.String, null));

        AddMethod(quatCls, "FromAngles", ZScriptType.Quat, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                double yaw = args.Length > 0 ? args[0].AsDouble() : 0;
                double pitch = args.Length > 1 ? args[1].AsDouble() : 0;
                double roll = args.Length > 2 ? args[2].AsDouble() : 0;
                res[0] = ZScriptValue.FromRef(ZScriptQuat.FromAngles(yaw, pitch, roll));
            }, ("yaw", ZScriptType.Double, null), ("pitch", ZScriptType.Double, null), ("roll", ZScriptType.Double, null));

        AddMethod(stringTableCls, "Localize", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string key = args.Length > 0 ? args[0].AsString() : string.Empty;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromString(rt != null ? rt.World.ArchiveCollection.Language.GetMessage(key) : key);
            }, ("val", ZScriptType.String, null));

        // TextureId & TexMan
        AddScriptStructField(texIdCls, "TexIndex", ZScriptType.Int);
        AddMethod(texIdCls, "IsValid", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetTextureIndex(self) > 0); });
        AddMethod(texIdCls, "IsNull", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetTextureIndex(self) <= 0); });
        AddMethod(texIdCls, "SetNull", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self != null)
                {
                    self.NativeHost = 0;
                    SetStructField(self, "TexIndex", ZScriptValue.FromInt(0));
                }
            });

        texManCls.Constants["Type_Any"] = ZScriptValue.FromInt(0);
        texManCls.Constants["Type_Wall"] = ZScriptValue.FromInt(1);
        texManCls.Constants["Type_Flat"] = ZScriptValue.FromInt(2);
        texManCls.Constants["Type_Sprite"] = ZScriptValue.FromInt(3);
        texManCls.Constants["Type_WallPatch"] = ZScriptValue.FromInt(4);
        texManCls.Constants["Type_Build"] = ZScriptValue.FromInt(5);
        texManCls.Constants["Type_SkinSprite"] = ZScriptValue.FromInt(6);
        texManCls.Constants["Type_Decal"] = ZScriptValue.FromInt(7);
        texManCls.Constants["Type_MiscPatch"] = ZScriptValue.FromInt(8);
        texManCls.Constants["Type_FontChar"] = ZScriptValue.FromInt(9);
        texManCls.Constants["Type_Override"] = ZScriptValue.FromInt(10);
        texManCls.Constants["Type_FirstDefined"] = ZScriptValue.FromInt(11);
        texManCls.Constants["TryAny"] = ZScriptValue.FromInt(1);
        texManCls.Constants["DontCreate"] = ZScriptValue.FromInt(2);
        texManCls.Constants["UseTexture"] = ZScriptValue.FromInt(0);

        AddMethod(texManCls, "CheckForTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? args[0].AsString() : string.Empty;
                var rt = GetRuntime(vm);
                int idx = rt != null ? rt.ResolveTextureHandle(name) : 0;
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, ("name", ZScriptType.String, null), ("usetype", ZScriptType.Int, ZScriptValue.FromInt(0)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0))).FastKind = ZScriptNativeMethodFastKind.TexManCheckForTexture;

        AddMethod(texManCls, "GetName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int idx = args.Length > 0 ? GetTextureIndex(args[0]) : 0;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromString(rt != null && rt.TryGetTextureName(idx, out string name) ? name : string.Empty);
            }, ("tex", ZScriptType.Null, null));

        AddMultiReturnMethod(texManCls, "GetSize", [ZScriptType.Int, ZScriptType.Int], ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 2;
                int w = 0, h = 0;
                int idx = args.Length > 0 ? GetTextureIndex(args[0]) : 0;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetTextureInfo(idx, out string _, out int tw, out int th))
                {
                    w = tw;
                    h = th;
                }
                res[0] = ZScriptValue.FromInt(w);
                res[1] = ZScriptValue.FromInt(h);
            }, ("tex", ZScriptType.Null, null));

        AddMethod(texManCls, "GetScaledSize", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                double w = 0, h = 0;
                int idx = args.Length > 0 ? GetTextureIndex(args[0]) : 0;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetTextureInfo(idx, out string _, out int tw, out int th))
                {
                    w = tw;
                    h = th;
                }
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(w, h));
            }, ("tex", ZScriptType.Null, null));

        AddMethod(texManCls, "GetCanvas", ZScriptType.ForClass(canvasCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? args[0].AsString() : string.Empty;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.GetCanvas(name));
            }, ("texture", ZScriptType.String, null));

        // Canvas bindings (ANIMDEFS CanvasTexture)
        AddMethod(canvasCls, "GetWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCanvas)?.Width ?? 0); });
        AddMethod(canvasCls, "GetHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCanvas)?.Height ?? 0); });
        AddMethod(canvasCls, "Clear", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptCanvas canvas && args.Length >= 5)
                {
                    canvas.LastClearColor = unchecked((uint)args[4].AsInt());
                    canvas.HasBeenCleared = true;
                }
            }, ("x", ZScriptType.Int, null), ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null),
               ("h", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("palcolor", ZScriptType.Int, ZScriptValue.FromInt(-1)));
        AddMethod(canvasCls, "Dim", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, _, out rc) => { rc = 0; },
            ("col", ZScriptType.Color, null), ("amount", ZScriptType.Double, null),
            ("x", ZScriptType.Int, null), ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null), ("h", ZScriptType.Int, null));
        AddMethod(canvasCls, "DrawLine", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, _, out rc) => { rc = 0; },
            ("x0", ZScriptType.Int, null), ("y0", ZScriptType.Int, null), ("x1", ZScriptType.Int, null),
            ("y1", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("alpha", ZScriptType.Int, ZScriptValue.FromInt(255)));
        AddMethod(canvasCls, "DrawTexture", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.VarArg,
            (_, _, _, _, out rc) => { rc = 0; },
            ("tex", ZScriptType.Null, null), ("animate", ZScriptType.Bool, null), ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));
        AddMethod(canvasCls, "DrawText", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.VarArg,
            (_, _, _, _, out rc) => { rc = 0; },
            ("font", ZScriptType.Null, null), ("normalcolor", ZScriptType.Int, null),
            ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("text", ZScriptType.String, null));

        // Wads lump-query static class (clearscope)
        wadsCls.Constants["AnyNamespace"] = ZScriptValue.FromInt(-1);
        wadsCls.Constants["GlobalNamespace"] = ZScriptValue.FromInt(0);
        wadsCls.Constants["SpriteNamespace"] = ZScriptValue.FromInt(1);
        wadsCls.Constants["FlatNamespace"] = ZScriptValue.FromInt(2);
        wadsCls.Constants["ColorMapNamespace"] = ZScriptValue.FromInt(3);
        wadsCls.Constants["ACSNamespace"] = ZScriptValue.FromInt(4);
        wadsCls.Constants["NewTextureNamespace"] = ZScriptValue.FromInt(5);
        wadsCls.Constants["StrifeVoicesNamespace"] = ZScriptValue.FromInt(6);
        wadsCls.Constants["HiResNamespace"] = ZScriptValue.FromInt(7);
        wadsCls.Constants["VoxelsNamespace"] = ZScriptValue.FromInt(8);
        wadsCls.Constants["ns_any"] = ZScriptValue.FromInt(-1);
        wadsCls.Constants["ns_global"] = ZScriptValue.FromInt(0);
        wadsCls.Constants["ns_sprites"] = ZScriptValue.FromInt(1);
        wadsCls.Constants["ns_flats"] = ZScriptValue.FromInt(2);
        wadsCls.Constants["ns_colormaps"] = ZScriptValue.FromInt(3);
        wadsCls.Constants["ns_acslibrary"] = ZScriptValue.FromInt(4);
        wadsCls.Constants["ns_newtextures"] = ZScriptValue.FromInt(5);
        wadsCls.Constants["ns_strifevoices"] = ZScriptValue.FromInt(6);
        wadsCls.Constants["ns_hires"] = ZScriptValue.FromInt(7);
        wadsCls.Constants["ns_voxels"] = ZScriptValue.FromInt(8);

        AddMethod(wadsCls, "FindLump", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(name)) return;
                int startLump = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                int ns = args.Length > 2 ? args[2].AsInt() : 0;
                res[0] = ZScriptValue.FromInt(rt.FindWadLumpCached(name, startLump, ns, MatchesWadNamespace));
            }, ("name", ZScriptType.Null, null), ("startlump", ZScriptType.Int, ZScriptValue.Zero), ("ns", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(wadsCls, "FindLumpFullName", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]).Replace('\\', '/');
                int startLump = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                bool noExt = args.Length > 2 && args[2].AsBool();
                res[0] = ZScriptValue.FromInt(rt.FindWadLumpFullNameCached(name, startLump, noExt));
            }, ("name", ZScriptType.Null, null), ("startlump", ZScriptType.Int, ZScriptValue.Zero), ("noext", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(wadsCls, "CheckNumForName", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]);
                int ns = args.Length > 1 ? args[1].AsInt() : 0;
                var entries = rt.GetAllArchiveEntries();
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    var e = entries[i];
                    if (!MatchesWadNamespace(e.Namespace, ns))
                        continue;
                    if (e.Path.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        res[0] = ZScriptValue.FromInt(i);
                        return;
                    }
                }
            }, ("name", ZScriptType.Null, null), ("ns", ZScriptType.Int, ZScriptValue.Zero),
               ("wadnum", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("exact", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(wadsCls, "CheckNumForFullName", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]).Replace('\\', '/');
                var entries = rt.GetAllArchiveEntries();
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (entries[i].Path.FullPath.Replace('\\', '/').Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        res[0] = ZScriptValue.FromInt(i);
                        return;
                    }
                }
            }, ("name", ZScriptType.Null, null));

        AddMethod(wadsCls, "ReadLump", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromString(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].ReadDataAsString()
                    : string.Empty);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetLumpName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromString(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].Path.Name
                    : string.Empty);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetLumpFullName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromString(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].Path.FullPath
                    : string.Empty);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetLumpLength", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromInt(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].ReadData().Length
                    : 0);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetNumLumps", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetRuntime(vm)?.GetAllArchiveEntries().Count ?? 0);
            });

        // Font constants & metrics (clearscope)
        string[] crNames =
        [
            "CR_BRICK", "CR_TAN", "CR_GRAY", "CR_GREEN", "CR_BROWN", "CR_GOLD", "CR_RED",
            "CR_BLUE", "CR_ORANGE", "CR_WHITE", "CR_YELLOW", "CR_UNTRANSLATED", "CR_BLACK",
            "CR_LIGHTBLUE", "CR_CREAM", "CR_OLIVE", "CR_DARKGREEN", "CR_DARKRED", "CR_DARKBROWN",
            "CR_PURPLE", "CR_DARKGRAY", "CR_CYAN", "CR_ICE", "CR_FIRE", "CR_SAPPHIRE", "CR_TEAL"
        ];
        for (int i = 0; i < crNames.Length; i++)
            fontCls.Constants[crNames[i]] = ZScriptValue.FromInt(i);

        AddMethod(fontCls, "GetHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string fName = self?.NativeHost as string ?? Constants.Fonts.Small;
                res[0] = ZScriptValue.FromInt(GetZScriptFontHeight(vm, fName));
            });

        AddMethod(fontCls, "StringWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                string fName = self?.NativeHost as string ?? Constants.Fonts.Small;
                string text = args.Length > 0 ? args[0].AsString() : string.Empty;
                res[0] = ZScriptValue.FromInt(MeasureZScriptTextWidth(vm, fName, text));
            }, ("code", ZScriptType.String, null));

        AddMethod(fontCls, "FindFont", ZScriptType.ForClass(fontCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string fName = args.Length > 0 ? ReadStringOrName(vm, args[0]) : Constants.Fonts.Small;
                var rt = GetRuntime(vm);
                if (rt != null)
                {
                    // Return font handle if built-in alias or loaded via FON2 / FON1 / FONTDEFS
                    bool known = fName.Equals("smallfont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("newsmallfont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("bigfont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("confont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("newconsolefont", StringComparison.OrdinalIgnoreCase)
                        || rt.World.ArchiveCollection.GetFont(fName) != null;
                    res[0] = ZScriptValue.FromRef(rt.CreateFont(known ? fName : Constants.Fonts.Small));
                }
                else
                {
                    res[0] = ZScriptValue.Null;
                }
            }, ("fontname", ZScriptType.Null, null));

        // Shape2DTransform & Shape2D (clearscope)
        AddMethod(shape2DTransformCls, "Clear", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; (self?.NativeHost as ZScriptShape2DTransform)?.Clear(); });
        AddMethod(shape2DTransformCls, "Scale", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2DTransform t && args.Length > 0 && args[0].RefVal is ZScriptVec2 s)
                    t.Scale(s.X, s.Y);
            }, ("vec", ZScriptType.Vector2, null));
        AddMethod(shape2DTransformCls, "Rotate", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2DTransform t && args.Length > 0)
                    t.Rotate(args[0].AsDouble());
            }, ("angle", ZScriptType.Double, null));
        AddMethod(shape2DTransformCls, "Translate", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2DTransform t && args.Length > 0 && args[0].RefVal is ZScriptVec2 d)
                    t.Translate(d.X, d.Y);
            }, ("vec", ZScriptType.Vector2, null));

        shape2DCls.Constants["C_Verts"] = ZScriptValue.FromInt(ZScriptShape2D.ClearVerts);
        shape2DCls.Constants["C_Coords"] = ZScriptValue.FromInt(ZScriptShape2D.ClearCoords);
        shape2DCls.Constants["C_Indices"] = ZScriptValue.FromInt(ZScriptShape2D.ClearIndices);

        AddMethod(shape2DCls, "PushVertex", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh && args.Length > 0 && args[0].RefVal is ZScriptVec2 v)
                    sh.Vertices.Add((v.X, v.Y));
            }, ("v", ZScriptType.Vector2, null));

        AddMethod(shape2DCls, "PushCoord", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh && args.Length > 0 && args[0].RefVal is ZScriptVec2 v)
                    sh.Coords.Add((v.X, v.Y));
            }, ("c", ZScriptType.Vector2, null));

        AddMethod(shape2DCls, "PushTriangle", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh && args.Length >= 3)
                    sh.Triangles.Add((args[0].AsInt(), args[1].AsInt(), args[2].AsInt()));
            }, ("a", ZScriptType.Int, null), ("b", ZScriptType.Int, null), ("c", ZScriptType.Int, null));

        AddMethod(shape2DCls, "Clear", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh)
                    sh.Clear(args.Length > 0 ? args[0].AsInt() : 7);
            }, ("which", ZScriptType.Int, ZScriptValue.FromInt(7)));

        AddMethod(shape2DCls, "SetTransform", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh)
                    sh.Transform = args.Length > 0 && args[0].RefVal is ZScriptObject tObj ? tObj.NativeHost as ZScriptShape2DTransform : null;
            }, ("transform", ZScriptType.ForClass(shape2DTransformCls), null));
    }


    private static bool MatchesWadNamespace(ResourceNamespace entryNs, int zdoomNs) => zdoomNs switch
    {
        -1 => true,
        0 => entryNs is ResourceNamespace.Global or ResourceNamespace.Undefined or ResourceNamespace.Textures
            or ResourceNamespace.Graphics or ResourceNamespace.Sounds or ResourceNamespace.Music or ResourceNamespace.Fonts,
        1 => entryNs == ResourceNamespace.Sprites,
        2 => entryNs == ResourceNamespace.Flats,
        3 => entryNs == ResourceNamespace.Colormaps,
        4 => entryNs == ResourceNamespace.ACS,
        5 => entryNs == ResourceNamespace.Textures,
        7 => entryNs is ResourceNamespace.Textures or ResourceNamespace.Graphics or ResourceNamespace.Sprites,
        8 => entryNs == ResourceNamespace.Voxels,
        _ => true
    };


    private static void RegisterExtendedSystemBindings2(
        ZScriptCompiledProgram program, ZScriptClass netCmdCls, out ZScriptClass teamCls)
    {
        // Dictionary (GZDoom string->string JSON map used by Gearbox weapon order storage)
        var dictCls = EnsureClass(program, "Dictionary", "Object", ZScriptScope.Data, isStruct: false);
        AddMethod(dictCls, "Create", ZScriptType.ForClass(dictCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromRef(dictCls.CreateInstance(0, new Dictionary<string, string>(StringComparer.Ordinal)));
            });
        AddMethod(dictCls, "FromString", ZScriptType.ForClass(dictCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                string raw = args.Length > 0 ? args[0].AsString() : string.Empty;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in doc.RootElement.EnumerateObject())
                            {
                                map[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                                    ? (prop.Value.GetString() ?? string.Empty)
                                    : prop.Value.GetRawText();
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed JSON and start with empty dictionary
                    }
                }
                res[0] = ZScriptValue.FromRef(dictCls.CreateInstance(0, map));
            }, ("s", ZScriptType.String, ZScriptValue.FromString(string.Empty)));
        AddMethod(dictCls, "ToString", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                if (self?.NativeHost is not Dictionary<string, string> map || map.Count == 0)
                {
                    res[0] = ZScriptValue.FromString("{}");
                    return;
                }
                using var ms = new System.IO.MemoryStream();
                using (var writer = new Utf8JsonWriter(ms))
                {
                    writer.WriteStartObject();
                    foreach (var kv in map)
                        writer.WriteString(kv.Key, kv.Value ?? string.Empty);
                    writer.WriteEndObject();
                }
                res[0] = ZScriptValue.FromString(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
            });
        AddMethod(dictCls, "At", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                string key = args.Length > 0 ? args[0].AsString() : string.Empty;
                res[0] = ZScriptValue.FromString(self?.NativeHost is Dictionary<string, string> map && map.TryGetValue(key, out var val) ? val : string.Empty);
            }, ("key", ZScriptType.String, null));
        AddMethod(dictCls, "Insert", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self == null || args.Length < 2) return;
                if (self.NativeHost is not Dictionary<string, string> map)
                {
                    map = new Dictionary<string, string>(StringComparer.Ordinal);
                    self.NativeHost = map;
                }
                map[args[0].AsString()] = args[1].AsString();
            }, ("key", ZScriptType.String, null), ("value", ZScriptType.String, null));
        AddMethod(dictCls, "Remove", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is Dictionary<string, string> map && args.Length > 0)
                    map.Remove(args[0].AsString());
            }, ("key", ZScriptType.String, null));
        AddMethod(dictCls, "CheckKey", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(self?.NativeHost is Dictionary<string, string> map && args.Length > 0 && map.ContainsKey(args[0].AsString()));
            }, ("key", ZScriptType.String, null));

        // NetworkBuffer (paired with NetworkCommand & EventHandler.SendNetworkBuffer)
        var netBufCls = EnsureClass(program, "NetworkBuffer", "Object", ZScriptScope.Data, isStruct: false);
        static List<ZScriptValue> GetOrCreateBufList(ZScriptObject obj)
        {
            if (obj.NativeHost is List<ZScriptValue> list) return list;
            list = [];
            obj.NativeHost = list;
            return list;
        }
        AddMethod(netBufCls, "AddString", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromString(args[0].AsString())); });
        AddMethod(netBufCls, "AddInt", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromInt(args[0].AsInt())); });
        AddMethod(netBufCls, "AddFloat", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromFloat(args[0].AsDouble())); });
        AddMethod(netBufCls, "AddBool", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromBool(args[0].AsBool())); });
        AddMethod(netBufCls, "AddName", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromString(ReadStringOrName(vm, args[0]))); });
        AddMethod(netBufCls, "AddStringArray", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self == null || args.Length == 0 || args[0].RefVal is not ZScriptArray arr) return;
                var clone = new ZScriptArray(ZScriptType.String);
                for (int i = 0; i < arr.Size; i++)
                    clone.Push(ZScriptValue.FromString(arr.Get(i).AsString()));
                GetOrCreateBufList(self).Add(ZScriptValue.FromRef(clone));
            });
        AddMethod(netCmdCls, "ReadStringArray", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not ZScriptNetworkCommandBuffer b || args.Length == 0 || args[0].RefVal is not ZScriptArray outArr)
                    return;
                var next = b.ReadNext();
                if (next.RefVal is ZScriptArray srcArr)
                {
                    for (int i = 0; i < srcArr.Size; i++)
                        outArr.Push(ZScriptValue.FromString(srcArr.Get(i).AsString()));
                }
            });

        teamCls = EnsureClass(program, "Team", "Object", ZScriptScope.Data, isStruct: false);
        AddMethod(teamCls, "GetTextColor", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(11); }); // Font.CR_UNTRANSLATED

    }
}
