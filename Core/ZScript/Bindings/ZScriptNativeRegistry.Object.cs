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
    private static void RegisterObjectBindings(
        ZScriptClass objCls, ZScriptClass levelCls, ZScriptClass gameInfoCls,
        ZScriptClass playerInfoCls, ZScriptClass statusBarCls, ZScriptClass fontCls)
    {
        AddField(objCls, "level", ZScriptType.ForClass(levelCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.LevelObject), readOnly: true).IsTickQuiescencePure = true;
        AddField(objCls, "gameinfo", ZScriptType.ForClass(gameInfoCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GameInfoObject), readOnly: true);
        AddField(objCls, "players", ZScriptType.ForArray(ZScriptType.ForClass(playerInfoCls)), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetPlayersArray()), readOnly: true);
        AddField(objCls, "playeringame", ZScriptType.ForArray(ZScriptType.Bool), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetPlayerInGameArray()), readOnly: true);
        AddField(objCls, "multiplayer", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "deathmatch", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "skill", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(0, (int)(GetRuntime(vm)?.World.SkillLevel ?? Helion.Maps.Shared.SkillLevel.Medium) - 1)), readOnly: true);
        AddField(objCls, "automapactive", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "menuactive", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCurrentMenu() is { NativeHost: string mn } && !string.IsNullOrEmpty(mn) ? 1 : 0), readOnly: true);
        AddField(objCls, "gamestate", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromInt(0), readOnly: true); // GS_LEVEL
        AddField(objCls, "screenblocks", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) =>
            {
                var rt = GetRuntime(vm);
                return ZScriptValue.FromInt(rt != null && rt.TryGetCVar("screenblocks", out var cv) ? cv.IntValue : 11);
            }, readOnly: true);
        AddField(objCls, "statusbar", ZScriptType.ForClass(statusBarCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.StatusBarObject), readOnly: true);
        AddField(objCls, "gametic", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.Gametick ?? 0), readOnly: true);
        AddField(objCls, "consoleplayer", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromInt(0), readOnly: true).IsTickQuiescencePure = true;
        AddField(objCls, "globalfreeze", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.GlobalFreeze ?? false), readOnly: true);

        // Global Font singletons
        AddField(objCls, "smallfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.SmallFontObject), readOnly: true);
        AddField(objCls, "newsmallfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.SmallFontObject), readOnly: true);
        AddField(objCls, "bigfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.BigFontObject), readOnly: true);
        AddField(objCls, "confont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.ConFontObject), readOnly: true);
        AddField(objCls, "newconsolefont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.ConFontObject), readOnly: true);

        // Clean scaling factors
        AddField(objCls, "CleanXfac", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, GetScreenWidth(vm) / 320)), readOnly: true);
        AddField(objCls, "CleanYfac", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, GetScreenHeight(vm) / 200)), readOnly: true);
        AddField(objCls, "CleanXfac_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);
        AddField(objCls, "CleanYfac_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);

        AddMethod(objCls, "Destroy", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null) return;
                if (self.NativeHost is ZScriptAttachedInventory attached)
                {
                    var rt = GetRuntime(vm);
                    if (rt != null && !attached.Owner.IsDisposed)
                        rt.RemoveScriptInventory(attached.Owner, self);
                    else
                        self.IsDestroyed = true;
                }
                else if (self.NativeHost is Entity ent && !ent.IsDisposed)
                {
                    ent.World.EntityManager.Destroy(ent);
                    self.IsDestroyed = true;
                }
                else if (self is ZScriptThinker thinker)
                {
                    ZScriptThinkerManager.Destroy(thinker, vm);
                }
                else
                {
                    self.IsDestroyed = true;
                }
            });

        AddField(objCls, "bDESTROYED", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(self == null || self.IsDestroyed || (self.NativeHost is Entity e && e.IsDisposed)),
            readOnly: true).FastKind = ZScriptNativeFieldFastKind.ObjectDestroyed;

        AddMethod(objCls, "GetClass", ZScriptType.ForClassRef(objCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { res[0] = ZScriptValue.FromRef(self?.Class); rc = 1; }).IsTransientSafe = true;

        var getClassNameMethod = AddMethod(objCls, "GetClassName", ZScriptType.Name, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                if (self?.NativeHost is Entity e && e.Definition != null)
                {
                    var rt = GetRuntime(vm);
                    res[0] = ZScriptValue.FromInt(rt != null ? rt.GetEntityDefNameId(e.Definition) : vm.Program.Names.Intern(e.Definition.Name));
                    return;
                }
                string name = self?.NativeHost is Weapon w && w.Definition != null
                    ? w.Definition.Name
                    : self?.NativeHost is EntityDefinition def
                        ? def.Name
                        : self?.Class.Name ?? "None";
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(name));
            });
        getClassNameMethod.IsTransientSafe = true;
        getClassNameMethod.FastKind = ZScriptNativeMethodFastKind.ObjectGetClassName;

        AddMethod(objCls, "GetParentClass", ZScriptType.ForClassRef(objCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { res[0] = ZScriptValue.FromRef(self?.Class.Parent); rc = 1; }).IsTransientSafe = true;

        AddMethod(objCls, "GetDefaultByType", ZScriptType.ForClass(objCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length == 0) return;
                var rt = GetRuntime(vm);
                if (args[0].RefVal is ZScriptClass cls)
                {
                    res[0] = ZScriptValue.FromRef(rt != null ? rt.GetDefaultObjectForType(cls) : vm.GetDefaultObject(cls));
                    return;
                }
                string name = ReadStringOrName(vm, args[0]);
                if (!string.IsNullOrEmpty(name))
                {
                    if (rt != null)
                        res[0] = ZScriptValue.FromRef(rt.GetDefaultObjectForType(null, name));
                    else if (vm.Program.FindClass(name) is { } found)
                        res[0] = ZScriptValue.FromRef(vm.GetDefaultObject(found));
                }
            }, ("type", ZScriptType.Null, null));

        AddMethod(objCls, "DeltaAngle", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                double a = args.Length > 0 ? args[0].AsDouble() : 0;
                double b = args.Length > 1 ? args[1].AsDouble() : 0;
                res[0] = ZScriptValue.FromFloat(ZScriptMath.DeltaAngle(a, b));
                rc = 1;
            }, ("a", ZScriptType.Double, null), ("b", ZScriptType.Double, null)).FastKind = ZScriptNativeMethodFastKind.DeltaAngle;

        AddMethod(objCls, "Normalize180", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                res[0] = ZScriptValue.FromFloat(ZScriptMath.Normalize180(args.Length > 0 ? args[0].AsDouble() : 0));
                rc = 1;
            }, ("angle", ZScriptType.Double, null)).FastKind = ZScriptNativeMethodFastKind.Normalize180;

        AddMethod(objCls, "AngleToVector", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                double deg = args.Length > 0 ? args[0].AsDouble() : 0;
                double len = args.Length > 1 ? args[1].AsDouble() : 1.0;
                double rad = deg * ZScriptMath.DegToRad;
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(Math.Cos(rad) * len, Math.Sin(rad) * len));
                rc = 1;
            }, ("angle", ZScriptType.Double, null), ("length", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(objCls, "RotateVector", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 v)
                {
                    double rad = args[1].AsDouble() * ZScriptMath.DegToRad;
                    double c = Math.Cos(rad), s = Math.Sin(rad);
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(v.X * c - v.Y * s, v.X * s + v.Y * c));
                }
                else
                {
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
                }
            }, ("vec", ZScriptType.Vector2, null), ("angle", ZScriptType.Double, null)).FastKind = ZScriptNativeMethodFastKind.ObjectRotateVector;

        AddMethod(objCls, "VectorAngle", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                double x = args.Length > 0 ? args[0].AsDouble() : 0;
                double y = args.Length > 1 ? args[1].AsDouble() : 0;
                res[0] = ZScriptValue.FromFloat(Math.Atan2(y, x) * ZScriptMath.RadToDeg);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));

        AddMethod(objCls, "GetCVar", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetCVar(name, out var cv))
                {
                    if (vm.TraceTickPurity) vm.RecordTraceCVarRead(cv);
                    res[0] = ZScriptValue.FromInt(cv.IntValue);
                }
                else
                {
                    if (vm.TraceTickPurity) vm.RecordTraceCVarRead(null);
                    res[0] = ZScriptValue.Zero;
                }
            }, ("name", ZScriptType.String, null));

        AddMethod(objCls, "Random", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                int lo = args.Length > 0 ? args[0].AsInt() : 0;
                int hi = args.Length > 1 ? args[1].AsInt() : 255;
                if (hi < lo) (lo, hi) = (hi, lo);
                int r = GetRuntime(vm)?.World.Random.NextByte() ?? Random.Shared.Next(0, 256);
                int range = hi - lo + 1;
                res[0] = ZScriptValue.FromInt(range > 0 ? lo + (r % range) : lo);
                rc = 1;
            }, ("min", ZScriptType.Int, ZScriptValue.FromInt(0)), ("max", ZScriptType.Int, ZScriptValue.FromInt(255))).FastKind = ZScriptNativeMethodFastKind.ObjectRandom;

        AddMethod(objCls, "FRandom", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                double lo = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double hi = args.Length > 1 ? args[1].AsDouble() : 1.0;
                double t = (GetRuntime(vm)?.World.Random.NextByte() ?? Random.Shared.Next(0, 256)) / 255.0;
                res[0] = ZScriptValue.FromFloat(lo + (hi - lo) * t);
                rc = 1;
            }, ("min", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("max", ZScriptType.Double, ZScriptValue.FromFloat(1))).FastKind = ZScriptNativeMethodFastKind.ObjectFRandom;

        AddMethod(objCls, "ThrowAbortException", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (_, _, args, _, out rc) =>
            {
                rc = 0;
                string msg = args.Length == 0
                    ? "Script aborted"
                    : args.Length == 1
                        ? args[0].AsString()
                        : ZScriptVm.FormatZScriptString(args[0].AsString(), args[1..]);
                throw new ZScriptVmAbortException(msg, ["ThrowAbortException"]);
            }, ("fmt", ZScriptType.String, null));
    }


    private static void RegisterThinkerBindings(ZScriptClass thinkerCls)
    {
        RegisterStatNumConstants(thinkerCls.Constants);
        AddMethod(thinkerCls, "Tick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "PostBeginPlay", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "BeginPlay", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "OnDestroy", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "ChangeStatNum", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (self is ZScriptThinker t && args.Length > 0)
                {
                    int newStat = args[0].AsInt();
                    int oldStat = t.StatNum;
                    if (oldStat != newStat)
                    {
                        t.StatNum = newStat;
                        if (t.NativeHost is Entity)
                            GetRuntime(vm)?.OnEntityStatNumChanged(t, oldStat, newStat);
                        else
                            vm.Thinkers.MarkStatOrderDirty();
                    }
                }
            }, ("stat", ZScriptType.Int, null));
    }


    private static void RegisterExtendedObjectAndGlobalBindings(
        ZScriptClass objCls, ZScriptClass actorCls, ZScriptClass texIdCls, ZScriptClass thinkerCls, ZScriptClass consoleCls)
    {
        // Global singletons/properties
        AddField(objCls, "skyflatnum", ZScriptType.ForClass(texIdCls), ZScriptScope.Data,
            (vm, _) =>
            {
                var rt = GetRuntime(vm);
                return ZScriptValue.FromRef(rt != null ? rt.GetSkyFlatTextureId() : texIdCls.CreateInstance(0, 0));
            }, readOnly: true).FastKind = ZScriptNativeFieldFastKind.GlobalSkyFlatNum;

        AddField(objCls, "intermissioncounter", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.World.GameInfo.IntermissionCounter ?? true), readOnly: true);
        AddField(objCls, "teamplay", ZScriptType.Bool, ZScriptScope.Data, (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "CleanWidth", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenWidth(vm) / Math.Max(1, GetScreenWidth(vm) / 320)), readOnly: true);
        AddField(objCls, "CleanHeight", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenHeight(vm) / Math.Max(1, GetScreenHeight(vm) / 200)), readOnly: true);
        AddField(objCls, "CleanWidth_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenWidth(vm) / Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);
        AddField(objCls, "CleanHeight_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenHeight(vm) / Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);

        AddField(objCls, "AllClasses", ZScriptType.ForArray(ZScriptType.ForClassRef(objCls)), ZScriptScope.Data,
            (vm, _) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClassRef(objCls));
                foreach (var c in vm.Program.OrderedClasses)
                    arr.Push(ZScriptValue.FromRef(c));
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);

        AddField(objCls, "AllActorClasses", ZScriptType.ForArray(ZScriptType.ForClassRef(actorCls)), ZScriptScope.Data,
            (vm, _) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClassRef(actorCls));
                foreach (var c in vm.Program.OrderedClasses)
                    if (c.IsActor)
                        arr.Push(ZScriptValue.FromRef(c));
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);

        // RandomPick / FRandomPick / CRandom / CFRandom / CRandomPick / CFRandomPick
        static void DoRandomPick(ZScriptVm vm, ZScriptObject? _, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> res, out int rc)
        {
            rc = 1;
            if (args.Length == 0) { res[0] = ZScriptValue.Zero; return; }
            int idx = Random.Shared.Next(args.Length);
            res[0] = args[idx];
        }

        static void DoCRandom(ZScriptVm vm, ZScriptObject? _, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> res, out int rc)
        {
            rc = 1;
            int min = args.Length > 0 ? args[0].AsInt() : 0;
            int max = args.Length > 1 ? args[1].AsInt() : 255;
            if (max < min) (min, max) = (max, min);
            res[0] = ZScriptValue.FromInt(Random.Shared.Next(min, max + 1));
        }

        static void DoCFRandom(ZScriptVm vm, ZScriptObject? _, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> res, out int rc)
        {
            rc = 1;
            double min = args.Length > 0 ? args[0].AsDouble() : 0.0;
            double max = args.Length > 1 ? args[1].AsDouble() : 1.0;
            res[0] = ZScriptValue.FromFloat(min + Random.Shared.NextDouble() * (max - min));
        }

        AddMethod(objCls, "RandomPick", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick).FastKind = ZScriptNativeMethodFastKind.ObjectRandomPick;
        AddMethod(objCls, "FRandomPick", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick).FastKind = ZScriptNativeMethodFastKind.ObjectRandomPick;
        AddMethod(objCls, "CRandom", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static, DoCRandom,
            ("min", ZScriptType.Int, ZScriptValue.FromInt(0)), ("max", ZScriptType.Int, ZScriptValue.FromInt(255)));
        AddMethod(objCls, "CFRandom", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static, DoCFRandom,
            ("min", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("max", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));
        AddMethod(objCls, "CRandomPick", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick).FastKind = ZScriptNativeMethodFastKind.ObjectRandomPick;
        AddMethod(objCls, "CFRandomPick", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick).FastKind = ZScriptNativeMethodFastKind.ObjectRandomPick;

        // Global sound, music, and skill property helpers
        AddMethod(objCls, "S_StartSound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length == 0) return;
                var rt = GetRuntime(vm);
                string snd = ReadStringOrName(vm, args[0]);
                if (rt == null || string.IsNullOrEmpty(snd)) return;
                int channel = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                float vol = args.Length > 3 ? (float)Math.Clamp(args[3].AsDouble(), 0.0, 1.0) : 1.0f;
                float pitch = args.Length > 5 ? (float)args[5].AsDouble() : 0.0f;
                bool looping = (flags & (256 | 4096)) != 0;
                bool overlap = channel == 0 || (flags & (512 | 8192)) != 0;
                bool noStop = (flags & 16384) != 0;
                if (!looping && vol <= 0f)
                    return;

                var src = Helion.World.Sound.DefaultSoundSource.Default;
                if (noStop && rt.World.SoundManager.IsSourcePlayingSound(src, channel))
                    return;

                var created = rt.World.SoundManager.CreateSoundOn(src, snd,
                    new Helion.Audio.SoundParams(src, loop: looping, attenuation: Helion.Audio.Attenuation.None, volume: vol,
                        channel: Helion.Audio.SoundParams.ChannelForId(channel), overlap: overlap, channelId: channel));
                if (created != null && pitch > 0f && Math.Abs(pitch - 1.0f) > 0.001f)
                {
                    float clampedPitch = Math.Clamp(pitch, 0.05f, 8.0f);
                    created.Pitch = clampedPitch;
                    created.SetPitch(clampedPitch);
                }
            },
            ("sound_id", ZScriptType.Null, null),
            ("channel", ZScriptType.Int, ZScriptValue.Zero),
            ("flags", ZScriptType.Int, ZScriptValue.Zero),
            ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("attenuation", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("startTime", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(objCls, "SetMusicVolume", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static, NoOpNative,
            ("vol", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(objCls, "G_SkillPropertyFloat", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var sd = GetRuntime(vm)?.World.SkillDefinition;
                int prop = args.Length > 0 ? args[0].AsInt() : 0;
                double val = prop switch
                {
                    0 => sd?.AmmoFactor ?? 1.0,
                    1 => sd?.DropAmmoFactor ?? 0.5,
                    2 => sd?.ArmorFactor ?? 1.0,
                    3 => sd?.HealthFactor ?? 1.0,
                    4 => sd?.DamageFator ?? 1.0,
                    5 => sd?.MonsterAggressiveness ?? 0.0,
                    6 => sd?.MonsterHealthFactor ?? 1.0,
                    7 => sd?.FriendlyHealthFactor ?? 1.0,
                    _ => 1.0
                };
                res[0] = ZScriptValue.FromFloat(val);
            }, ("prop", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(objCls, "G_SkillPropertyInt", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var sd = GetRuntime(vm)?.World.SkillDefinition;
                int prop = args.Length > 0 ? args[0].AsInt() : 0;
                int val = prop switch
                {
                    9 => sd?.RespawnLimit ?? 0,
                    10 => sd?.FastMonsters == true ? 1 : 0,
                    11 => sd?.SlowMonsters == true ? 1 : 0,
                    12 => sd?.SpawnFilter ?? 2,
                    _ => 0
                };
                res[0] = ZScriptValue.FromInt(val);
            }, ("prop", ZScriptType.Int, ZScriptValue.Zero));

        // Thinker static constants & helpers
        thinkerCls.Constants["TICRATE"] = ZScriptValue.FromInt(35);
        AddMethod(thinkerCls, "Tics2Seconds", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat((args.Length > 0 ? args[0].AsInt() : 0) / 35.0);
            }, ("tics", ZScriptType.Int, ZScriptValue.Zero));

        // Console.PrintfEx
        AddMethod(consoleCls, "PrintfEx", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length < 2) return;
                string fmt = args[1].AsString();
                if (!string.IsNullOrEmpty(fmt))
                    Log.Debug("[ZScript] {0}", fmt);
            }, ("printlevel", ZScriptType.Int, ZScriptValue.Zero), ("fmt", ZScriptType.String, ZScriptValue.FromString(string.Empty)));
    }


    private static void RegisterExtendedObjectBindings2(
        ZScriptCompiledProgram program, ZScriptClass objCls, ZScriptClass actorCls,
        ZScriptClass texIdCls, ZScriptClass fontCls, ZScriptClass teamCls)
    {
        // __ClassMeta & __StateMeta helpers (dispatched by bytecode emitter for ClassRef and State method calls)
        var classMetaCls = EnsureClass(program, "__ClassMeta", null, ZScriptScope.Data, isStruct: true);
        var clsGetClassName = AddMethod(classMetaCls, "GetClassName", ZScriptType.Name, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 && args[0].RefVal is ZScriptClass c ? c.Name : string.Empty;
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(name));
            });
        clsGetClassName.FastKind = ZScriptNativeMethodFastKind.ClassMetaGetClassName;
        clsGetClassName.IsTickQuiescencePure = true;
        AddMethod(classMetaCls, "IsAbstract", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(args.Length > 0 && args[0].RefVal is ZScriptClass c && c.Modifiers.HasFlag(ZScriptModifiers.Abstract));
            }).IsTickQuiescencePure = true;
        AddMethod(classMetaCls, "GetParentClass", ZScriptType.ForClassRef(null), ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = args.Length > 0 && args[0].RefVal is ZScriptClass c && c.Parent != null
                    ? ZScriptValue.FromRef(c.Parent)
                    : ZScriptValue.Null;
            }).IsTickQuiescencePure = true;

        var stateMetaCls = EnsureClass(program, "__StateMeta", null, ZScriptScope.Data, isStruct: true);
        AddMethod(stateMetaCls, "GetSpriteTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not EntityFrame ef)
                {
                    res[0] = ZScriptValue.Null;
                    return;
                }
                int texIdx = 0;
                string lump = $"{ef.Sprite}{(char)('A' + Math.Clamp(ef.Frame, 0, 28))}0";
                if (rt.World.ArchiveCollection.TextureManager.TryGet(lump, ResourceNamespace.Sprites, out var tex) ||
                    rt.World.ArchiveCollection.TextureManager.TryGet(lump, ResourceNamespace.Global, out tex))
                {
                    texIdx = tex.Index;
                }
                res[0] = ZScriptValue.FromRef(rt.CreateTextureId(texIdx));
            });

        // Object global CVar / state properties & utility methods
        AddField(objCls, "consolestate", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.Zero, readOnly: true);
        AddField(objCls, "net_arbitrator", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.Zero, readOnly: true);
        AddField(objCls, "cl_maxdecals", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCVar("cl_maxdecals")?.IntValue ?? 1024), readOnly: true);
        AddField(objCls, "con_midtime", ZScriptType.Double, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("con_midtime")?.FloatValue ?? 3.0), readOnly: true);
        AddField(objCls, "generic_ui", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.GetCVar("generic_ui")?.BoolValue ?? false), readOnly: true);
        AddField(objCls, "msgmidcolor", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCVar("msgmidcolor")?.IntValue ?? 5), readOnly: true);
        AddField(objCls, "msgmidcolor2", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCVar("msgmidcolor2")?.IntValue ?? 4), readOnly: true);
        AddField(objCls, "sv_nomonsters", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.World.Config.Game.NoMonsters.Value ?? false), readOnly: true);
        AddField(objCls, "originalbigfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => GetRuntime(vm) is { } rt ? ZScriptValue.FromRef(rt.CreateFont(Constants.Fonts.LargeHud)) : ZScriptValue.Null, readOnly: true);
        AddField(objCls, "Teams", ZScriptType.ForArray(ZScriptType.ForClass(teamCls)), ZScriptScope.Data,
            (_, _) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClass(teamCls));
                for (int i = 0; i < 16; i++)
                    arr.Push(ZScriptValue.FromRef(teamCls.CreateInstance(0)));
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);

        if (objCls.MethodsByName.TryGetValue("GetDefaultByType", out var gdtMethod) && gdtMethod.ReturnTypes.Count > 0)
            gdtMethod.ReturnTypes[0] = ZScriptType.ForClass(actorCls);

        AddMethod(objCls, "AbsAngle", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                double a = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double b = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double d = (b - a) % 360.0;
                if (d > 180.0) d -= 360.0;
                else if (d < -180.0) d += 360.0;
                res[0] = ZScriptValue.FromFloat(Math.Abs(d));
            }, ("ang1", ZScriptType.Double, null), ("ang2", ZScriptType.Double, null));

        AddMethod(objCls, "S_ChangeMusic", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string music = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                GetRuntime(vm)?.ActiveStatusScreenHost?.ChangeMusic?.Invoke(music);
                res[0] = ZScriptValue.FromBool(true);
            }, ("music_name", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        AddMethod(objCls, "G_SkillName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromString(GetRuntime(vm)?.World.SkillDefinition.SkillName ?? "Hurt Me Plenty");
            });

        AddMethod(objCls, "GetReplacement", ZScriptType.ForClassRef(actorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string name = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                if (rt.Events.HasCheckReplacementHandlers)
                {
                    string? dynamicRep = rt.Events.CheckReplacement(name);
                    if (!string.IsNullOrEmpty(dynamicRep))
                        name = dynamicRep;
                }
                var def = rt.World.EntityManager.DefinitionComposer.GetByName(name);
                var cls = def != null
                    ? (def.ScriptClass ?? vm.Program.FindClass(def.Name) ?? rt.ResolveDynamicActorClass(def.Name, null))
                    : (vm.Program.FindClass(name) ?? rt.ResolveDynamicActorClass(name, null));
                res[0] = cls != null ? ZScriptValue.FromRef(cls) : ZScriptValue.Null;
            }, ("cls", ZScriptType.ForClassRef(actorCls), null));

        AddMethod(objCls, "GetReplacee", ZScriptType.ForClassRef(actorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                var rt = GetRuntime(vm);
                string name = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(name)) { res[0] = args[0]; return; }

                string? replaceeName = null;
                if (rt != null)
                {
                    var composer = rt.World.EntityManager.DefinitionComposer;
                    var def = composer.GetByExactName(name);
                    if (def != null)
                        replaceeName = composer.GetStaticReplacee(def)?.Name;
                }
                if (replaceeName == null && args[0].RefVal is ZScriptClass zc && !string.IsNullOrEmpty(zc.ReplacesName))
                    replaceeName = zc.ReplacesName;

                if (rt != null && rt.Events.HasCheckReplaceeHandlers)
                {
                    string? dynamicReplacee = rt.Events.CheckReplacee(name, replaceeName);
                    if (!string.IsNullOrEmpty(dynamicReplacee))
                        replaceeName = dynamicReplacee;
                }

                if (!string.IsNullOrEmpty(replaceeName))
                {
                    var rep = vm.Program.FindClass(replaceeName) ?? rt?.ResolveDynamicActorClass(replaceeName, null);
                    if (rep != null) { res[0] = ZScriptValue.FromRef(rep); return; }
                }
                res[0] = args[0];
            }, ("cls", ZScriptType.ForClassRef(actorCls), null));
    }
}
