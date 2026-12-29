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
    private static void RegisterActorActionFunctions(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls,
        ZScriptClass playerPawnCls, ZScriptClass sectorCls, ZScriptClass lineCls,
        ZScriptClass texIdCls, ZScriptClass playerInfoCls, ZScriptClass lineTraceDataCls,
        ZScriptClass spotLightCls)
    {
        // =====================================================================
        // Action Functions (full ZScript + Doom EXP coverage)
        // =====================================================================

        AddMethod(actorCls, "A_Look", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) => { rc = 0; if (GetEntity(self) is Entity e) EntityActionFunctions.A_Look(e); });

        AddMethod(actorCls, "A_LookEx", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length == 0)
                {
                    EntityActionFunctions.A_Look(e);
                    return;
                }
                int flags = args[0].AsInt();
                double minSee = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double maxSee = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double maxHear = args.Length > 3 ? args[3].AsDouble() : 0.0;
                double fov = args.Length > 4 ? args[4].AsDouble() : 0.0;
                string seeLabel = args.Length > 5 ? ReadStringOrName(vm, args[5]) : string.Empty;
                if (flags == 0 && minSee == 0.0 && maxSee == 0.0 && maxHear == 0.0 && fov == 0.0 && string.IsNullOrEmpty(seeLabel))
                {
                    EntityActionFunctions.A_Look(e);
                    return;
                }
                var argList = new List<object>(6) { flags, minSee, maxSee, maxHear, fov, seeLabel };
                EntityActionFunctions.InvokeWithArgs(e, "A_LOOKEX", argList);
            }, ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("minseedist", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("maxseedist", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("maxheardist", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("fov", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("label", ZScriptType.Null, ZScriptValue.FromString(string.Empty)));

        AddMethod(actorCls, "A_Chase", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length == 0)
                {
                    EntityActionFunctions.A_Chase(e);
                    return;
                }

                string? meleeArg = ResolveStateLabelArg(vm, args[0]);
                string? missileArg = args.Length > 1 ? ResolveStateLabelArg(vm, args[1]) : "_a_chase_default";
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                EntityActionFunctions.A_Chase(e, meleeArg, missileArg, flags);
            },
            ("melee", ZScriptType.Null, ZScriptValue.FromString("_a_chase_default")),
            ("missile", ZScriptType.Null, ZScriptValue.FromString("_a_chase_default")),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0))).FastKind = ZScriptNativeMethodFastKind.ActorChase;

        AddMethod(actorCls, "A_Wander", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int flags = args.Length > 0 ? args[0].AsInt() : 0;
                EntityActionFunctions.A_Wander(e, flags);
            },
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0))).FastKind = ZScriptNativeMethodFastKind.ActorWander;

        AddMethod(actorCls, "A_FaceTarget", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double maxTurn = args.Length > 0 ? args[0].AsDouble() * ZScriptMath.DegToRad : 0.0;
                double maxPitch = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : 270.0 * ZScriptMath.DegToRad;
                double angOfs = args.Length > 2 ? args[2].AsDouble() * ZScriptMath.DegToRad : 0.0;
                double pitchOfs = args.Length > 3 ? -args[3].AsDouble() * ZScriptMath.DegToRad : 0.0;
                EntityActionFunctions.FaceTarget(e, maxTurn, maxPitch, angOfs, pitchOfs);
            }).FastKind = ZScriptNativeMethodFastKind.ActorFaceTarget;

        var setAngleMethod = AddMethod(actorCls, "A_SetAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double rad = ZScriptMath.Normalize360(args[0].AsDouble()) * ZScriptMath.DegToRad;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                Entity? target = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                if (target != null && !target.IsDisposed)
                {
                    if (vm.TraceTickPurity)
                    {
                        if (!ReferenceEquals(target, vm.TraceSelfEntity))
                        {
                            if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_SetAngle:otherTarget");
                            else vm.TraceImpure = true;
                        }
                        else if (Math.Abs(target.AngleRadians - rad) > 1e-6)
                        {
                            if (vm.TraceAllowVisualOrientation && target is not Player)
                                vm.TraceWroteVisualOrientation = true;
                            else if (vm.TraceCaptureReason)
                                vm.MarkTraceImpure("A_SetAngle:changed");
                            else
                                vm.TraceImpure = true;
                        }
                    }
                    target.SetInterpolatedAngle(rad, interpolate: (flags & 2) != 0);
                }
            }, ("angle", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)), ("ptr", ZScriptType.Int, ZScriptValue.Zero));
        setAngleMethod.FastKind = ZScriptNativeMethodFastKind.ActorSetAngle;
        setAngleMethod.IsTickQuiescencePure = true;

        var setPitchMethod = AddMethod(actorCls, "A_SetPitch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double rad = -args[0].AsDouble() * ZScriptMath.DegToRad;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                Entity? target = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                if (target == null || target.IsDisposed) return;
                bool clamp = (flags & 1) != 0;    // SPF_FORCECLAMP
                bool interp = (flags & 2) != 0;   // SPF_INTERPOLATE
                double targetRad = clamp ? Math.Clamp(rad, -1.55, 1.55) : rad;
                if (vm.TraceTickPurity)
                {
                    if (!ReferenceEquals(target, vm.TraceSelfEntity))
                    {
                        if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_SetPitch:otherTarget");
                        else vm.TraceImpure = true;
                    }
                    else if (Math.Abs(target.PitchRadians - targetRad) > 1e-6)
                    {
                        if (vm.TraceAllowVisualOrientation && target is not Player)
                            vm.TraceWroteVisualOrientation = true;
                        else if (vm.TraceCaptureReason)
                            vm.MarkTraceImpure("A_SetPitch:changed");
                        else
                            vm.TraceImpure = true;
                    }
                }
                if (target is Player p)
                {
                    p.SetScriptPitch(rad, interp, clamp);
                }
                else
                {
                    target.SetInterpolatedPitch(targetRad, interp);
                }
            }, ("pitch", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)), ("ptr", ZScriptType.Int, ZScriptValue.Zero));
        setPitchMethod.FastKind = ZScriptNativeMethodFastKind.ActorSetPitch;
        setPitchMethod.IsTickQuiescencePure = true;

        var setRollMethod = AddMethod(actorCls, "A_SetRoll", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double rad = args[0].AsDouble() * ZScriptMath.DegToRad;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                Entity? target = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                if (target == null || target.IsDisposed) return;
                if (vm.TraceTickPurity)
                {
                    if (!ReferenceEquals(target, vm.TraceSelfEntity))
                    {
                        if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_SetRoll:otherTarget");
                        else vm.TraceImpure = true;
                    }
                    else if (Math.Abs(target.RollRadians - rad) > 1e-6)
                    {
                        if (vm.TraceAllowVisualOrientation && target is not Player)
                            vm.TraceWroteVisualOrientation = true;
                        else if (vm.TraceCaptureReason)
                            vm.MarkTraceImpure("A_SetRoll:changed");
                        else
                            vm.TraceImpure = true;
                    }
                }
                target.SetInterpolatedRoll(rad, interpolate: (flags & 2) != 0);
            }, ("roll", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)), ("ptr", ZScriptType.Int, ZScriptValue.Zero));
        setRollMethod.FastKind = ZScriptNativeMethodFastKind.ActorSetRoll;
        setRollMethod.IsTickQuiescencePure = true;

        var setScaleMethod = AddMethod(actorCls, "A_SetScale", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double sx = args[0].AsDouble();
                double sy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                if (sy == 0.0)
                    sy = sx;
                if (vm.TraceTickPurity &&
                    (!ReferenceEquals(e, vm.TraceSelfEntity) || Math.Abs(e.Scale.X - sx) > 1e-6 || Math.Abs(e.Scale.Y - sy) > 1e-6))
                {
                    if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_SetScale:changed");
                    else vm.TraceImpure = true;
                }
                e.Scale = new Vec2D(sx, sy);
            }, ("scalex", ZScriptType.Double, null), ("scaley", ZScriptType.Double, ZScriptValue.FromFloat(0)));
        setScaleMethod.IsTickQuiescencePure = true;
        setScaleMethod.FastKind = ZScriptNativeMethodFastKind.ActorSetScale;

        AddMethod(actorCls, "A_SetFloatSpeed", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double fs = args[0].AsDouble();
                if (vm.TraceTickPurity &&
                    (!ReferenceEquals(e, vm.TraceSelfEntity) ||
                     !e.ScriptFloatSpeedOverride.HasValue ||
                     Math.Abs(e.ScriptFloatSpeedOverride.Value - fs) > 1e-6))
                {
                    if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_SetFloatSpeed:changed");
                    else vm.TraceImpure = true;
                }
                e.ScriptFloatSpeedOverride = fs;
            }, ("speed", ZScriptType.Double, null)).IsTickQuiescencePure = true;

        AddMethod(actorCls, "A_SetSize", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e) return;
                if (args.Length > 0 && args[0].AsDouble() >= 0) e.Radius = args[0].AsDouble();
                if (args.Length > 1 && args[1].AsDouble() >= 0) e.Height = args[1].AsDouble();
                res[0] = ZScriptValue.FromBool(true);
            }, ("newradius", ZScriptType.Double, ZScriptValue.FromFloat(-1)), ("newheight", ZScriptType.Double, ZScriptValue.FromFloat(-1)), ("testpos", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_SetHealth", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.Health = args[0].AsInt();
            }, ("health", ZScriptType.Int, null), ("ptr", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_SetTics", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.FrameState.SetTics(args[0].AsInt());
            }, ("tics", ZScriptType.Int, null));

        AddMethod(actorCls, "A_SetRenderStyle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length > 0) e.Alpha = (float)args[0].AsDouble();
                if (args.Length > 1) e.RenderStyle = (RenderStyle)args[1].AsInt();
            }, ("alpha", ZScriptType.Double, null), ("style", ZScriptType.Int, null));

        AddMethod(actorCls, "GetRenderStyle", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.RenderStyle : (int)RenderStyle.Normal);
            });

        AddMethod(actorCls, "CheckLocalView", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var e = GetEntity(self);
                bool isLocal = e != null && rt != null &&
                    (ReferenceEquals(e, rt.World.GetCameraPlayer()) || ReferenceEquals(e, rt.World.Player));
                res[0] = ZScriptValue.FromBool(isLocal);
            }, ("consoleplayer", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(actorCls, "Vec2Offset", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double dx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double dy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                res[0] = ZScriptValue.FromRef(e != null ? new ZScriptVec2(e.Position.X + dx, e.Position.Y + dy) : new ZScriptVec2(dx, dy));
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "Vec3Offset", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double dx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double dy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double dz = args.Length > 2 ? args[2].AsDouble() : 0.0;
                res[0] = ZScriptValue.FromRef(e != null
                    ? new ZScriptVec3(e.Position.X + dx, e.Position.Y + dy, e.Position.Z + dz)
                    : new ZScriptVec3(dx, dy, dz));
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false))).FastKind = ZScriptNativeMethodFastKind.ActorVec3Offset;

        AddMethod(actorCls, "Vec3Angle", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double length = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double angleDeg = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double dz = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double rad = angleDeg * ZScriptMath.DegToRad;
                double ox = Math.Cos(rad) * length;
                double oy = Math.Sin(rad) * length;
                res[0] = ZScriptValue.FromRef(e != null
                    ? new ZScriptVec3(e.Position.X + ox, e.Position.Y + oy, e.Position.Z + dz)
                    : new ZScriptVec3(ox, oy, dz));
            }, ("length", ZScriptType.Double, null), ("angle", ZScriptType.Double, null), ("z", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_SetTranslucent", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length > 0) e.Alpha = (float)Math.Clamp(args[0].AsDouble(), 0.0, 1.0);
                int mode = args.Length > 1 ? args[1].AsInt() : 0;
                e.RenderStyle = mode == 1 ? RenderStyle.Add : mode == 2 ? RenderStyle.Fuzzy : RenderStyle.Translucent;
            }, ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(0.5)), ("mode", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_FadeIn", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    double step = args.Length > 0 ? args[0].AsDouble() : 0.1;
                    if (double.IsFinite(step))
                        e.Alpha = (float)Math.Clamp(e.Alpha + step, 0.0, 1.0);
                }
            }, ("reduce", ZScriptType.Double, ZScriptValue.FromFloat(0.1)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_FadeOut", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    double step = args.Length > 0 ? args[0].AsDouble() : 0.1;
                    int flags = args.Length > 1 ? args[1].AsInt() : 1;
                    EntityActionFunctions.ApplyFadeOut(e, step, flags);
                }
            }, ("reduce", ZScriptType.Double, ZScriptValue.FromFloat(0.1)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(1))).FastKind = ZScriptNativeMethodFastKind.ActorFadeOut;

        AddMethod(actorCls, "A_ChangeLinkFlags", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int blockmap = args.Length > 0 ? args[0].AsInt() : -1;
                int sector = args.Length > 1 ? args[1].AsInt() : -1;
                if (blockmap >= 0) e.Flags.SetNoBlockmap(blockmap != 0);
                if (sector >= 0) e.Flags.SetNoSector(sector != 0);
            }, ("blockmap", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("sector", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        var getSpriteIdxMethod = AddMethod(actorCls, "GetSpriteIndex", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int idx = -1;
                if (args.Length > 0 && GetRuntime(vm) is { } rt)
                {
                    if (args[0].Kind == ZScriptRegKind.Int)
                    {
                        idx = rt.GetSpriteIndexByNameId((int)args[0].IntVal);
                    }
                    else
                    {
                        string name = ReadStringOrName(vm, args[0]);
                        if (!string.IsNullOrEmpty(name))
                            idx = rt.World.ArchiveCollection.EntityFrameTable.GetSpriteIndex(name);
                    }
                }
                res[0] = ZScriptValue.FromInt(idx);
            }, ("name", ZScriptType.Null, null));
        getSpriteIdxMethod.FastKind = ZScriptNativeMethodFastKind.ActorGetSpriteIndex;
        getSpriteIdxMethod.IsTickQuiescencePure = true;

        var isFrozenMethod = AddMethod(actorCls, "IsFrozen", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetEntity(self)?.IsFrozen() == true); });
        isFrozenMethod.FastKind = ZScriptNativeMethodFastKind.ActorIsFrozen;
        isFrozenMethod.IsTickQuiescencePure = true;

        var inStateSeqMethod = AddMethod(actorCls, "InStateSequence", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(
                    args.Length >= 2 &&
                    args[0].RefVal is EntityFrame cur &&
                    args[1].RefVal is EntityFrame baseState &&
                    baseState.ContainsInSequence(cur, WorldStatic.Frames));
            }, ("newstate", ZScriptType.State, null), ("basestate", ZScriptType.State, null));
        inStateSeqMethod.FastKind = ZScriptNativeMethodFastKind.InStateSequence;
        inStateSeqMethod.IsTickQuiescencePure = true;

        AddMethod(actorCls, "A_FaceMovementDirection", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && (Math.Abs(e.Velocity.X) > 1e-6 || Math.Abs(e.Velocity.Y) > 1e-6))
                    e.AngleRadians = Math.Atan2(e.Velocity.Y, e.Velocity.X);
            });

        AddMethod(actorCls, "A_SposAttackUseAtkSound", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && EntityActionFunctions.Find("A_SPosAttack") is { } fn)
                    fn(e);
            });

        AddMethod(actorCls, "A_IceGuyDie", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && !e.IsDisposed)
                {
                    EntityActionFunctions.Find("A_NoBlocking")?.Invoke(e);
                    // Spawn crisp ice shatter particles across actor bounds
                    var rng = e.World.Random;
                    Vec3F iceColor = new(0.62f, 0.88f, 1.0f);
                    for (int i = 0; i < 18; i++)
                    {
                        float ox = ((rng.NextByte() / 255f) * 2f - 1f) * (float)Math.Max(8.0, e.Radius);
                        float oy = ((rng.NextByte() / 255f) * 2f - 1f) * (float)Math.Max(8.0, e.Radius);
                        float oz = (rng.NextByte() / 255f) * (float)Math.Max(16.0, e.Height);
                        Vec3F pos = new((float)e.Position.X + ox, (float)e.Position.Y + oy, (float)e.Position.Z + oz);
                        Vec3F vel = new(ox * 0.25f, oy * 0.25f, 1.5f + (rng.NextByte() / 255f) * 4.5f);
                        e.World.Particles.Spawn(pos, vel, new Vec3F(0f, 0f, -0.35f), iceColor, 4.5f, -0.08f, 0.95f, 0.03f, 28, fullbright: true, noTimeFreeze: false);
                    }
                    e.World.EntityManager.Destroy(e);
                }
            });

        AddMethod(actorCls, "A_Die", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                string dmgType = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                if (dmgType.Equals("none", StringComparison.OrdinalIgnoreCase))
                    dmgType = string.Empty;
                e.ScriptNoDamage = false;
                e.KillWithDamageType(e.Target() ?? e, dmgType);
            }, ("damagetype", ZScriptType.Null, ZScriptValue.FromString("none")));

        AddMethod(actorCls, "A_DamageSelf", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    string dmgType = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                    if (dmgType.Equals("None", StringComparison.OrdinalIgnoreCase))
                        dmgType = string.Empty;
                    e.World.DamageEntity(e, e, args[0].AsInt(), DamageType.Normal, customDamageType: dmgType);
                }
            }, ("amount", ZScriptType.Int, null), ("damagetype", ZScriptType.Null, null), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_ChangeVelocity", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double x = args.Length > 0 ? args[0].AsDouble() : 0;
                double y = args.Length > 1 ? args[1].AsDouble() : 0;
                double z = args.Length > 2 ? args[2].AsDouble() : 0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                if ((flags & 1) != 0)
                {
                    double ca = Math.Cos(e.AngleRadians), sa = Math.Sin(e.AngleRadians);
                    (x, y) = (x * ca - y * sa, x * sa + y * ca);
                }
                if ((flags & 2) != 0) e.Velocity = new Vec3D(x, y, z);
                else e.Velocity += new Vec3D(x, y, z);
                e.WakeForTick();
            }, ("x", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("y", ZScriptType.Double, ZScriptValue.FromFloat(0)),
               ("z", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_ScaleVelocity", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.Velocity *= args[0].AsDouble();
                    e.WakeForTick();
                }
            }, ("scale", ZScriptType.Double, null));

        AddMethod(actorCls, "A_StartSound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                string snd = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(snd)) return;
                int channel = args.Length > 1 ? args[1].AsInt() : 4;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                float vol = args.Length > 3 ? (float)args[3].AsDouble() : 1.0f;
                double attn = args.Length > 4 ? args[4].AsDouble() : 1.0;
                float pitch = args.Length > 5 ? (float)args[5].AsDouble() : 0.0f;
                bool looping = (flags & (256 | 4096)) != 0;
                bool overlap = (flags & (512 | 8192)) != 0;
                bool noStop = (flags & 16384) != 0;
                Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                    e, snd, channel, vol,
                    attn <= 0.0001 ? Helion.Audio.Attenuation.None : Helion.Audio.Attenuation.Default,
                    loop: looping, attenuationFactor: (float)Math.Max(0.01, attn),
                    pitch: pitch > 0f ? pitch : 1.0f, noStop: noStop, overlap: overlap, stripChannelFlags: false);
            },
            ("whattoplay", ZScriptType.Null, null),
            ("slot", ZScriptType.Int, ZScriptValue.FromInt(4)),
            ("flags", ZScriptType.Int, ZScriptValue.Zero),
            ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("attenuation", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("startTime", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_PlaySound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                string snd = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(snd)) return;
                int channel = args.Length > 1 ? args[1].AsInt() : 4;
                float vol = args.Length > 2 ? (float)args[2].AsDouble() : 1.0f;
                bool looping = args.Length > 3 && args[3].AsBool();
                double attn = args.Length > 4 ? args[4].AsDouble() : 1.0;
                float pitch = args.Length > 6 ? (float)args[6].AsDouble() : 0.0f;
                Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                    e, snd, channel, vol,
                    attn <= 0.0001 ? Helion.Audio.Attenuation.None : Helion.Audio.Attenuation.Default,
                    loop: looping, attenuationFactor: (float)Math.Max(0.01, attn),
                    pitch: pitch > 0f ? pitch : 1.0f, stripChannelFlags: true);
            },
            ("whattoplay", ZScriptType.Null, ZScriptValue.FromString("weapons/pistol")),
            ("slot", ZScriptType.Int, ZScriptValue.FromInt(4)),
            ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("looping", ZScriptType.Bool, ZScriptValue.Zero),
            ("attenuation", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("local", ZScriptType.Bool, ZScriptValue.Zero),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_StopSound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int slot = args.Length > 0 ? args[0].AsInt() : 2; // CHAN_VOICE default
                if (slot < 0) slot = 0;
                WorldStatic.SoundManager.StopSoundBySource(e, slot, string.Empty);
            }, ("slot", ZScriptType.Int, ZScriptValue.FromInt(2)));

        AddMethod(actorCls, "A_StopAllSounds", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                WorldStatic.SoundManager.StopAllSoundsBySource(e);
            });

        AddMethod(actorCls, "A_SoundVolume", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                int channel = Math.Max(0, args[0].AsInt());
                float vol = (float)Math.Clamp(args[1].AsDouble(), 0.0, 1.0);
                WorldStatic.SoundManager.SetSoundVolumeBySource(e, channel, vol);
            }, ("channel", ZScriptType.Int, ZScriptValue.FromInt(4)), ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(actorCls, "A_SoundPitch", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                int channel = Math.Max(0, args[0].AsInt());
                float pitch = (float)Math.Clamp(args[1].AsDouble(), 0.05, 8.0);
                WorldStatic.SoundManager.SetSoundPitchBySource(e, channel, pitch);
            }, ("channel", ZScriptType.Int, ZScriptValue.FromInt(4)), ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(actorCls, "IsActorPlayingSound", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is not Entity e)
                {
                    res[0] = ZScriptValue.Zero;
                    return;
                }
                int channel = args.Length > 0 ? Math.Max(0, args[0].AsInt()) : 0;
                string? snd = args.Length > 1 ? ReadStringOrName(vm, args[1]) : null;
                if (string.IsNullOrEmpty(snd))
                    snd = null;
                res[0] = ZScriptValue.FromBool(WorldStatic.SoundManager.IsSourcePlayingSound(e, channel, snd));
            }, ("channel", ZScriptType.Int, ZScriptValue.Zero), ("snd", ZScriptType.Null, null));

        AddMethod(actorCls, "A_Explode", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int dmg = args.Length > 0 ? args[0].AsInt() : -1;
                int dist = args.Length > 1 ? args[1].AsInt() : -1;
                int flags = args.Length > 2 ? args[2].AsInt() : 1; // XF_HURTSOURCE
                bool alert = args.Length > 3 && args[3].AsBool();
                int fullDmgDist = args.Length > 4 ? Math.Max(0, args[4].AsInt()) : 0;
                string? dmgType = args.Length > 8 ? ReadStringOrName(vm, args[8]) : null;
                if (string.IsNullOrWhiteSpace(dmgType) || dmgType.Equals("none", StringComparison.OrdinalIgnoreCase))
                    dmgType = null;
                Helion.World.Entities.Definition.States.EntityActionFunctions.ExecuteExplode(
                    e, dmg, dist, flags, alert, fullDmgDist, useZDoomFalloff: true, customDamageType: dmgType);
            },
            ("damage", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("distance", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(1)),
            ("alert", ZScriptType.Bool, ZScriptValue.FromBool(false)),
            ("fulldamagedistance", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("nails", ZScriptType.Int, ZScriptValue.Zero),
            ("naildamage", ZScriptType.Int, ZScriptValue.FromInt(10)),
            ("pufftype", ZScriptType.Null, ZScriptValue.FromString("BulletPuff")),
            ("damagetype", ZScriptType.Null, ZScriptValue.FromString("none")));

        AddMethod(actorCls, "A_RadiusThrust", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double force = args.Length > 0 ? args[0].AsDouble() : 128.0;
                double dist = args.Length > 1 ? args[1].AsDouble() : 128.0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                if (dist <= 0) return;
                double rSq = dist * dist;
                int checkCounter = ++WorldStatic.CheckCounter;
                var blockmap = e.World.Blockmap;
                var dataEntities = e.World.DataCache.Entities;
                var it = blockmap.CreateBoxIteration(e.Position.X, e.Position.Y, dist);
                for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
                {
                    for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                    {
                        ref var block = ref blockmap.Entities[by * it.Width + bx];
                        for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                        {
                            var other = dataEntities[block.EntityIndices[i]];
                            if (other.BlockmapCount == checkCounter) continue;
                            other.BlockmapCount = checkCounter;
                            if (other == e || other.IsDisposed || !other.Flags.Shootable()) continue;
                            double dx = other.Position.X - e.Position.X;
                            double dy = other.Position.Y - e.Position.Y;
                            double dSq = dx * dx + dy * dy;
                            if (dSq > rSq || dSq < 1e-6) continue;
                            double d = Math.Sqrt(dSq);
                            double mag = Math.Min(30.0, force / Math.Max(1.0, other.Properties.Mass) * (1.0 - d / Math.Max(1.0, dist)));
                            other.Velocity.X += (dx / d) * mag;
                            other.Velocity.Y += (dy / d) * mag;
                            if ((flags & 8) != 0) // RTF_THRUSTZ
                                other.Velocity.Z += Math.Min(16.0, mag * 0.5);
                            other.WakeForTick();
                        }
                    }
                }
            });

        AddMethod(actorCls, "A_SpawnItem", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double dist = args.Length > 1 ? args[1].AsDouble() : 0;
                double zheight = args.Length > 2 ? args[2].AsDouble() : 0;
                bool transferTranslation = args.Length > 4 && args[4].AsBool();
                var pos = new Vec3D(e.Position.X + Math.Cos(e.AngleRadians) * dist, e.Position.Y + Math.Sin(e.AngleRadians) * dist, e.Position.Z + zheight);
                var spawned = rt.World.EntityManager.Create(type, pos, beforeInit: s =>
                {
                    if (!e.IsDisposed)
                    {
                        s.AngleRadians = e.AngleRadians;
                        s.PrevAngleRadians = e.AngleRadians;
                        s.SetMaster(e);
                        s.SetOwner(Helion.World.Entities.Definition.States.EntityActionFunctions.ResolveOriginator(e.Owner()) ?? e);
                        if (transferTranslation)
                        {
                            s.Properties.ColormapIndex = e.Properties.ColormapIndex;
                            s.ScriptTranslation = e.ScriptTranslation;
                        }
                    }
                });
                if (spawned != null && !spawned.IsDisposed)
                {
                    rt.World.EntityManager.QueueFreshSpawn(spawned);
                    res[0] = ZScriptValue.FromBool(true);
                }
            },
            ("item", ZScriptType.Null, null),
            ("distance", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("zheight", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("useammo", ZScriptType.Bool, ZScriptValue.FromBool(true)),
            ("transfer_translation", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_DropItem", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                int amount = args.Length > 1 ? args[1].AsInt() : -1;
                int chance = args.Length > 2 ? args[2].AsInt() : 256;
                if (chance < 256 && (chance <= 0 || rt.World.Random.NextByte() >= chance)) return;
                string type = ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByName(type);
                if (def == null) return;
                var pos = e.Position;
                bool toss = !def.Flags.IsMonster() && !WorldStatic.NoTossDrops;
                if (toss)
                    pos.Z += Math.Min(16.0, e.Height * 0.5);
                var spawned = rt.World.EntityManager.Create(def, pos, 0, e.AngleRadians, 0, default, beforeInit: s =>
                {
                    if (amount > 0)
                        s.ScriptDropAmount = amount;
                    if (!def.Flags.IsMonster())
                    {
                        s.Flags.SetDropped();
                        if (toss)
                        {
                            s.Velocity.X = (rt.World.Random.NextByte() - 128) / 128.0;
                            s.Velocity.Y = (rt.World.Random.NextByte() - 128) / 128.0;
                            s.Velocity.Z = 5.0 + (rt.World.Random.NextByte() % 4);
                        }
                    }
                    s.SetOwner(e);
                });
                if (spawned != null && !spawned.IsDisposed)
                {
                    rt.World.EntityManager.QueueFreshSpawn(spawned);
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(spawned));
                }
            },
            ("item", ZScriptType.Null, null),
            ("dropamount", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("chance", ZScriptType.Int, ZScriptValue.FromInt(256)));

        AddMultiReturnMethod(actorCls, "A_SpawnItemEx", [ZScriptType.Bool, ZScriptType.ForClass(actorCls)], ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 2;
                res[0] = ZScriptValue.FromBool(false);
                res[1] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                int failchance = args.Length > 9 ? args[9].AsInt() : 0;
                if (failchance > 0 && rt.World.Random.NextByte() < failchance) return;
                string type = ReadStringOrName(vm, args[0]);
                double xofs = args.Length > 1 ? args[1].AsDouble() : 0;
                double yofs = args.Length > 2 ? args[2].AsDouble() : 0;
                double zofs = args.Length > 3 ? args[3].AsDouble() : 0;
                double xvel = args.Length > 4 ? args[4].AsDouble() : 0;
                double yvel = args.Length > 5 ? args[5].AsDouble() : 0;
                double zvel = args.Length > 6 ? args[6].AsDouble() : 0;
                double angDeg = args.Length > 7 ? args[7].AsDouble() : 0;
                int flags = args.Length > 8 ? args[8].AsInt() : 0;
                int tid = args.Length > 10 ? args[10].AsInt() : 0;

                double spawnAng = (flags & 4) != 0 ? angDeg * ZScriptMath.DegToRad : e.AngleRadians + angDeg * ZScriptMath.DegToRad;
                Vec3D pos;
                if ((flags & 2) != 0) // SXF_ABSOLUTEPOSITION: unrotated offset from caller
                {
                    pos = new Vec3D(e.Position.X + xofs, e.Position.Y + yofs, e.Position.Z + zofs);
                }
                else
                {
                    double ca = Math.Cos(spawnAng), sa = Math.Sin(spawnAng);
                    pos = new Vec3D(e.Position.X + xofs * ca + yofs * sa, e.Position.Y + xofs * sa - yofs * ca, e.Position.Z + zofs);
                }

                var def = rt.World.EntityManager.DefinitionComposer.GetByName(type);
                if (def == null) return;

                var spawned = rt.World.EntityManager.Create(def, pos, 0, spawnAng, tid, default, beforeInit: s =>
                {
                    s.AngleRadians = spawnAng;
                    s.PrevAngleRadians = spawnAng;
                    if (!e.IsDisposed)
                    {
                        if ((flags & 1) != 0) // SXF_TRANSFERTRANSLATION
                        {
                            s.Properties.ColormapIndex = e.Properties.ColormapIndex;
                            s.ScriptTranslation = e.ScriptTranslation;
                        }
                        if ((flags & 2048) != 0) // SXF_USEBLOODCOLOR
                        {
                            s.Properties.BloodColor = e.Properties.BloodColor;
                            s.Properties.BloodPaletteColor = e.Properties.BloodPaletteColor;
                            if (e.Properties.ColormapIndex.HasValue)
                                s.Properties.ColormapIndex = e.Properties.ColormapIndex;
                        }
                        if ((flags & 512) != 0) // SXF_TRANSFERPITCH
                            s.PitchRadians = e.PitchRadians;
                        if ((flags & 16384) != 0) // SXF_TRANSFERSCALE
                            s.Scale = e.Scale;
                        if ((flags & 131072) != 0) // SXF_TRANSFERSTENCILCOL
                        {
                            s.ScriptShadeColor = e.ScriptShadeColor;
                            s.HasStencilColor = e.HasStencilColor;
                        }
                        if ((flags & 262144) != 0) // SXF_TRANSFERALPHA
                            s.Alpha = e.Alpha;
                        if ((flags & 524288) != 0) // SXF_TRANSFERRENDERSTYLE
                            s.RenderStyle = e.RenderStyle;
                    }

                    double velMult = (flags & 8192) != 0 ? Math.Max(1.0, s.Properties.MissileMovementSpeed) : 1.0; // SXF_MULTIPLYSPEED
                    if ((flags & 8) != 0) // SXF_ABSOLUTEVELOCITY
                    {
                        s.Velocity = new Vec3D(xvel * velMult, yvel * velMult, zvel * velMult);
                    }
                    else if (xvel != 0 || yvel != 0 || zvel != 0)
                    {
                        double ca = Math.Cos(spawnAng), sa = Math.Sin(spawnAng);
                        s.Velocity = new Vec3D((xvel * ca + yvel * sa) * velMult, (xvel * sa - yvel * ca) * velMult, zvel * velMult);
                    }

                    bool noPointers = (flags & 4194304) != 0; // SXF_NOPOINTERS
                    if (!noPointers && !e.IsDisposed)
                    {
                        bool originator = (flags & 8388608) != 0; // SXF_ORIGINATOR
                        Entity? owner = originator
                            ? e
                            : (Helion.World.Entities.Definition.States.EntityActionFunctions.ResolveOriginator(e.Owner()) ?? e);
                        s.SetOwner(owner);
                        if ((flags & 1024) != 0) // SXF_TRANSFERPOINTERS
                        {
                            s.SetTarget(e.Target());
                            s.SetMaster(e.Master());
                            s.SetTracer(e.Tracer());
                        }
                        else
                        {
                            if (s.Flags.Missile())
                                s.SetTarget(owner);
                            if ((flags & (16 | 1048576 | 2097152)) == 0)
                                s.SetMaster(e);
                        }
                        // Explicit SXF_SET* flags override transferred pointers (matching GZDoom A_SpawnItemEx)
                        if ((flags & 16) != 0) // SXF_SETMASTER
                            s.SetMaster(e);
                        if ((flags & 1048576) != 0) // SXF_SETTARGET
                            s.SetTarget(e);
                        if ((flags & 2097152) != 0) // SXF_SETTRACER
                            s.SetTracer(e);
                    }

                    if (!e.IsDisposed)
                    {
                        if ((flags & 16777216) != 0) e.SetTarget(s); // SXF_ISTARGET
                        if ((flags & (1 << 25)) != 0) e.SetMaster(s); // SXF_ISMASTER
                        if ((flags & 67108864) != 0) e.SetTracer(s); // SXF_ISTRACER
                    }
                });
                if (spawned != null && !spawned.IsDisposed)
                {
                    rt.World.EntityManager.QueueFreshSpawn(spawned);
                    res[0] = ZScriptValue.FromBool(true);
                    res[1] = ZScriptValue.FromRef(rt.GetOrWrapEntity(spawned));
                }
            },
            ("type", ZScriptType.Null, null),
            ("xofs", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("yofs", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("zofs", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("xvel", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("yvel", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("zvel", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("failchance", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("tid", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMultiReturnMethod(actorCls, "A_FireProjectile", [ZScriptType.ForClass(actorCls), ZScriptType.ForClass(actorCls)], ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 2;
                res[0] = ZScriptValue.Null;
                res[1] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.PlayerObj is not Player p || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double angleDeg = args.Length > 1 ? args[1].AsDouble() : 0.0;
                bool useAmmo = args.Length <= 2 || args[2].AsBool();
                double spawnOfsXy = args.Length > 3 ? args[3].AsDouble() : 0.0;
                double spawnHeight = args.Length > 4 ? args[4].AsDouble() : 0.0;
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                double pitchDeg = args.Length > 6 ? args[6].AsDouble() : 0.0;

                var proj = EntityActionFunctions.FirePlayerProjectile(p, type, angleDeg, useAmmo, spawnOfsXy, spawnHeight, flags, pitchDeg, legacyPitchSign: false, out _);
                if (proj != null && !proj.IsDisposed && proj.Definition != null)
                {
                    var wrapped = ZScriptValue.FromRef(rt.GetOrWrapEntity(proj));
                    res[0] = wrapped;
                    res[1] = wrapped;
                }
            },
            ("missiletype", ZScriptType.Null, null),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("useammo", ZScriptType.Bool, ZScriptValue.FromBool(true)),
            ("spawnofs_xy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("spawnheight", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.Zero),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_SpawnProjectile", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double defaultH = e.Definition.Properties.MissileHeight > 0 ? e.Definition.Properties.MissileHeight : 32.0;
                double spawnHeight = args.Length > 1 && !double.IsNaN(args[1].AsDouble()) ? args[1].AsDouble() : defaultH;
                double spawnOfsXy = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double angleOfs = args.Length > 3 ? args[3].AsDouble() : 0.0;
                int flags = args.Length > 4 ? args[4].AsInt() : 0;
                double pitchArg = args.Length > 5 ? args[5].AsDouble() : 0.0;

                var proj = EntityActionFunctions.SpawnCustomMissile(e, type, spawnHeight, spawnOfsXy, angleOfs, flags, pitchArg);
                if (proj != null && !proj.IsDisposed && proj.Definition != null)
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(proj));
            },
            ("missiletype", ZScriptType.Null, null),
            ("spawnheight", ZScriptType.Double, ZScriptValue.FromFloat(double.NaN)),
            ("spawnofs_xy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("ptr", ZScriptType.Int, ZScriptValue.FromInt(2)));

        AddMethod(actorCls, "A_CustomMissile", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double defaultH = e.Definition.Properties.MissileHeight > 0 ? e.Definition.Properties.MissileHeight : 32.0;
                double spawnHeight = args.Length > 1 && !double.IsNaN(args[1].AsDouble()) ? args[1].AsDouble() : defaultH;
                double spawnOfsXy = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double angleOfs = args.Length > 3 ? args[3].AsDouble() : 0.0;
                int flags = (args.Length > 4 ? args[4].AsInt() : 0) | 256; // CMF_BADPITCH
                double pitchArg = args.Length > 5 ? args[5].AsDouble() : 0.0;

                var proj = EntityActionFunctions.SpawnCustomMissile(e, type, spawnHeight, spawnOfsXy, angleOfs, flags, pitchArg);
                if (proj != null && !proj.IsDisposed && proj.Definition != null)
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(proj));
            },
            ("missiletype", ZScriptType.Null, null),
            ("spawnheight", ZScriptType.Double, ZScriptValue.FromFloat(double.NaN)),
            ("spawnofs_xy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("ptr", ZScriptType.Int, ZScriptValue.FromInt(2)));

        AddMethod(actorCls, "A_SpawnParticle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;

                uint argb = args[0].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[0].AsString())
                    : unchecked((uint)args[0].AsInt());
                // If alpha byte is 0 on a 24-bit RGB color (e.g. 0x00RRGGBB), treat RGB cleanly
                float r = ((argb >> 16) & 0xFF) / 255f;
                float g = ((argb >> 8) & 0xFF) / 255f;
                float b = (argb & 0xFF) / 255f;
                Vec3F color = new(r, g, b);

                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                int lifetime = args.Length > 2 ? args[2].AsInt() : 35;
                float size = args.Length > 3 ? (float)args[3].AsDouble() : 1.0f;
                double angDeg = args.Length > 4 ? args[4].AsDouble() : 0.0;
                double xoff = args.Length > 5 ? args[5].AsDouble() : 0.0;
                double yoff = args.Length > 6 ? args[6].AsDouble() : 0.0;
                double zoff = args.Length > 7 ? args[7].AsDouble() : 0.0;
                double velx = args.Length > 8 ? args[8].AsDouble() : 0.0;
                double vely = args.Length > 9 ? args[9].AsDouble() : 0.0;
                double velz = args.Length > 10 ? args[10].AsDouble() : 0.0;
                double accx = args.Length > 11 ? args[11].AsDouble() : 0.0;
                double accy = args.Length > 12 ? args[12].AsDouble() : 0.0;
                double accz = args.Length > 13 ? args[13].AsDouble() : 0.0;
                float startAlpha = args.Length > 14 ? (float)args[14].AsDouble() : 1.0f;
                float fadeStep = args.Length > 15 ? (float)args[15].AsDouble() : -1.0f;
                float sizeStep = args.Length > 16 ? (float)args[16].AsDouble() : 0.0f;

                if (lifetime <= 0 || size <= 0f || startAlpha <= 0f)
                    return;

                bool fullbright = (flags & 1) != 0;   // SPF_FULLBRIGHT
                bool relPos = (flags & 2) != 0;       // SPF_RELPOS
                bool relVel = (flags & 4) != 0;       // SPF_RELVEL
                bool relAccel = (flags & 8) != 0;     // SPF_RELACCEL
                bool relAng = (flags & 16) != 0;      // SPF_RELANG
                bool noFreeze = (flags & 32) != 0;    // SPF_NOTIMEFREEZE

                double angRad = relAng ? e.AngleRadians + angDeg * ZScriptMath.DegToRad : angDeg * ZScriptMath.DegToRad;
                double ca = Math.Cos(angRad), sa = Math.Sin(angRad);

                if (relPos)
                    (xoff, yoff) = (xoff * ca - yoff * sa, xoff * sa + yoff * ca);
                if (relVel)
                    (velx, vely) = (velx * ca - vely * sa, velx * sa + vely * ca);
                if (relAccel)
                    (accx, accy) = (accx * ca - accy * sa, accx * sa + accy * ca);

                if (fadeStep < 0f)
                    fadeStep = startAlpha / Math.Max(1, lifetime);

                Vec3F pos = new((float)(e.Position.X + xoff), (float)(e.Position.Y + yoff), (float)(e.Position.Z + zoff));
                Vec3F vel = new((float)velx, (float)vely, (float)velz);
                Vec3F accel = new((float)accx, (float)accy, (float)accz);
                e.World.Particles.Spawn(pos, vel, accel, color, size, sizeStep, startAlpha, fadeStep, lifetime, fullbright, noFreeze);
            });

        AddMethod(actorCls, "A_SpawnParticleEx", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;

                uint argb = args[0].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[0].AsString())
                    : unchecked((uint)args[0].AsInt());
                if (argb == 0) argb = 0xFFFFFFFFu;
                Vec3F color = new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f);

                // args: 0=color, 1=texture, 2=style, 3=flags, 4=lifetime, 5=size, 6=angle, 7..9=ofs, 10..12=vel, 13..15=accel, 16=startalpha, 17=fadestep, 18=sizestep, 19=startroll, 20=rollvel, 21=rollacc
                string? texName = null;
                if (args.Length > 1 && args[1].RefVal is ZScriptObject)
                {
                    int texIdx = GetTextureIndex(args[1]);
                    var rt = GetRuntime(vm);
                    if (texIdx > 0 && rt != null && rt.TryGetTextureInfo(texIdx, out string resolvedName, out int _, out int _) && !string.IsNullOrEmpty(resolvedName))
                        texName = resolvedName;
                }

                int styleRaw = args.Length > 2 ? args[2].AsInt() : 0;
                RenderStyle renderStyle = (uint)styleRaw < (uint)RenderStyle.Count && styleRaw != (int)RenderStyle.None
                    ? (RenderStyle)styleRaw
                    : RenderStyle.Translucent;

                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                int lifetime = args.Length > 4 ? args[4].AsInt() : 35;
                float size = args.Length > 5 ? (float)args[5].AsDouble() : 1.0f;
                double angDeg = args.Length > 6 ? args[6].AsDouble() : 0.0;
                double xoff = args.Length > 7 ? args[7].AsDouble() : 0.0;
                double yoff = args.Length > 8 ? args[8].AsDouble() : 0.0;
                double zoff = args.Length > 9 ? args[9].AsDouble() : 0.0;
                double velx = args.Length > 10 ? args[10].AsDouble() : 0.0;
                double vely = args.Length > 11 ? args[11].AsDouble() : 0.0;
                double velz = args.Length > 12 ? args[12].AsDouble() : 0.0;
                double accx = args.Length > 13 ? args[13].AsDouble() : 0.0;
                double accy = args.Length > 14 ? args[14].AsDouble() : 0.0;
                double accz = args.Length > 15 ? args[15].AsDouble() : 0.0;
                float startAlpha = args.Length > 16 ? (float)args[16].AsDouble() : 1.0f;
                float fadeStep = args.Length > 17 ? (float)args[17].AsDouble() : -1.0f;
                float sizeStep = args.Length > 18 ? (float)args[18].AsDouble() : 0.0f;
                float startRoll = args.Length > 19 ? (float)(args[19].AsDouble() * ZScriptMath.DegToRad) : 0f;
                float rollVel = args.Length > 20 ? (float)(args[20].AsDouble() * ZScriptMath.DegToRad) : 0f;
                float rollAcc = args.Length > 21 ? (float)(args[21].AsDouble() * ZScriptMath.DegToRad) : 0f;

                if (lifetime <= 0 || size <= 0f || startAlpha <= 0f)
                    return;

                bool fullbright = (flags & 1) != 0;
                bool relPos = (flags & 2) != 0;
                bool relVel = (flags & 4) != 0;
                bool relAccel = (flags & 8) != 0;
                bool relAng = (flags & 16) != 0;
                bool noFreeze = (flags & 32) != 0;

                double angRad = relAng ? e.AngleRadians + angDeg * ZScriptMath.DegToRad : angDeg * ZScriptMath.DegToRad;
                double ca = Math.Cos(angRad), sa = Math.Sin(angRad);
                if (relPos) (xoff, yoff) = (xoff * ca - yoff * sa, xoff * sa + yoff * ca);
                if (relVel) (velx, vely) = (velx * ca - vely * sa, velx * sa + vely * ca);
                if (relAccel) (accx, accy) = (accx * ca - accy * sa, accx * sa + accy * ca);
                if (fadeStep < 0f) fadeStep = startAlpha / Math.Max(1, lifetime);

                Vec3F pos = new((float)(e.Position.X + xoff), (float)(e.Position.Y + yoff), (float)(e.Position.Z + zoff));
                e.World.Particles.Spawn(pos, new Vec3F((float)velx, (float)vely, (float)velz), new Vec3F((float)accx, (float)accy, (float)accz),
                    color, size, sizeStep, startAlpha, fadeStep, lifetime, fullbright, noFreeze,
                    texName, renderStyle, startRoll, rollVel, rollAcc);
            });

        AddMethod(actorCls, "A_CustomPunch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int dmg = args.Length > 0 ? args[0].AsInt() : 10;
                bool norandom = args.Length > 1 && args[1].AsBool();
                string puffType = args.Length > 3 ? ReadStringOrName(vm, args[3]) : string.Empty;
                double range = args.Length > 4 && args[4].AsDouble() > 0 ? args[4].AsDouble() : 64.0;
                if (!norandom) dmg *= (e.World.Random.NextByte() % 8) + 1;
                double pitchRad = e.PlayerObj != null ? e.PlayerObj.PitchRadians : e.PitchRadians;
                var hit = e.World.FireHitscan(e, e.AngleRadians, pitchRad, range, dmg);
                if (hit != null && !string.IsNullOrEmpty(puffType) && !puffType.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    var puffPos = new Vec3D(
                        (e.Position.X + hit.Position.X) * 0.5,
                        (e.Position.Y + hit.Position.Y) * 0.5,
                        hit.Position.Z + hit.Height * 0.5);
                    e.World.EntityManager.Create(puffType, puffPos);
                }
            });

        AddMethod(actorCls, "A_CustomBulletAttack", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double spreadHorz = args.Length > 0 ? args[0].AsDouble() : 0;
                double spreadVert = args.Length > 1 ? args[1].AsDouble() : 0;
                int numBullets = args.Length > 2 ? Math.Max(1, args[2].AsInt()) : 1;
                int dmgPerBullet = args.Length > 3 ? args[3].AsInt() : 3;
                double range = args.Length > 5 && args[5].AsDouble() > 0 ? args[5].AsDouble() : 2048.0;
                int flags = args.Length > 6 ? args[6].AsInt() : 0;
                bool aimFacing = (flags & 1) != 0;     // CBAF_AIMFACING
                bool norandom = (flags & 2) != 0;      // CBAF_NORANDOM
                bool explicitAng = (flags & 4) != 0;   // CBAF_EXPLICITANGLE

                var target = e.Target();
                double baseAng = e.AngleRadians;
                double basePitch = e.PlayerObj != null ? e.PlayerObj.PitchRadians : e.PitchRadians;
                if (!aimFacing && e.PlayerObj == null && target != null)
                {
                    baseAng = e.Position.Angle(target.Position);
                    basePitch = e.PitchTo(target);
                }

                if (e.Definition.Properties.AttackSound.Length > 0)
                    e.World.SoundManager.CreateSoundOn(e, e.Definition.Properties.AttackSound, new(e));

                for (int i = 0; i < numBullets; i++)
                {
                    double ang = explicitAng
                        ? baseAng + spreadHorz * ZScriptMath.DegToRad
                        : baseAng + ((e.World.Random.NextDiff() / 255.0) * spreadHorz * ZScriptMath.DegToRad);
                    double pitch = explicitAng
                        ? basePitch + spreadVert * ZScriptMath.DegToRad
                        : basePitch + ((e.World.Random.NextDiff() / 255.0) * spreadVert * ZScriptMath.DegToRad);
                    int dmg = norandom ? dmgPerBullet : dmgPerBullet * ((e.World.Random.NextByte() % 3) + 1);
                    e.World.FireHitscan(e, ang, pitch, range, dmg);
                }
            });

        AddMethod(actorCls, "A_CustomMeleeAttack", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                int dmg = args.Length > 0 ? args[0].AsInt() : 0;
                string meleeSnd = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                string missSnd = args.Length > 2 ? ReadStringOrName(vm, args[2]) : string.Empty;
                string? dmgType = args.Length > 3 ? ReadStringOrName(vm, args[3]) : null;
                bool bleed = args.Length <= 4 || args[4].AsBool();
                EntityActionFunctions.ExecuteCustomMeleeAttack(e, dmg, meleeSnd, missSnd, dmgType, bleed);
            },
            ("damage", ZScriptType.Int, ZScriptValue.Zero),
            ("meleesound", ZScriptType.Null, ZScriptValue.FromString("")),
            ("misssound", ZScriptType.Null, ZScriptValue.FromString("")),
            ("damagetype", ZScriptType.Null, ZScriptValue.FromString("none")),
            ("bleed", ZScriptType.Bool, ZScriptValue.FromBool(true)));

        AddMethod(actorCls, "A_Quake", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                int intensity = args.Length > 0 ? Math.Max(0, args[0].AsInt()) : 1;
                int duration = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 10;
                int damrad = args.Length > 2 ? Math.Max(0, args[2].AsInt()) : 0;
                int tremrad = args.Length > 3 ? Math.Max(0, args[3].AsInt()) : 512;
                string sound = args.Length > 4 ? ReadStringOrName(vm, args[4]) : "world/quake";
                if (duration > 0 && intensity > 0)
                    e.World.SpecialManager.AddSpecial(new Helion.World.Special.Specials.QuakeSpecial(
                        e.World, intensity, duration, damrad, tremrad, e, sound));
            });

        AddMethod(actorCls, "A_QuakeEx", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                int ix = args.Length > 0 ? Math.Max(0, args[0].AsInt()) : 1;
                int iy = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : ix;
                int iz = args.Length > 2 ? Math.Max(0, args[2].AsInt()) : ix;
                int duration = args.Length > 3 ? Math.Max(0, args[3].AsInt()) : 10;
                int damrad = args.Length > 4 ? Math.Max(0, args[4].AsInt()) : 0;
                int tremrad = args.Length > 5 ? Math.Max(0, args[5].AsInt()) : 512;
                string sound = args.Length > 6 ? ReadStringOrName(vm, args[6]) : "world/quake";
                int intensity = Math.Max(ix, Math.Max(iy, iz));
                if (duration > 0 && intensity > 0)
                    e.World.SpecialManager.AddSpecial(new Helion.World.Special.Specials.QuakeSpecial(
                        e.World, intensity, duration, damrad, tremrad, e, sound));
            });

        AddMethod(actorCls, "A_SetBlend", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 3) return;
                uint argb = args[0].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[0].AsString())
                    : unchecked((uint)args[0].AsInt());
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                float alpha = (float)Math.Clamp(args[1].AsDouble(), 0.0, 1.0);
                int tics = Math.Max(1, args[2].AsInt());
                e.World.AcsExecutor.Hud.SetFade(r, g, b, alpha, 0f, tics / (double)Constants.TicksPerSecond);
            });

        AddMethod(actorCls, "A_ZoomFactor", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Player p && args.Length > 0)
                    p.ScriptZoomFactor = Math.Clamp(args[0].AsDouble(), 0.1, 50.0);
            });

        AddMethod(actorCls, "A_WeaponOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player p) return;
                double wx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double wy = args.Length > 1 ? args[1].AsDouble() : 32.0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                bool keepX = (flags & 1) != 0;
                bool keepY = (flags & 2) != 0;
                bool add = (flags & 4) != 0;
                bool interp = (flags & 8) != 0;
                if (!keepX) p.WeaponOffset.X = add ? p.WeaponOffset.X + wx : wx;
                if (!keepY) p.WeaponOffset.Y = add ? p.WeaponOffset.Y + wy : wy;
                if (!interp) p.PrevWeaponOffset = p.WeaponOffset;
            });

        AddMethod(actorCls, "A_Overlay", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Player p) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args.Length > 0 ? args[0].AsInt() : 0;
                string stateLabel = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                bool noOverride = args.Length > 2 && args[2].AsBool();
                res[0] = ZScriptValue.FromBool(weapon.SetOverlay(layer, stateLabel, noOverride));
            });

        AddMethod(actorCls, "A_OverlayOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args.Length > 0 ? args[0].AsInt() : 1;
                double x = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double y = args.Length > 2 ? args[2].AsDouble() : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                weapon.SetOverlayOffset(layer, x, y, flags);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("wx", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("wy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_OverlayFlags", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 3) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                weapon?.SetOverlayFlags(args[0].AsInt(), args[1].AsInt(), args[2].AsBool());
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("set", ZScriptType.Bool, ZScriptValue.FromBool(true)));

        AddMethod(actorCls, "A_OverlayScale", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 1) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args[0].AsInt();
                double sx = args.Length > 1 ? args[1].AsDouble() : 1.0;
                double sy = args.Length > 2 ? args[2].AsDouble() : sx;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                weapon.SetOverlayScale(layer, sx, sy, flags);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("wx", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
               ("wy", ZScriptType.Double, ZScriptValue.FromFloat(1.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_OverlayAlpha", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 2) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                weapon?.SetOverlayAlpha(args[0].AsInt(), (float)args[1].AsDouble());
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(actorCls, "A_OverlayRenderStyle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 2) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int styleInt = args[1].AsInt();
                var style = Enum.IsDefined(typeof(RenderStyle), styleInt) ? (RenderStyle)styleInt : RenderStyle.Normal;
                weapon.SetOverlayRenderStyle(args[0].AsInt(), style);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("style", ZScriptType.Int, ZScriptValue.FromInt((int)RenderStyle.Normal)));

        AddMethod(actorCls, "A_OverlayPivot", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 1) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args[0].AsInt();
                double px = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double py = args.Length > 2 ? args[2].AsDouble() : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                weapon.SetOverlayPivot(layer, px, py, flags);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("wx", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("wy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_ClearOverlays", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int start = args.Length > 0 ? args[0].AsInt() : int.MinValue;
                int stop = args.Length > 1 ? args[1].AsInt() : int.MaxValue;
                weapon.ClearOverlays(start, stop);
            }, ("start", ZScriptType.Int, ZScriptValue.FromInt(int.MinValue)), ("stop", ZScriptType.Int, ZScriptValue.FromInt(int.MaxValue)));

        AddMethod(actorCls, "A_WeaponReady", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int wrfFlags = args.Length > 0 ? args[0].AsInt() : 0;
                int prevJump = FrameState.PendingJumpFrameIndex;
                FrameState.PendingJumpFrameIndex = -1;
                try
                {
                    EntityActionFunctions.A_WeaponReady(e, wrfFlags);
                    int jumpIdx = FrameState.PendingJumpFrameIndex;
                    if (jumpIdx >= 0 && jumpIdx < WorldStatic.Frames.Count)
                        vm.PendingStateJump = WorldStatic.Frames[jumpIdx];
                }
                finally
                {
                    FrameState.PendingJumpFrameIndex = prevJump;
                }
            });

        AddMethod(actorCls, "A_Lower", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player p || p.AnimationWeapon == null) return;
                double speed = args.Length > 0 ? args[0].AsDouble() : Constants.WeaponLowerSpeed;
                if ((p.ScriptCheatsMask & 1024) != 0)
                    p.WeaponOffset.Y = Constants.WeaponBottom;
                else
                    p.WeaponOffset.Y += speed;

                if (p.WeaponOffset.Y < Constants.WeaponBottom)
                    return;

                if (p.IsDead())
                {
                    p.WeaponOffset.Y = Constants.WeaponBottom;
                    p.AnimationWeapon.FrameState.SetState(p, p.Definition, "NULL");
                    return;
                }

                p.BringupWeapon();
            });

        AddMethod(actorCls, "A_Raise", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player p || p.AnimationWeapon == null) return;
                double speed = args.Length > 0 ? args[0].AsDouble() : Constants.WeaponRaiseSpeed;
                if ((p.ScriptCheatsMask & 1024) != 0)
                {
                    p.SetWeaponUp();
                    p.ForceWeaponTop();
                    p.AnimationWeapon.SetReadyState();
                    return;
                }

                p.WeaponOffset.Y -= speed;

                if (p.WeaponOffset.Y > Constants.WeaponTop)
                    return;

                p.SetWeaponUp();
                p.WeaponOffset.Y = Constants.WeaponTop;
                p.AnimationWeapon.SetReadyState();
            });

        AddMethod(actorCls, "A_SelectWeapon", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Player p || args.Length == 0) return;
                string wName = ReadStringOrName(vm, args[0]);
                var w = p.Inventory.Weapons.GetWeapon(wName);
                if (w != null)
                {
                    p.ChangeWeapon(w);
                    res[0] = ZScriptValue.FromBool(true);
                }
            }, ("whichweapon", ZScriptType.Null, null), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        // State Jump Action Functions (return State & set vm.PendingStateJump)
        AddMethod(actorCls, "A_Jump", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length < 2) return;
                int chance = args[0].AsInt();
                var rt = GetRuntime(vm);
                int roll = rt?.World.Random.NextByte() ?? Random.Shared.Next(0, 256);
                if (chance < 256 && roll >= chance) return;
                int choiceIdx = args.Length == 2 ? 1 : 1 + ((rt?.World.Random.NextByte() ?? Random.Shared.Next(0, 256)) % (args.Length - 1));
                var frame = ResolveJumpTarget(vm, self, args[choiceIdx]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            });

        AddMethod(actorCls, "A_JumpIf", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length < 2 || !args[0].AsBool()) return;
                var frame = ResolveJumpTarget(vm, self, args[1]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("expression", ZScriptType.Bool, null), ("state", ZScriptType.Null, null));

        AddMethod(actorCls, "A_JumpIfCloser", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                var target = e.Target();
                if (target == null || e.Position.Distance(target.Position) > args[0].AsDouble()) return;
                var frame = ResolveJumpTarget(vm, self, args[1]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("distance", ZScriptType.Double, null), ("state", ZScriptType.Null, null), ("noZ", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_JumpIfInventory", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 3) return;
                Entity? checkTarget = args.Length > 3 ? ResolveActorPointer(e, args[3].AsInt()) : e;
                if (checkTarget == null) return;
                if (vm.TraceTickPurity)
                {
                    if (!ReferenceEquals(checkTarget, vm.TraceSelfEntity))
                    {
                        if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_JumpIfInventory:other");
                        else vm.TraceImpure = true;
                    }
                    else
                    {
                        vm.TraceReadInventory = true;
                    }
                }
                string item = ReadStringOrName(vm, args[0]);
                int minAmt = Math.Max(1, args[1].AsInt());
                if (ZScriptWorldRuntime.CountScriptInventory(checkTarget, item) < minAmt) return;
                if (vm.TraceTickPurity)
                {
                    if (vm.TraceCaptureReason) vm.MarkTraceImpure("A_JumpIfInventory:jumped");
                    else vm.TraceImpure = true;
                }
                var frame = ResolveJumpTarget(vm, self, args[2]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("state", ZScriptType.Null, null), ("owner", ZScriptType.Int, ZScriptValue.Zero)).IsTickQuiescencePure = true;

        AddMethod(actorCls, "A_JumpIfInTargetInventory", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.Target() is not Entity target || args.Length < 3) return;
                string item = ReadStringOrName(vm, args[0]);
                int minAmt = Math.Max(1, args[1].AsInt());
                if (ZScriptWorldRuntime.CountScriptInventory(target, item) < minAmt) return;
                var frame = ResolveJumpTarget(vm, self, args[2]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("state", ZScriptType.Null, null), ("forward", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_JumpIfInTargetLOS", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is not Entity e || args.Length < 1) return;
                double fov = args.Length > 1 ? args[1].AsDouble() : 0.0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                double maxDist = args.Length > 3 ? args[3].AsDouble() : 0.0;
                double closeDist = args.Length > 4 ? args[4].AsDouble() : 0.0;
                if (!EntityActionFunctions.EvalJumpIfInTargetLOS(e, fov, flags, maxDist, closeDist)) return;
                var frame = ResolveJumpTarget(vm, self, args[0]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("label", ZScriptType.Null, null), ("fov", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("dist_max", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("dist_close", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "CheckIfInTargetLOS", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is not Entity e) { res[0] = ZScriptValue.FromBool(false); return; }
                double fov = args.Length > 0 ? args[0].AsDouble() : 0.0;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                double maxDist = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double closeDist = args.Length > 3 ? args[3].AsDouble() : 0.0;
                res[0] = ZScriptValue.FromBool(EntityActionFunctions.EvalJumpIfInTargetLOS(e, fov, flags, maxDist, closeDist));
            }, ("fov", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("dist_max", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("dist_close", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_MonsterRefire", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 2) return;
                int chance = args[0].AsInt();
                var target = e.Target();
                bool abort = target == null || target.IsDead() || !e.World.CheckLineOfSight(e, target) || rt.World.Random.NextByte() < chance;
                if (!abort) return;
                var frame = ResolveJumpTarget(vm, self, args[1]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("chance", ZScriptType.Int, null), ("state", ZScriptType.Null, null));

        AddMethod(actorCls, "A_CheckFloor", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is not Entity e || args.Length < 1) return;
                if (!EntityActionFunctions.EvalCheckFloor(e)) return;
                var frame = ResolveJumpTarget(vm, self, args[0]);
                if (frame != null)
                    res[0] = ZScriptValue.FromRef(frame);
            }, ("label", ZScriptType.Null, null));

        AddMethod(actorCls, "A_CheckCeiling", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is not Entity e || args.Length < 1) return;
                if (!EntityActionFunctions.EvalCheckCeiling(e)) return;
                var frame = ResolveJumpTarget(vm, self, args[0]);
                if (frame != null)
                    res[0] = ZScriptValue.FromRef(frame);
            }, ("label", ZScriptType.Null, null));

        AddMethod(actorCls, "ACS_NamedExecuteAlways", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: true, always: true) ? 1 : 0);
            });

        AddMethod(actorCls, "ACS_NamedExecute", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: true, always: false) ? 1 : 0);
            });

        AddMethod(actorCls, "ACS_ExecuteAlways", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: false, always: true) ? 1 : 0);
            });

        AddMethod(actorCls, "ACS_Execute", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: false, always: false) ? 1 : 0);
            });

        // General ZDoom action special dispatch for Actor/StateProvider calls (e.g. ThrustThing, ThrustThingZ,
        // Radius_Quake, SetPlayerProperty, HealThing, Thing_ChangeTID, Thing_Destroy, DamageThing, etc.)
        AddMethod(actorCls, "__ExecuteActionSpecial", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(0);
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 1)
                    return;
                var special = (ZDoomLineSpecialType)args[0].AsInt();
                var sArgs = new SpecialArgs(
                    args.Length > 1 ? args[1].AsInt() : 0,
                    args.Length > 2 ? args[2].AsInt() : 0,
                    args.Length > 3 ? args[3].AsInt() : 0,
                    args.Length > 4 ? args[4].AsInt() : 0,
                    args.Length > 5 ? args[5].AsInt() : 0);
                bool ok = e.World.SpecialManager.AddActivatedLineSpecial(e, special, sArgs);
                res[0] = ZScriptValue.FromInt(ok ? 1 : 0);
            });

        // Damage, lifecycle, collision & Inventory methods on Actor
        var actorTickMethod = AddMethod(actorCls, "Tick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    if (vm.TraceTickPurity)
                    {
                        if (ReferenceEquals(e, vm.TraceSelfEntity))
                        {
                            vm.TraceSuperTickCalls++;
                            vm.TraceTickPurity = false;
                            try
                            {
                                e.TickBaseFromScript();
                            }
                            finally
                            {
                                vm.TraceTickPurity = true;
                            }
                        }
                        else
                        {
                            vm.TraceImpure = true;
                            e.TickBaseFromScript();
                        }
                    }
                    else
                    {
                        e.TickBaseFromScript();
                    }
                }
            });
        actorTickMethod.IsTickQuiescencePure = true;
        actorTickMethod.FastKind = ZScriptNativeMethodFastKind.ActorTick;

        AddMethod(actorCls, "DamageMobj", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(0);
                if (GetEntity(self) is not Entity target || args.Length < 3) return;
                var inflictor = GetEntity(args[0].RefVal as ZScriptObject);
                var source = GetEntity(args[1].RefVal as ZScriptObject);
                var dmgSource = inflictor ?? source;
                int dmg = args[2].AsInt();
                string mod = args.Length > 3 ? ReadStringOrName(vm, args[3]) : string.Empty;
                if (mod.Equals("None", StringComparison.OrdinalIgnoreCase))
                    mod = string.Empty;
                int dmgFlags = args.Length > 4 ? args[4].AsInt() : 0;

                DamageType dmgType = DamageType.Normal;
                Thrust thrust = Thrust.HorizontalAndVertical;
                DamageEntityOptions options = DamageEntityOptions.Default;
                if (target.World is WorldBase wb && wb.TryGetDamageMobjReentryContext(target, out var reentryType, out var reentryThrust, out var reentryOptions))
                {
                    dmgType = reentryType;
                    thrust = reentryThrust;
                    options = reentryOptions;
                }

                if ((dmgFlags & 1) != 0) options |= DamageEntityOptions.NoArmor;     // DMG_NO_ARMOR
                if ((dmgFlags & 2) != 0) options |= DamageEntityOptions.NoProtect;   // DMG_NO_PROTECT
                if ((dmgFlags & 4) != 0) options |= DamageEntityOptions.NoFactor;    // DMG_NO_FACTOR
                if ((dmgFlags & 8) != 0) { options |= DamageEntityOptions.Forced; dmgType = DamageType.AlwaysApply; } // DMG_FORCED
                if ((dmgFlags & 32) != 0) thrust = Thrust.None;                      // DMG_THRUSTLESS
                if ((dmgFlags & 64) != 0) options |= DamageEntityOptions.NoPain;     // DMG_NO_PAIN

                if (target.World.DamageEntity(target, dmgSource, dmg, dmgType, thrust, options: options, customDamageType: mod))
                    res[0] = ZScriptValue.FromInt(dmg);
            }, ("inflictor", ZScriptType.ForClass(actorCls), null), ("source", ZScriptType.ForClass(actorCls), null),
               ("damage", ZScriptType.Int, null), ("mod", ZScriptType.Null, ZScriptValue.FromInt(0)),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "Die", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity target) return;
                var source = args.Length > 0 ? GetEntity(args[0].RefVal as ZScriptObject) : null;
                string mod = args.Length > 3 ? ReadStringOrName(vm, args[3]) : string.Empty;
                if (mod.Equals("None", StringComparison.OrdinalIgnoreCase))
                    mod = string.Empty;
                target.ExecuteNativeDie(source, DamageType.Normal, mod);
            }, ("source", ZScriptType.ForClass(actorCls), null), ("inflictor", ZScriptType.ForClass(actorCls), null),
               ("dmgflags", ZScriptType.Int, ZScriptValue.Zero), ("MeansOfDeath", ZScriptType.Name, ZScriptValue.Zero));

        AddMethod(actorCls, "CanCollideWith", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); },
            ("other", ZScriptType.ForClass(actorCls), null), ("passive", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "SpecialMissileHit", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(-1); },
            ("victim", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "SpecialBounceHit", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(-1); },
            ("bounceMobj", ZScriptType.ForClass(actorCls), null), ("bounceLine", ZScriptType.ForClass(lineCls), null),
            ("bouncePlane", ZScriptType.Null, null), ("is3DFloor", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "Touch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; },
            ("toucher", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Used", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); },
            ("user", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "CanRaise", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); });

        AddMethod(actorCls, "GiveInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.GiveScriptInventory(e, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("givecheat", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "GiveInventoryType", ZScriptType.ForClass(invCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string type = ReadStringOrName(vm, args[0]);
                res[0] = ZScriptValue.FromRef(rt.GiveScriptInventoryType(e, type));
            }, ("itemtype", ZScriptType.Null, null));

        AddMethod(actorCls, "A_GiveInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                Entity? giveTarget = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                if (giveTarget == null) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.GiveScriptInventory(giveTarget, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("giveto", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_GiveToTarget", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.Target() is not Entity target || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.GiveScriptInventory(target, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(actorCls, "TakeInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.TakeScriptInventory(e, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("fromsource", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_TakeInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                Entity? takeTarget = args.Length > 3 ? ResolveActorPointer(e, args[3].AsInt()) : e;
                if (takeTarget == null) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                if ((flags & 1) != 0 && takeTarget.PlayerObj is { } takePlr && takePlr.HasInfiniteAmmo())
                {
                    res[0] = ZScriptValue.FromBool(false);
                    return;
                }
                res[0] = ZScriptValue.FromBool(rt.TakeScriptInventory(takeTarget, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("flags", ZScriptType.Int, ZScriptValue.Zero), ("giveto", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_TakeFromTarget", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.Target() is not Entity target || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.TakeScriptInventory(target, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)));

        var findInvMethod = AddMethod(actorCls, "FindInventory", ZScriptType.ForClass(invCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                if (vm.TraceTickPurity)
                {
                    vm.TraceReadInventory = true;
                    if (!ReferenceEquals(e, vm.TraceSelfEntity))
                    {
                        if (vm.TraceCaptureReason) vm.MarkTraceImpure("FindInventory:otherEntity");
                        else vm.TraceImpure = true;
                    }
                }
                string type = ReadStringOrName(vm, args[0]);
                bool subclass = args.Length > 1 && args[1].AsBool();
                res[0] = ZScriptValue.FromRef(rt.FindScriptInventory(e, type, subclass));
            }, ("type", ZScriptType.Null, null), ("subclass", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        findInvMethod.IsTransientSafe = true;
        findInvMethod.IsTickQuiescencePure = true;

        AddMethod(actorCls, "RemoveInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptObject item) return;
                Entity? owner = GetEntity(self);
                if (owner == null && item.NativeHost is ZScriptAttachedInventory attached)
                    owner = attached.Owner;
                else if (owner == null && item.NativeHost is Entity itemOwner)
                    owner = itemOwner;
                if (owner != null)
                    rt.RemoveScriptInventory(owner, item);
                else
                    item.IsDestroyed = true;
            }, ("item", ZScriptType.ForClass(invCls), null));

        var countInvMethod = AddMethod(actorCls, "CountInv", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && GetEntity(self) is Entity e && args.Length > 0)
                {
                    Entity? invOwner = args.Length > 1 ? ResolveActorPointer(e, args[1].AsInt()) : e;
                    if (vm.TraceTickPurity && !ReferenceEquals(invOwner, vm.TraceSelfEntity))
                        vm.TraceImpure = true;
                    res[0] = ZScriptValue.FromInt(invOwner != null
                        ? ZScriptWorldRuntime.CountScriptInventory(invOwner, ReadStringOrName(vm, args[0]))
                        : 0);
                }
                else
                {
                    res[0] = ZScriptValue.FromInt(0);
                }
            }, ("type", ZScriptType.Null, null), ("ptr_select", ZScriptType.Int, ZScriptValue.Zero));
        countInvMethod.IsTransientSafe = true;
        countInvMethod.IsTickQuiescencePure = true;
        countInvMethod.FastKind = ZScriptNativeMethodFastKind.ActorCountInv;

        var checkInvMethod = AddMethod(actorCls, "CheckInventory", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    Entity? invOwner = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                    if (vm.TraceTickPurity && !ReferenceEquals(invOwner, vm.TraceSelfEntity))
                        vm.TraceImpure = true;
                    string type = ReadStringOrName(vm, args[0]);
                    int count = args.Length > 1 ? Math.Max(1, args[1].AsInt()) : 1;
                    res[0] = ZScriptValue.FromBool(invOwner != null && ZScriptWorldRuntime.CountScriptInventory(invOwner, type) >= count);
                }
                else
                {
                    res[0] = ZScriptValue.FromBool(false);
                }
            }, ("type", ZScriptType.Null, null), ("count", ZScriptType.Int, ZScriptValue.FromInt(1)), ("owner", ZScriptType.Int, ZScriptValue.Zero));
        checkInvMethod.IsTickQuiescencePure = true;
        checkInvMethod.FastKind = ZScriptNativeMethodFastKind.ActorCheckInventory;

        AddMethod(actorCls, "ClearInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e) return;
                rt.DetachAllScriptInventory(e);
                if (e is Player p)
                    rt.World.ClearInventory(p);
                else
                    e.ClearActorInventory();
            });

        // Auto-register remaining native Helion EntityActionFunctions with full argument marshaling & state jump return
        foreach (var kv in EntityActionFunctions.AllActionFunctions)
        {
            if (actorCls.MethodsByName.ContainsKey(kv.Key))
                continue;
            string actionName = kv.Key;
            var actionFn = kv.Value;
            AddMethod(actorCls, actionName, ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
                (vm, self, args, res, out rc) =>
                {
                    rc = 1;
                    res[0] = ZScriptValue.Null;
                    var e = GetEntity(self);
                    if (e == null)
                        return;

                    if (args.Length == 0)
                    {
                        actionFn(e);
                        return;
                    }

                    int jumpIdx = EntityActionFunctions.InvokeWithZScriptArgs(e, actionFn, args, vm.Program.Names);
                    if (jumpIdx >= 0 && jumpIdx < WorldStatic.Frames.Count)
                    {
                        var frame = WorldStatic.Frames[jumpIdx];
                        vm.PendingStateJump = frame;
                        res[0] = ZScriptValue.FromRef(frame);
                    }
                });
        }

        _ = weaponCls;
        _ = playerPawnCls;
        _ = spotLightCls;
    }
}
