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
    private static void RegisterActorBindings(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls, ZScriptClass playerPawnCls,
        ZScriptClass sectorCls, ZScriptClass lineCls, ZScriptClass texIdCls, ZScriptClass playerInfoCls,
        ZScriptClass lineTraceDataCls, ZScriptClass spotLightCls)
    {
        // Spatial & Orientation
        AddField(actorCls, "pos", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? e.GetCachedScriptPos() : ZScriptVec3.SharedZero),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v)
                {
                    var nv = v.ToVec3D();
                    if (e.Position != nv) { e.Position = nv; e.WakeForTick(); }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorPos;

        AddField(actorCls, "vel", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? e.GetCachedScriptVel() : ZScriptVec3.SharedZero),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v)
                {
                    var nv = v.ToVec3D();
                    if (e.Velocity != nv) { e.Velocity = nv; e.WakeForTick(); }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorVel;

        AddField(actorCls, "angle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.AngleRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double rad = ZScriptMath.Normalize360(val.AsDouble()) * ZScriptMath.DegToRad;
                    if (e.AngleRadians != rad)
                    {
                        e.EnsureAngleInterpolationCurrent();
                        e.AngleRadians = rad;
                        e.WakeForTick();
                    }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorAngle;

        AddField(actorCls, "pitch", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? -e.PitchRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double rad = -val.AsDouble() * ZScriptMath.DegToRad;
                    if (e.PitchRadians != rad)
                    {
                        e.EnsureAngleInterpolationCurrent();
                        e.PitchRadians = rad;
                        e.WakeForTick();
                    }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorPitch;

        AddField(actorCls, "roll", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.RollRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double rad = val.AsDouble() * ZScriptMath.DegToRad;
                    if (e.RollRadians != rad)
                    {
                        e.EnsureAngleInterpolationCurrent();
                        e.RollRadians = rad;
                        e.WakeForTick();
                    }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorRoll;

        AddField(actorCls, "spriteangle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.SpriteAngleRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpriteAngleRadians = val.AsDouble() * ZScriptMath.DegToRad; });

        AddField(actorCls, "spriterotation", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.SpriteRotationRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpriteRotationRadians = val.AsDouble() * ZScriptMath.DegToRad; });

        AddField(actorCls, "scale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec2.FromVec2D(e.Scale) : new ZScriptVec2(1, 1)),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec2 v) e.Scale = v.ToVec2D(); });

        AddField(actorCls, "spriteoffset", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec2.FromVec2D(e.SpriteOffset) : new ZScriptVec2()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec2 v) e.SpriteOffset = v.ToVec2D(); });

        AddField(actorCls, "worldoffset", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec3.FromVec3D(e.WorldOffset) : new ZScriptVec3()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v) e.WorldOffset = v.ToVec3D(); });

        AddField(actorCls, "renderflags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.RenderFlags ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.RenderFlags = val.AsInt(); });

        // Core gameplay properties
        AddField(actorCls, "health", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Health ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Health = val.AsInt(); }).FastKind = ZScriptNativeFieldFastKind.ActorHealth;

        AddField(actorCls, "radius", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Radius ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Radius = val.AsDouble(); }).FastKind = ZScriptNativeFieldFastKind.ActorRadius;

        AddField(actorCls, "height", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Height ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Height = val.AsDouble(); }).FastKind = ZScriptNativeFieldFastKind.ActorHeight;

        AddField(actorCls, "viewheight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Player p ? p.ViewHeight : (GetEntity(self)?.Height ?? 41.0) * 0.75),
            (_, self, val) => { if (GetEntity(self) is Player p) p.ViewHeight = val.AsDouble(); });

        AddField(actorCls, "CameraHeight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Player p ? p.ViewHeight : (GetEntity(self)?.Height ?? 41.0) * 0.5),
            (_, self, val) => { if (GetEntity(self) is Player p) p.ViewHeight = val.AsDouble(); });

        var speedField = AddField(actorCls, "speed", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.MonsterMovementSpeed ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.MonsterMovementSpeed = val.AsDouble(); });
        speedField.IsTickQuiescencePure = true;
        speedField.FastKind = ZScriptNativeFieldFastKind.ActorSpeed;

        AddField(actorCls, "gravity", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Gravity ?? 1.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Gravity = val.AsDouble(); });

        AddField(actorCls, "friction", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? (e.ScriptFrictionOverride ?? e.Properties.Friction) : 1.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double nf = val.AsDouble();
                    double cur = e.ScriptFrictionOverride ?? e.Properties.Friction;
                    if (Math.Abs(cur - nf) > 1e-9)
                        e.ScriptFrictionOverride = nf;
                }
            }).IsTickQuiescencePure = true;

        AddField(actorCls, "waterlevel", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.WaterSubmersionLevel : 0), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorWaterLevel;

        AddField(actorCls, "painchance", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.PainChance ?? 0), readOnly: true);

        AddField(actorCls, "mass", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.EffectiveMass : 100),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptMassOverride = Math.Max(1, val.AsInt()); });

        AddField(actorCls, "threshold", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Threshold ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Threshold = val.AsInt(); });

        AddField(actorCls, "reactiontime", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.ReactionTime ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ReactionTime = val.AsInt(); });

        AddField(actorCls, "score", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.GetUserVar("__score") : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetUserVar("__score", val.AsInt()); });

        AddField(actorCls, "stamina", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.GetUserVar("__stamina") : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetUserVar("__stamina", val.AsInt()); });

        AddField(actorCls, "accuracy", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.GetUserVar("__accuracy") : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetUserVar("__accuracy", val.AsInt()); });

        AddField(actorCls, "Species", ZScriptType.Name, ZScriptScope.Play,
            (vm, self) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    string sp = e.ScriptSpecies ?? e.Definition.Properties.Species ?? "None";
                    return ZScriptValue.FromInt(vm.Program.Names.Intern(sp));
                }
                var def = ResolveActorEntityDef(vm, self);
                return ZScriptValue.FromInt(vm.Program.Names.Intern(def?.Properties.Species ?? "None"));
            },
            (vm, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    string sp = ReadStringOrName(vm, val);
                    e.ScriptSpecies = string.IsNullOrEmpty(sp) ||
                                      sp.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                                      sp.Equals("null", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : sp;
                }
            });

        AddField(actorCls, "special", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.Special : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Special = (ZDoomLineSpecialType)val.AsInt(); });

        AddField(actorCls, "damage", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (e.ScriptDamageOverride >= 0 ? e.ScriptDamageOverride : e.Properties.Damage.Value) : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptDamageOverride = val.AsInt(); });

        AddField(actorCls, "meleerange", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.MeleeRange ?? 44.0), readOnly: true);

        AddField(actorCls, "maxtargetrange", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.MaxTargetRange ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.MaxTargetRange = val.AsInt(); });

        AddField(actorCls, "alpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Alpha ?? 1.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Alpha = (float)val.AsDouble(); }).FastKind = ZScriptNativeFieldFastKind.ActorAlpha;

        AddField(actorCls, "renderstyle", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt((int)(GetEntity(self)?.RenderStyle ?? RenderStyle.Normal)),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.RenderStyle = (RenderStyle)val.AsInt(); });

        AddField(actorCls, "tics", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.GetEffectiveCurrentTick() ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) { e.WakeForTick(); e.FrameState.CurrentTick = val.AsInt(); } }).FastKind = ZScriptNativeFieldFastKind.ActorTics;

        AddField(actorCls, "frame", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (e.ScriptFrame >= 0 ? e.ScriptFrame : e.FrameState.Frame.Frame) : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptFrame = val.AsInt(); });

        var spriteField = AddField(actorCls, "sprite", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : e.FrameState.Frame.SpriteIndex) : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptSpriteIndex = val.AsInt(); });
        spriteField.FastKind = ZScriptNativeFieldFastKind.ActorSprite;
        spriteField.IsTickQuiescencePure = true;

        AddField(actorCls, "movedir", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.MoveDirInt ?? 8),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.MoveDirInt = val.AsInt(); }).FastKind = ZScriptNativeFieldFastKind.ActorMoveDir;

        AddField(actorCls, "curstate", ZScriptType.State, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.FrameState.Frame), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorCurState;
        AddField(actorCls, "spawnstate", ZScriptType.State, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromRef(ResolveActorEntityDef(vm, self)?.SpawnState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorSpawnState;
        AddField(actorCls, "seestate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.SeeState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorSeeState;
        AddField(actorCls, "meleestate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.MeleeState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true);
        AddField(actorCls, "missilestate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.MissileState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true);

        AddField(actorCls, "friendplayer", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Flags.Friendly() == true ? 1 : 0), readOnly: true);
        AddField(actorCls, "tid", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.ThingId ?? 0), readOnly: true);
        AddField(actorCls, "floorz", ZScriptType.Double, ZScriptScope.Play,
            (vm, self) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                return ZScriptValue.FromFloat(GetEntity(self)?.HighestFloorZ ?? 0);
            },
            (_, self, val) => { if (GetEntity(self) is Entity e) e.HighestFloorZ = val.AsDouble(); }).IsTickQuiescencePure = true;
        AddField(actorCls, "ceilingz", ZScriptType.Double, ZScriptScope.Play,
            (vm, self) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                return ZScriptValue.FromFloat(GetEntity(self)?.LowestCeilingZ ?? 0);
            },
            (_, self, val) => { if (GetEntity(self) is Entity e) e.LowestCeilingZ = val.AsDouble(); }).IsTickQuiescencePure = true;

        // Special args[5] array on Actor (used by DynamicLight / Spotlight / special actors)
        AddField(actorCls, "args", ZScriptType.ForArray(ZScriptType.Int), ZScriptScope.Play,
            (_, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.Int, (index, value) =>
                {
                    if (index < 0 || index > 4 || GetEntity(self) is not Entity e)
                        return;

                    var args = e.Args;
                    switch (index)
                    {
                        case 0: args.Arg0 = value.AsInt(); break;
                        case 1: args.Arg1 = value.AsInt(); break;
                        case 2: args.Arg2 = value.AsInt(); break;
                        case 3: args.Arg3 = value.AsInt(); break;
                        case 4: args.Arg4 = value.AsInt(); break;
                    }
                    e.Args = args;
                });
                if (GetEntity(self) is Entity e)
                {
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg0));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg1));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg2));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg3));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg4));
                }
                else
                {
                    arr.Resize(5);
                }
                return ZScriptValue.FromRef(arr);
            });

        AddField(actorCls, "SpotInnerAngle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.SpotInnerAngle ?? 12.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpotInnerAngle = val.AsDouble(); });
        AddField(actorCls, "SpotOuterAngle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.SpotOuterAngle ?? 26.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpotOuterAngle = val.AsDouble(); });

        // Actor pointer references
        AddField(actorCls, "target", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.Target() is Entity t ? GetRuntime(vm)?.GetOrWrapEntity(t) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetTarget(GetEntity(val.RefVal as ZScriptObject)); }).FastKind = ZScriptNativeFieldFastKind.ActorTarget;

        AddField(actorCls, "tracer", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.Tracer() is Entity t ? GetRuntime(vm)?.GetOrWrapEntity(t) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetTracer(GetEntity(val.RefVal as ZScriptObject)); }).FastKind = ZScriptNativeFieldFastKind.ActorTracer;

        AddField(actorCls, "master", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.Master() is Entity m ? GetRuntime(vm)?.GetOrWrapEntity(m) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetMaster(GetEntity(val.RefVal as ZScriptObject)); }).FastKind = ZScriptNativeFieldFastKind.ActorMaster;

        AddField(actorCls, "cursector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                return ZScriptValue.FromRef(GetEntity(self) is Entity e ? GetRuntime(vm)?.WrapSector(e.Sector) : null);
            }, readOnly: true).IsTickQuiescencePure = true;

        AddField(actorCls, "player", ZScriptType.ForClass(playerInfoCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.PlayerObj is { } p && p.PlayerState != PlayerState.Ignore ? GetRuntime(vm)?.WrapPlayer(p) : null),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e && !e.IsDisposed && e.PlayerObj == null &&
                    val.RefVal is ZScriptObject { NativeHost: Player targetPlayer })
                {
                    e.World.EntityManager.PromoteToVoodooDoll(e, targetPlayer.PlayerNumber);
                }
            });

        // Actor boolean flags (`bFLAG`)
        AddActorFlagBit(actorCls, "bSOLID", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag2, (e, v) => e.World.PhysicsManager.SetSolidDynamic(e, v));
        AddActorFlagBit(actorCls, "bSPECIAL", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag1, (e, v) => { e.Flags.SetSpecial(v); e.SyncBlockmapPhysicsState(); });
        AddActorFlagBit(actorCls, "bSHOOTABLE", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag3, (e, v) => { e.Flags.SetShootable(v); e.SyncBlockmapPhysicsState(); });
        AddActorFlagBit(actorCls, "bNOSECTOR", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag4, (e, v) => e.Flags.SetNoSector(v));
        AddActorFlagBit(actorCls, "bNOBLOCKMAP", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag5, (e, v) => e.Flags.SetNoBlockmap(v));
        AddActorFlagBit(actorCls, "bAMBUSH", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag6, (e, v) => e.Flags.SetAmbush(v));
        AddActorFlagBit(actorCls, "bNOGRAVITY", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag7, (e, v) => e.Flags.SetNoGravity(v));
        AddActorFlagBit(actorCls, "bDROPOFF", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag8, (e, v) => e.Flags.SetDropoff(v));
        AddActorFlagBit(actorCls, "bPICKUP", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag9, (e, v) => e.Flags.SetPickup(v));
        AddActorFlagBit(actorCls, "bNOCLIP", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag10, (e, v) => e.Flags.SetNoClip(v));
        AddActorFlagBit(actorCls, "bFLOAT", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag12, (e, v) => e.Flags.SetFloat(v));
        AddActorFlagBit(actorCls, "bMISSILE", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag14, (e, v) => e.Flags.SetMissile(v));
        AddActorFlagBit(actorCls, "bDROPPED", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag15, (e, v) => e.Flags.SetDropped(v));
        AddActorFlagBit(actorCls, "bSHADOW", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag16, (e, v) => e.Flags.SetShadow(v));
        AddActorFlagBit(actorCls, "bNOBLOOD", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag17, (e, v) => e.Flags.SetNoBlood(v));
        AddActorFlagBit(actorCls, "bCORPSE", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag19, (e, v) => e.Flags.SetCorpse(v));
        AddActorFlag(actorCls, "bDONTCORPSE", e => e.DontCorpse, (e, v) => e.DontCorpse = v);
        AddActorFlag(actorCls, "bNOEXPLODEFLOOR", e => e.NoExplodeFloor, (e, v) => e.NoExplodeFloor = v);
        AddActorFlag(actorCls, "bCEILINGHUGGER", e => e.CeilingHugger, (e, v) => e.CeilingHugger = v);
        AddActorFlag(actorCls, "bFLOORHUGGER", e => e.FloorHugger, (e, v) => e.FloorHugger = v);
        AddActorFlag(actorCls, "bBOUNCEONCEILINGS", e => e.BounceOnCeilings, (e, v) => { e.BounceOnCeilings = v; e.RefreshZDoomBounceActive(); });
        AddActorFlagBit(actorCls, "bCOUNTKILL", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag21, (e, v) => e.SetCountKillFlag(v));
        AddActorFlagBit(actorCls, "bSKULLFLY", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag22, (e, v) => e.Flags.SetSkullfly(v));
        AddActorFlagBit(actorCls, "bCOUNTITEM", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag20, (e, v) => e.SetCountItemFlag(v));
        AddActorFlagBit(actorCls, "bINVISIBLE", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag2, (e, v) => e.Flags.SetInvisible(v));
        AddActorFlagBit(actorCls, "bISMONSTER", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag13, (e, v) => e.Flags.SetIsMonster(v));
        AddActorFlagBit(actorCls, "bFRIENDLY", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag14, (e, v) => e.SetFriendlyFlag(v));
        AddActorFlagBit(actorCls, "bDORMANT", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag20, (e, v) => e.Flags.SetDormant(v));
        AddActorFlagBit(actorCls, "bBRIGHT", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag4, (e, v) => e.Flags.SetBright(v));
        AddActorFlagBit(actorCls, "bINVULNERABLE", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag12, (e, v) => e.Flags.SetInvulnerable(v));
        AddActorFlag(actorCls, "bNODAMAGE", e => e.ScriptNoDamage, (e, v) => e.ScriptNoDamage = v);
        AddActorFlag(actorCls, "bNOPAIN",
            e => e.ScriptNoPain || (e.ZDoomFlags & ZDoomEntityFlags.NoPain) != 0,
            (e, v) =>
            {
                e.ScriptNoPain = v;
                SetZDoomFlag(e, ZDoomEntityFlags.NoPain, v);
            }).IsTickQuiescencePure = true;
        AddActorFlag(actorCls, "bFRIGHTENED", e => e.ScriptFrightened, (e, v) => e.ScriptFrightened = v).IsTickQuiescencePure = true;
        AddActorFlagBit(actorCls, "bMISSILEMORE", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag28, (e, v) => e.Flags.SetMissileMore(v));
        AddActorFlagBit(actorCls, "bMISSILEEVENMORE", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag29, (e, v) => e.Flags.SetMissileEvenMore(v));
        AddActorFlagBit(actorCls, "bNORADIUSDMG", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag26, (e, v) => e.Flags.SetNoRadiusDmg(v));
        AddActorFlagBit(actorCls, "bNOTELEPORT", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag1, (e, v) => e.Flags.SetNoTeleport(v));
        AddActorFlag(actorCls, "bNOINTERACTION",
            e => (e.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0 || (e.Flags.NoClip() && e.Flags.NoBlockmap()),
            (e, v) =>
            {
                e.Flags.SetNoClip(v);
                e.Flags.SetNoBlockmap(v);
                e.Flags.SetNoGravity(v);
                SetZDoomFlag(e, ZDoomEntityFlags.NoInteraction, v);
            });
        AddActorFlagBit(actorCls, "bBOSS", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag25, (e, v) => e.Flags.SetBoss(v));
        AddActorFlagBit(actorCls, "bSPAWNCEILING", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag26, (e, v) => e.Flags.SetSpawnCeiling(v));
        AddActorFlagBit(actorCls, "bCOUNTSECRET", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag21, (e, v) => e.Flags.SetCountSecret(v));
        AddActorFlag(actorCls, "bSPAWNFLOAT", _ => false, (_, _) => { });
        AddActorFlag(actorCls, "bBOSSDEATH", e => e.BossDeath, (e, v) => e.BossDeath = v);
        AddActorZDoomFlagBit(actorCls, "bNOTIMEFREEZE", ZDoomEntityFlags.NoTimeFreeze);
        AddActorFlag(actorCls, "bZDOOMTRANS", _ => false, (_, _) => { });
        AddActorZDoomFlagBit(actorCls, "bMOVEWITHSECTOR", ZDoomEntityFlags.MoveWithSector);
        AddActorZDoomFlagBit(actorCls, "bNOBLOCKMONST", ZDoomEntityFlags.NoBlockMonst);
        AddActorZDoomFlagBit(actorCls, "bNOTONAUTOMAP", ZDoomEntityFlags.NoAutomap);
        AddActorFlag(actorCls, "bNOLIFTDROP", _ => false, (_, _) => { });
        AddActorZDoomFlagBit(actorCls, "bNODAMAGETHRUST", ZDoomEntityFlags.NoDamageThrust);
        AddActorZDoomFlagBit(actorCls, "bDONTTHRUST", ZDoomEntityFlags.DontThrust);
        AddActorZDoomFlagBit(actorCls, "bCANNOTPUSH", ZDoomEntityFlags.CannotPush);
        AddActorZDoomFlagBit(actorCls, "bBLOODSPLATTER", ZDoomEntityFlags.BloodSplatter);
        AddActorZDoomFlagBit(actorCls, "bNOICEDEATH", ZDoomEntityFlags.NoIceDeath);
        AddActorZDoomFlagBit(actorCls, "bFLOORCLIP", ZDoomEntityFlags.FloorClip);
        AddActorZDoomFlagBit(actorCls, "bDONTRIP", ZDoomEntityFlags.DontRip);
        AddActorZDoomFlagBit(actorCls, "bHITTRACER", ZDoomEntityFlags.HitTracer);
        AddActorZDoomFlagBit(actorCls, "bHITMASTER", ZDoomEntityFlags.HitMaster);
        AddActorZDoomFlagBit(actorCls, "bHITTARGET", ZDoomEntityFlags.HitTarget);
        AddActorZDoomFlagBit(actorCls, "bPAINLESS", ZDoomEntityFlags.Painless);
        AddActorZDoomFlagBit(actorCls, "bFORCEPAIN", ZDoomEntityFlags.ForcePain);
        AddActorZDoomFlagBit(actorCls, "bTHRUGHOST", ZDoomEntityFlags.ThruGhost);
        AddActorZDoomFlagBit(actorCls, "bNODROPOFF", ZDoomEntityFlags.NoDropoff);
        AddActorFlag(actorCls, "bFLATSPRITE",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.FlatSprite) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.FlatSprite) : (e.RenderFlags & ~(int)ZScriptRenderFlags.FlatSprite),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bWALLSPRITE",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.WallSprite) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.WallSprite) : (e.RenderFlags & ~(int)ZScriptRenderFlags.WallSprite),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bROLLSPRITE",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.RollSprite) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.RollSprite) : (e.RenderFlags & ~(int)ZScriptRenderFlags.RollSprite),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bROLLCENTER",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.RollCenter) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.RollCenter) : (e.RenderFlags & ~(int)ZScriptRenderFlags.RollCenter),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bYFLIP",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.YFlip) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.YFlip) : (e.RenderFlags & ~(int)ZScriptRenderFlags.YFlip),
            wakeOnChange: false);
        var interpAnglesField = AddField(actorCls, "bINTERPOLATEANGLES", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool())
                        e.RenderFlags |= (int)ZScriptRenderFlags.InterpolateAngles;
                    else
                        e.RenderFlags &= ~(int)ZScriptRenderFlags.InterpolateAngles;
                }
            });
        interpAnglesField.FastKind = ZScriptNativeFieldFastKind.ActorRenderFlagBit;
        interpAnglesField.FastFlagMask = (int)ZScriptRenderFlags.InterpolateAngles;

        // Static Actor.GetDefaultByType (returns Actor so Actor fields resolve directly without casts)
        AddMethod(actorCls, "GetDefaultByType", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.Static,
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

        // Static Actor.Spawn (also callable unqualified as Spawn(...) inside Actor subclasses)
        AddMethod(actorCls, "Spawn", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string clsName = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(clsName) || clsName.Equals("None", StringComparison.OrdinalIgnoreCase))
                    return;
                var pos = args.Length > 1 && args[1].RefVal is ZScriptVec3 v ? v.ToVec3D() : Vec3D.Zero;
                bool skipReplacement = args.Length <= 2 || args[2].AsInt() == 0; // NO_REPLACE = 0, ALLOW_REPLACE = 1
                var entity = rt.World.EntityManager.Create(clsName, pos, skipReplacement: skipReplacement,
                    beforeInit: e =>
                    {
                        // Match GZDoom Inventory::BeginPlay(): dynamically spawned Inventory items
                        // start with bDropped = true unless a spawner explicitly clears it.
                        if (e.Definition.IsInventory)
                            e.Flags.SetDropped();
                    });
                if (entity != null)
                {
                    rt.World.EntityManager.QueueFreshSpawn(entity);
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(entity));
                }
            },
            ("type", ZScriptType.Null, null),
            ("pos", ZScriptType.Vector3, null),
            ("replace", ZScriptType.Int, ZScriptValue.FromInt(0)));

        // Actor metadata & utility methods
        AddMethod(actorCls, "SpawnHealth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Entity e
                    ? (e.ScriptSpawnHealthOverride > 0 ? e.ScriptSpawnHealthOverride : e.Properties.Health)
                    : 100);
            });

        AddMethod(actorCls, "GetSpecies", ZScriptType.Name, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string sp = GetEntity(self)?.GetSpeciesName() ?? "None";
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(sp));
            });

        AddMethod(actorCls, "GetDefaultSpeed", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                double spd = 20.0;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length > 0)
                {
                    string name = ReadStringOrName(vm, args[0]);
                    var def = rt.World.EntityManager.DefinitionComposer.GetByName(name);
                    if (def != null)
                        spd = Math.Max(1.0, def.Properties.MissileMovementSpeed > 0 ? def.Properties.MissileMovementSpeed : def.Properties.MonsterMovementSpeed);
                }
                res[0] = ZScriptValue.FromFloat(spd);
            }, ("type", ZScriptType.Null, null));

        AddMethod(actorCls, "ChangeTid", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.World.EntityManager.SetThingId(e, args[0].AsInt());
            }, ("newtid", ZScriptType.Int, null));

        AddMethod(actorCls, "SetShade", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.ScriptShadeColor = unchecked((uint)args[0].AsInt());
                    e.HasStencilColor = true;
                }
            }, ("col", ZScriptType.Color, null)).FastKind = ZScriptNativeMethodFastKind.ActorSetShade;

        AddMethod(actorCls, "GoAwayAndDie", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null) return;
                if (GetEntity(self) is Entity e && !e.IsDisposed)
                    e.World.EntityManager.Destroy(e);
                self.IsDestroyed = true;
            });

        AddMethod(actorCls, "Activate", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                    e.Flags.ClearDormant();
            }, ("activator", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "DeActivate", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                    e.Flags.SetDormant();
            }, ("activator", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "ApplyDamageFactors", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int damage = args.Length >= 3 ? args[2].AsInt() : 0;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length >= 3 && damage > 0)
                {
                    string clsName = ReadStringOrName(vm, args[0]);
                    string dmgType = ReadStringOrName(vm, args[1]);
                    var def = !string.IsNullOrEmpty(clsName) ? rt.World.EntityManager.DefinitionComposer.GetByName(clsName) : null;
                    if (def != null)
                    {
                        if (!string.IsNullOrEmpty(dmgType) &&
                            def.Properties.DamageFactors != null &&
                            def.Properties.DamageFactors.TryGetValue(dmgType, out double typedFactor))
                            damage = (int)(damage * typedFactor);
                        if (def.Properties.DamageFactor != 1.0)
                            damage = (int)(damage * def.Properties.DamageFactor);
                    }
                }
                res[0] = ZScriptValue.FromInt(damage);
            }, ("itemcls", ZScriptType.Null, null), ("damagetype", ZScriptType.Null, null), ("damage", ZScriptType.Int, null), ("defdamage", ZScriptType.Int, ZScriptValue.Zero));

        // Position & Transform methods
        var setOriginMethod = AddMethod(actorCls, "SetOrigin", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0 || args[0].RefVal is not ZScriptVec3 v) return;
                bool moving = args.Length > 1 && args[1].AsBool();
                var newPos = v.ToVec3D();
                if (vm.TraceTickPurity)
                {
                    if (e.Position != newPos || (!moving && e.PrevPosition != newPos))
                        vm.TraceImpure = true;
                    else
                        vm.TraceReadPosition = true;
                }
                if (e.Position == newPos)
                {
                    if (!moving) e.PrevPosition = e.Position;
                    return;
                }
                e.World.PhysicsManager.SetOriginFast(e, newPos, moving);
            }, ("newpos", ZScriptType.Vector3, null), ("moving", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        setOriginMethod.FastKind = ZScriptNativeMethodFastKind.ActorSetOrigin;
        setOriginMethod.IsTickQuiescencePure = true;

        AddMethod(actorCls, "SetXYZ", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is ZScriptVec3 v)
                    e.Position = v.ToVec3D();
            }, ("newpos", ZScriptType.Vector3, null));

        var addZMethod = AddMethod(actorCls, "AddZ", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    double dz = args[0].AsDouble();
                    if (vm.TraceTickPurity && (!ReferenceEquals(e, vm.TraceSelfEntity) || dz != 0.0))
                        vm.TraceImpure = true;
                    e.Position.Z += dz;
                    bool moving = args.Length <= 1 || args[1].AsBool();
                    if (!moving)
                        e.PrevPosition.Z = e.Position.Z;
                }
            }, ("zadd", ZScriptType.Double, null), ("moving", ZScriptType.Bool, ZScriptValue.FromBool(true)));
        addZMethod.IsTickQuiescencePure = true;
        addZMethod.FastKind = ZScriptNativeMethodFastKind.ActorAddZ;

        var instInStateSeq = AddMethod(actorCls, "InStateSequence", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(
                    args.Length >= 2 &&
                    args[0].RefVal is EntityFrame cur &&
                    args[1].RefVal is EntityFrame baseSt &&
                    baseSt.ContainsInSequence(cur, WorldStatic.Frames));
            }, ("newstate", ZScriptType.State, null), ("basestate", ZScriptType.State, null));
        instInStateSeq.FastKind = ZScriptNativeMethodFastKind.InStateSequence;
        instInStateSeq.IsTickQuiescencePure = true;

        // State control
        var resolveStateMethod = AddMethod(actorCls, "ResolveState", ZScriptType.State, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length == 0) return;
                var targetDef = ResolveStateOwnerDef(vm, self);
                if (targetDef == null) return;
                if (args[0].Kind == ZScriptRegKind.Ref && args[0].RefVal == null) return;
                string label = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(label) || label.Equals("None", StringComparison.OrdinalIgnoreCase)) return;
                if (label.Equals("Null", StringComparison.OrdinalIgnoreCase))
                {
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[Constants.NullFrameIndex]);
                    return;
                }
                if (targetDef.States.Labels.TryGetValue(label, out int frameIdx))
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[frameIdx]);
            }, ("label", ZScriptType.Null, null));
        resolveStateMethod.IsTickQuiescencePure = true;
        resolveStateMethod.FastKind = ZScriptNativeMethodFastKind.ActorResolveState;

        var findStateMethod = AddMethod(actorCls, "FindState", ZScriptType.State, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var targetDef = ResolveStateOwnerDef(vm, self);
                if (targetDef == null || args.Length == 0) return;
                string label = ReadStringOrName(vm, args[0]);
                if (targetDef.States.Labels.TryGetValue(label, out int frameIdx))
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[frameIdx]);
            }, ("label", ZScriptType.Null, null));
        findStateMethod.IsTickQuiescencePure = true;
        findStateMethod.FastKind = ZScriptNativeMethodFastKind.ActorFindState;

        AddMethod(actorCls, "SetState", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && !e.IsDisposed && args.Length > 0)
                {
                    var ef = args[0].RefVal as EntityFrame;
                    bool noFunction = args.Length > 1 && args[1].AsBool();
                    res[0] = ZScriptValue.FromBool(ZScriptVm.ExecuteActorSetState(e, ef, noFunction));
                }
                else
                {
                    res[0] = ZScriptValue.FromBool(false);
                }
            }, ("st", ZScriptType.State, null), ("nofunction", ZScriptType.Bool, ZScriptValue.FromBool(false))).FastKind = ZScriptNativeMethodFastKind.ActorSetState;

        AddMethod(actorCls, "SetStateLabel", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    string label = ReadStringOrName(vm, args[0]);
                    res[0] = ZScriptValue.FromBool(e.FrameState.SetState(e, e.Definition, label, warn: false));
                }
                else
                {
                    res[0] = ZScriptValue.FromBool(false);
                }
            }, ("label", ZScriptType.Null, null));

        // Distance & Angle math
        var dist2dMethod = AddMethod(actorCls, "Distance2D", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromFloat(a.Position.XY.Distance(b.Position.XY));
                else
                    res[0] = ZScriptValue.FromFloat(0.0);
            }, ("other", ZScriptType.ForClass(actorCls), null));
        dist2dMethod.IsTransientSafe = true;
        dist2dMethod.FastKind = ZScriptNativeMethodFastKind.ActorDistance2D;

        var dist3dMethod = AddMethod(actorCls, "Distance3D", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromFloat(a.Position.Distance(b.Position));
                else
                    res[0] = ZScriptValue.FromFloat(0.0);
            }, ("other", ZScriptType.ForClass(actorCls), null));
        dist3dMethod.IsTransientSafe = true;
        dist3dMethod.FastKind = ZScriptNativeMethodFastKind.ActorDistance3D;

        AddMethod(actorCls, "AngleTo", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (vm.TraceTickPurity)
                {
                    if (!vm.TraceAllowVisualOrientation)
                    {
                        if (vm.TraceCaptureReason) vm.MarkTraceImpure("Actor.AngleTo");
                        else vm.TraceImpure = true;
                    }
                    else
                    {
                        vm.TraceReadPosition = true;
                    }
                }
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromFloat(a.Position.Angle(b.Position) * ZScriptMath.RadToDeg);
                else
                    res[0] = ZScriptValue.FromFloat(0.0);
            }, ("other", ZScriptType.ForClass(actorCls), null)).IsTickQuiescencePure = true;

        AddMethod(actorCls, "PitchTo", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (vm.TraceTickPurity)
                {
                    if (!vm.TraceAllowVisualOrientation)
                    {
                        if (vm.TraceCaptureReason) vm.MarkTraceImpure("Actor.PitchTo");
                        else vm.TraceImpure = true;
                    }
                    else
                    {
                        vm.TraceReadPosition = true;
                    }
                }
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double zOfs = args.Length > 1 ? args[1].AsDouble() : 0.0;
                    double targetZOfs = args.Length > 2 ? args[2].AsDouble() : 0.0;
                    double dx = b.Position.X - a.Position.X;
                    double dy = b.Position.Y - a.Position.Y;
                    double dz = (b.Position.Z + targetZOfs) - (a.Position.Z + zOfs);
                    double dist2D = Math.Sqrt(dx * dx + dy * dy);
                    res[0] = ZScriptValue.FromFloat(-Math.Atan2(dz, dist2D) * ZScriptMath.RadToDeg);
                }
                else
                {
                    res[0] = ZScriptValue.FromFloat(0.0);
                }
            }, ("other", ZScriptType.ForClass(actorCls), null), ("zofs", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("targetzofs", ZScriptType.Double, ZScriptValue.FromFloat(0))).IsTickQuiescencePure = true;

        AddMethod(actorCls, "Vec2To", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(b.Position.X - a.Position.X, b.Position.Y - a.Position.Y));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Vec3To", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(b.Position.X - a.Position.X, b.Position.Y - a.Position.Y, b.Position.Z - a.Position.Z));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "VelFromAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double spd = args.Length > 0 ? args[0].AsDouble() : e.MonsterMovementSpeed;
                double angRad = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : e.AngleRadians;
                e.Velocity.X = Math.Cos(angRad) * spd;
                e.Velocity.Y = Math.Sin(angRad) * spd;
                e.WakeForTick();
            }, ("speed", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0)));

        var checkSightMethod = AddMethod(actorCls, "CheckSight", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromBool(a.World.CheckLineOfSight(a, b));
                else
                    res[0] = ZScriptValue.FromBool(false);
            }, ("other", ZScriptType.ForClass(actorCls), null));
        checkSightMethod.IsTransientSafe = true;
        checkSightMethod.FastKind = ZScriptNativeMethodFastKind.ActorCheckSight;

        // FLineTraceData struct fields, constants + Actor.LineTrace
        RegisterTraceConstants(lineTraceDataCls.Constants);
        RegisterLineTraceFlagConstants(lineTraceDataCls.Constants);
        AddScriptStructField(lineTraceDataCls, "HitType", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "HitActor", ZScriptType.ForClass(actorCls));
        AddScriptStructField(lineTraceDataCls, "HitLocation", ZScriptType.Vector3);
        AddScriptStructField(lineTraceDataCls, "HitDir", ZScriptType.Vector3);
        AddScriptStructField(lineTraceDataCls, "Distance", ZScriptType.Double);
        AddScriptStructField(lineTraceDataCls, "HitLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(lineTraceDataCls, "HitSector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(lineTraceDataCls, "LineSide", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "LinePart", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "HitTexture", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(lineTraceDataCls, "NumPortals", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "SectorPlane", ZScriptType.Int);

        AddMethod(actorCls, "LineTrace", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                double angRad = args[0].AsDouble() * ZScriptMath.DegToRad;
                double dist = Math.Max(0.0, args[1].AsDouble());
                double pitchRad = args.Length > 2 ? -args[2].AsDouble() * ZScriptMath.DegToRad : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                double offsetZ = args.Length > 4 ? args[4].AsDouble() : 0.0;
                double offsetFwd = args.Length > 5 ? args[5].AsDouble() : 0.0;
                double offsetSide = args.Length > 6 ? args[6].AsDouble() : 0.0;
                var td = args.Length > 7 ? args[7].RefVal as ZScriptObject : null;

                double ca = Math.Cos(angRad), sa = Math.Sin(angRad);
                Vec3D start = (flags & 64) != 0 // TRF_ABSPOSITION
                    ? new Vec3D(offsetFwd, offsetSide, offsetZ)
                    : ((flags & 128) != 0 // TRF_ABSOFFSET
                        ? new Vec3D(e.Position.X + offsetFwd, e.Position.Y + offsetSide, e.Position.Z + offsetZ)
                        : new Vec3D(e.Position.X + ca * offsetFwd + sa * offsetSide, e.Position.Y + sa * offsetFwd - ca * offsetSide, e.Position.Z + offsetZ));
                Vec3D dir = Vec3D.UnitSphere(angRad, pitchRad);
                var trace = ExecuteWorldTrace(e.World, e, start, dir, dist, flags, noSky: (flags & 32) != 0);

                if (td != null)
                {
                    var rt = GetRuntime(vm);
                    SetStructField(td, "HitType", ZScriptValue.FromInt(trace.HitType));
                    SetStructField(td, "HitActor", trace.HitActor != null && rt != null ? ZScriptValue.FromRef(rt.GetOrWrapEntity(trace.HitActor)) : ZScriptValue.Null);
                    SetStructField(td, "HitLocation", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(trace.HitPos)));
                    SetStructField(td, "HitDir", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(dir)));
                    SetStructField(td, "Distance", ZScriptValue.FromFloat(trace.Distance));
                    SetStructField(td, "HitLine", trace.HitLine != null && rt != null ? ZScriptValue.FromRef(rt.WrapLine(trace.HitLine)) : ZScriptValue.Null);
                    SetStructField(td, "HitSector", trace.HitSector != null && rt != null ? ZScriptValue.FromRef(rt.WrapSector(trace.HitSector)) : ZScriptValue.Null);
                    SetStructField(td, "LineSide", ZScriptValue.FromInt(trace.LineSide));
                    SetStructField(td, "LinePart", ZScriptValue.FromInt(trace.LinePart));
                    SetStructField(td, "Hit3DFloor", trace.Hit3DFloorObj != null && rt != null ? ZScriptValue.FromRef(rt.WrapSector3D(trace.Hit3DFloorObj)) : ZScriptValue.Null);
                    SetStructField(td, "HitTexture", rt != null ? ZScriptValue.FromRef(rt.CreateTextureId(trace.HitTexture)) : ZScriptValue.Null);
                }

                res[0] = ZScriptValue.FromBool(trace.HitType != 0);
            },
            ("angle", ZScriptType.Double, null), ("distance", ZScriptType.Double, null), ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)), ("offsetz", ZScriptType.Double, ZScriptValue.FromFloat(0)),
            ("offsetforward", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("offsetside", ZScriptType.Double, ZScriptValue.FromFloat(0)),
            ("data", ZScriptType.ForClass(lineTraceDataCls), null));


        RegisterActorActionFunctions(actorCls, invCls, weaponCls, playerPawnCls, sectorCls, lineCls, texIdCls, playerInfoCls, lineTraceDataCls, spotLightCls);
    }

    private static Helion.World.Entities.Definition.EntityDefinition? ResolveStateOwnerDef(ZScriptVm vm, ZScriptObject? self)
    {
        // Explicit Weapon receiver (e.g. wp.FindState("Ready") from EventHandler or another actor)
        if (self?.NativeHost is Weapon selfWeapon)
            return selfWeapon.Definition;

        // Inside a weapon/overlay action method, self is the owning Player while CurrentInvoker is the Weapon.
        if (vm.CurrentInvoker != null)
        {
            if (vm.CurrentInvoker.NativeHost is Weapon invWeapon)
            {
                if (self == null || ReferenceEquals(self.NativeHost, invWeapon.Owner))
                    return invWeapon.Definition;
            }
            else if (self == null || ReferenceEquals(self, vm.CurrentInvoker))
            {
                var rt = GetRuntime(vm);
                var invDef = rt?.World.EntityManager.DefinitionComposer.GetByName(vm.CurrentInvoker.Class.Name);
                if (invDef != null)
                    return invDef;
            }
        }

        if (GetEntity(self) is Entity selfEntity)
            return selfEntity.Definition;

        if (self != null)
        {
            var rt = GetRuntime(vm);
            var clsDef = rt?.World.EntityManager.DefinitionComposer.GetByName(self.Class.Name);
            if (clsDef != null)
                return clsDef;
        }

        return null;
    }

    private static bool ExecuteAcsFromZScript(ZScriptVm vm, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, bool named, bool always)
    {
        var rt = GetRuntime(vm);
        if (rt == null || args.Length == 0)
            return false;

        var activator = GetEntity(self) ?? rt.World.Player;
        uint mapNum = args.Length > 1 ? unchecked((uint)args[1].AsInt()) : 0u;
        if (mapNum == 0)
            mapNum = (uint)rt.World.MapInfo.LevelNumber;

        int argCount = Math.Clamp(args.Length - 2, 0, 4);
        uint[] scriptArgs = argCount > 0 ? new uint[argCount] : [];
        for (int i = 0; i < argCount; i++)
            scriptArgs[i] = unchecked((uint)args[i + 2].AsInt());

        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(activator, null, true);
        if (named)
        {
            string scriptName = ReadStringOrName(vm, args[0]);
            if (string.IsNullOrEmpty(scriptName))
                return false;
            return always
                ? rt.World.AcsExecutor.ScriptStartForced(scriptName, 0, mapNum, scriptArgs, threadInfo)
                : rt.World.AcsExecutor.ScriptStart(scriptName, 0, mapNum, scriptArgs, threadInfo);
        }

        uint scriptNum = unchecked((uint)args[0].AsInt());
        return always
            ? rt.World.AcsExecutor.ScriptStartForced(scriptNum, 0, mapNum, scriptArgs, threadInfo)
            : rt.World.AcsExecutor.ScriptStart(scriptNum, 0, mapNum, scriptArgs, threadInfo);
    }

    private static void SetZDoomFlag(Entity e, ZDoomEntityFlags flag, bool value)
    {
        if (value) e.ZDoomFlags |= flag;
        else e.ZDoomFlags &= ~flag;
    }

    private struct WorldTraceHit
    {
        public int HitType;
        public Vec3D HitPos;
        public double Distance;
        public double Fraction;
        public Entity? HitActor;
        public Line? HitLine;
        public Sector? HitSector;
        public int LineSide;
        public int LinePart;
        public bool Hit3DFloor;
        public Sector3D? Hit3DFloorObj;
        public int HitTexture;
    }

    private static WorldTraceHit ExecuteWorldTrace(IWorld world, Entity? shooter, Vec3D start, Vec3D dir, double maxDist, int flags, bool noSky = false, Sector? startSector = null)
    {
        var hit = new WorldTraceHit
        {
            HitType = 0,
            HitPos = start + dir * maxDist,
            Distance = maxDist,
            Fraction = 1.0
        };

        if (maxDist <= 0.0)
            return hit;

        double len = dir.Length();
        if (len > 1e-9 && Math.Abs(len - 1.0) > 1e-6)
            dir /= len;

        Vec3D end = start + dir * maxDist;
        double angRad = Math.Atan2(dir.Y, dir.X);
        double horizLen = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
        double pitchRad = Math.Atan2(dir.Z, Math.Max(1e-9, horizLen));
        double bestT = maxDist;

        var traceEntity = shooter ?? world.Player;
        if (traceEntity != null && !traceEntity.IsDisposed)
        {
            Vec3D geomHit = Vec3D.Zero;
            // FireHitScan multiplies bi.SegTime by `distance` to compute 2D horizontal distance along Seg2D(start.XY, end.XY),
            // and multiplies that by tanPitch to obtain deltaZ. Since end = start + dir * maxDist has 2D length horizLen * maxDist,
            // pass horizDist = horizLen * maxDist and exact tanPitch = dir.Z / horizLen so 3D line crossings match exact ray Z at all pitches.
            double horizDist = horizLen * maxDist;
            double tanPitch = horizLen > 1e-9 ? dir.Z / horizLen : Math.Sign(dir.Z) * 1e6;
            Sector resolvedStartSector = startSector ?? world.ToSubsector(start.X, start.Y).Sector;
            var hitOpts = HitScanOptions.IgnoreEntities | (noSky ? HitScanOptions.Default : HitScanOptions.NoIgnoreSky);
            var bi = world.FireHitScan(traceEntity, start, end, angRad, pitchRad, horizDist, Constants.HitscanTestDamage,
                hitOpts, tanPitch, ref geomHit, out var hitSector, out var hitPlane3D, startSector: resolvedStartSector);
            bool hasLineHit = bi.HasValue && bi.Value.GetIndex(out _) == IntersectType.Line;
            if (hasLineHit || hitSector != null || hitPlane3D != null)
            {
                double geomT = start.Distance(geomHit);
                if (geomT >= 0.0 && geomT <= bestT)
                {
                    bestT = geomT;
                    hit.HitPos = geomHit;
                    if (hitPlane3D != null)
                    {
                        hit.HitType = hitPlane3D.Facing == SectorPlaneFace.Floor ? 1 : 2;
                        hit.HitSector = hitPlane3D.Sector;
                        hit.Hit3DFloor = true;
                        if (hitPlane3D.Sector.Sectors3D.Length > 0)
                        {
                            for (int s3i = 0; s3i < hitPlane3D.Sector.Sectors3D.Length; s3i++)
                            {
                                var s3 = hitPlane3D.Sector.Sectors3D[s3i];
                                if (ReferenceEquals(s3.ControlTop, hitPlane3D) || ReferenceEquals(s3.ControlBottom, hitPlane3D))
                                {
                                    hit.Hit3DFloorObj = s3;
                                    break;
                                }
                            }
                            hit.Hit3DFloorObj ??= hitPlane3D.Sector.Sectors3D[0];
                        }
                        hit.HitTexture = hitPlane3D.TextureHandle;
                    }
                    else if (hitSector != null)
                    {
                        bool isFloor = dir.Z < 0;
                        hit.HitSector = hitSector;
                        hit.HitTexture = isFloor ? hitSector.Floor.TextureHandle : hitSector.Ceiling.TextureHandle;
                        bool isSky = world.ArchiveCollection.TextureManager.IsSkyTexture(hit.HitTexture);
                        if (isSky)
                            hit.HitType = noSky ? 0 : 6; // TRACE_HasHitSky
                        else
                            hit.HitType = isFloor ? 1 : 2;
                    }
                    else if (hasLineHit)
                    {
                        hit.HitType = 3; // TRACE_HitWall
                        if (bi!.Value.GetIndex(out int blockLineIdx) == IntersectType.Line &&
                            (uint)blockLineIdx < (uint)world.Blockmap.BlockLines.Length)
                        {
                            int lineId = world.Blockmap.BlockLines[blockLineIdx].LineId;
                            if ((uint)lineId < (uint)world.Lines.Count)
                            {
                                var line = world.Lines[lineId];
                                hit.HitLine = line;
                                bool onBack = line.Back != null && line.Segment.OnRight(start.XY);
                                hit.LineSide = onBack ? 1 : 0;
                                var side = onBack ? line.Back! : line.Front;
                                hit.HitSector = side.Sector;
                                var otherSide = onBack ? line.Front : line.Back;
                                if (otherSide == null)
                                {
                                    hit.LinePart = 0; // TIER_Middle
                                    hit.HitTexture = side.Middle.TextureHandle;
                                }
                                else if (geomHit.Z > side.Sector.Ceiling.Z &&
                                    world.ArchiveCollection.TextureManager.IsSkyTexture(side.Sector.Ceiling.TextureHandle))
                                {
                                    hit.LinePart = 1; // TIER_Upper
                                    hit.HitTexture = side.Sector.Ceiling.TextureHandle;
                                    hit.HitType = noSky ? 0 : 6; // TRACE_HasHitSky
                                }
                                else if (geomHit.Z < side.Sector.Floor.Z &&
                                    world.ArchiveCollection.TextureManager.IsSkyTexture(side.Sector.Floor.TextureHandle))
                                {
                                    hit.LinePart = 2; // TIER_Lower
                                    hit.HitTexture = side.Sector.Floor.TextureHandle;
                                    hit.HitType = noSky ? 0 : 6; // TRACE_HasHitSky
                                }
                                else if (geomHit.Z > otherSide.Sector.Ceiling.Z)
                                {
                                    hit.LinePart = 1; // TIER_Upper
                                    if (world.ArchiveCollection.TextureManager.IsSkyTexture(side.Sector.Ceiling.TextureHandle) &&
                                        world.ArchiveCollection.TextureManager.IsSkyTexture(otherSide.Sector.Ceiling.TextureHandle))
                                    {
                                        hit.HitTexture = side.Sector.Ceiling.TextureHandle;
                                        hit.HitType = noSky ? 0 : 6; // TRACE_HasHitSky
                                    }
                                    else
                                    {
                                        hit.HitTexture = side.Upper.TextureHandle;
                                    }
                                }
                                else if (geomHit.Z < otherSide.Sector.Floor.Z)
                                {
                                    hit.LinePart = 2; // TIER_Lower
                                    if (world.ArchiveCollection.TextureManager.IsSkyTexture(side.Sector.Floor.TextureHandle) &&
                                        world.ArchiveCollection.TextureManager.IsSkyTexture(otherSide.Sector.Floor.TextureHandle))
                                    {
                                        hit.HitTexture = side.Sector.Floor.TextureHandle;
                                        hit.HitType = noSky ? 0 : 6; // TRACE_HasHitSky
                                    }
                                    else
                                    {
                                        hit.HitTexture = side.Lower.TextureHandle;
                                    }
                                }
                                else
                                {
                                    hit.LinePart = 0; // TIER_Middle
                                    hit.HitTexture = side.Middle.TextureHandle;
                                }
                            }
                        }
                    }

                    if (hit.HitType == 0)
                    {
                        bestT = maxDist;
                        hit.HitPos = end;
                        hit.HitLine = null;
                        hit.HitSector = null;
                        hit.HitTexture = 0;
                    }
                }
            }
        }

        bool thruActors = (flags & 2) != 0;   // TRF_THRUACTORS
        bool allActors = (flags & 1) != 0;    // TRF_ALLACTORS
        bool solidActors = (flags & 16) != 0; // TRF_SOLIDACTORS
        if (!thruActors)
        {
            double invDx = Math.Abs(dir.X) > 1e-9 ? 1.0 / dir.X : double.PositiveInfinity;
            double invDy = Math.Abs(dir.Y) > 1e-9 ? 1.0 / dir.Y : double.PositiveInfinity;
            double invDz = Math.Abs(dir.Z) > 1e-9 ? 1.0 / dir.Z : double.PositiveInfinity;

            Vec3D rayEnd = start + dir * bestT;
            if (world.TryClipSegmentToBlockmap(start.XY, rayEnd.XY, out var clipStart, out var clipEnd))
            {
                var bm = world.Blockmap;
                var entities = world.DataCache.Entities;
                int checkCounter = ++WorldStatic.CheckCounter;
                var segIt = new BlockmapSegIterator(bm, new Seg2D(clipStart, clipEnd));
                int blockIndex;
                while ((blockIndex = segIt.NextIndex()) != -1)
                {
                    ref var block = ref bm.Entities[blockIndex];
                    int indicesLen = allActors ? block.EntityIndicesLength : block.PhysicsEntityIndicesLength;
                    for (int i = indicesLen - 1; i >= 0; i--)
                    {
                        var ent = allActors ? entities[block.EntityIndices[i]] : block.PhysicsEntities[i];
                        if (ent.BlockmapCount == checkCounter)
                            continue;
                        ent.BlockmapCount = checkCounter;

                        if (ent.IsDisposed || ReferenceEquals(ent, shooter))
                            continue;
                        if (allActors)
                        {
                            if ((ent.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0)
                                continue;
                        }
                        else if (solidActors)
                        {
                            if (!ent.Flags.Solid())
                                continue;
                        }
                        else if (!ent.Flags.Shootable())
                        {
                            continue;
                        }

                        double tMin = 0.0;
                        double tMax = bestT;
                        if (!RayAxisSlab(start.X, invDx, ent.Position.X - ent.Radius, ent.Position.X + ent.Radius, ref tMin, ref tMax))
                            continue;
                        if (!RayAxisSlab(start.Y, invDy, ent.Position.Y - ent.Radius, ent.Position.Y + ent.Radius, ref tMin, ref tMax))
                            continue;
                        if (!RayAxisSlab(start.Z, invDz, ent.Position.Z, ent.Position.Z + Math.Max(1.0, ent.Height), ref tMin, ref tMax))
                            continue;

                        if (tMin >= 0.0 && tMin < bestT)
                        {
                            bestT = tMin;
                            hit.HitActor = ent;
                            hit.HitLine = null;
                            hit.HitSector = ent.Sector;
                            hit.HitType = 4; // TRACE_HitActor
                            hit.HitPos = start + dir * bestT;
                            hit.HitTexture = 0;
                            hit.Hit3DFloor = false;
                        }
                    }
                }
            }
        }

        hit.Distance = bestT;
        hit.Fraction = maxDist > 0.0 ? Math.Clamp(bestT / maxDist, 0.0, 1.0) : 1.0;
        if (hit.HitSector == null)
            hit.HitSector = world.ToSubsector(hit.HitPos.X, hit.HitPos.Y).Sector;
        return hit;
    }

    private static bool RayAxisSlab(double origin, double invDir, double minVal, double maxVal, ref double tMin, ref double tMax)
    {
        if (double.IsInfinity(invDir))
            return origin >= minVal && origin <= maxVal;

        double t1 = (minVal - origin) * invDir;
        double t2 = (maxVal - origin) * invDir;
        if (t1 > t2)
            (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }

    internal static string? ResolveStateLabelArg(ZScriptVm vm, in ZScriptValue arg)
    {
        return arg.Kind switch
        {
            ZScriptRegKind.String => arg.StringVal,
            ZScriptRegKind.Int when arg.IntVal >= ZScriptNameTable.NameIdBase &&
                vm.Program.Names.TryGetName((int)arg.IntVal, out string nameStr) => nameStr,
            ZScriptRegKind.Int when arg.IntVal == ZScriptNameTable.NoneId => null,
            ZScriptRegKind.Ref when arg.RefVal == null => null,
            _ => arg.AsString()
        };
    }

    private static EntityFrame? ResolveJumpTarget(ZScriptVm vm, ZScriptObject? self, in ZScriptValue arg)
    {
        var def = ResolveStateOwnerDef(vm, self);
        if (arg.Kind == ZScriptRegKind.Int)
        {
            int rawInt = arg.AsInt();
            if (rawInt >= ZScriptNameTable.NameIdBase &&
                vm.Program.Names.TryGetName(rawInt, out string maybeName))
            {
                if (maybeName.Equals("Null", StringComparison.OrdinalIgnoreCase))
                    return WorldStatic.Frames[Constants.NullFrameIndex];
                if (def != null && def.States.Labels.TryGetValue(maybeName, out int namedIdx))
                    return WorldStatic.Frames[namedIdx];
                return null;
            }

            // Integer offset from current frame: A_Jump(127, 3)
            int curIdx = -1;
            if (vm.CurrentStateFrameIndex >= 0)
                curIdx = vm.CurrentStateFrameIndex;
            else if (vm.CurrentInvoker?.NativeHost is Weapon w)
                curIdx = w.FrameState.FrameIndex;
            else if (GetEntity(self) is Entity e)
                curIdx = e.FrameState.FrameIndex;

            int targetIdx = curIdx + rawInt;
            if (curIdx >= 0 && (uint)curIdx < (uint)WorldStatic.Frames.Count &&
                (uint)targetIdx < (uint)WorldStatic.Frames.Count)
            {
                var curFrame = WorldStatic.Frames[curIdx];
                var targetFrame = WorldStatic.Frames[targetIdx];
                if (string.IsNullOrEmpty(curFrame.VanillaActorName) ||
                    curFrame.VanillaActorName.Equals(targetFrame.VanillaActorName, StringComparison.OrdinalIgnoreCase))
                {
                    return targetFrame;
                }
            }
            return null;
        }

        string label = ReadStringOrName(vm, arg);
        if (string.IsNullOrEmpty(label))
            return null;
        if (label.Equals("Null", StringComparison.OrdinalIgnoreCase))
            return WorldStatic.Frames[Constants.NullFrameIndex];
        if (def != null && def.States.Labels.TryGetValue(label, out int idx))
            return WorldStatic.Frames[idx];
        return null;
    }

    private static ZScriptFieldInfo AddActorFlag(ZScriptClass actorCls, string name, Func<Entity, bool> getter, Action<Entity, bool> setter, bool wakeOnChange = true)
    {
        return AddField(actorCls, name, ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && getter(e)),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    bool newVal = val.AsBool();
                    if (getter(e) != newVal)
                    {
                        setter(e, newVal);
                        if (wakeOnChange)
                            e.WakeForTick();
                    }
                }
            });
    }

    private static void AddActorFlagBit(ZScriptClass actorCls, string name, ZScriptNativeFieldFastKind fastKind, int mask, Action<Entity, bool> setter)
    {
        ZScriptNativeGetter getter = fastKind switch
        {
            ZScriptNativeFieldFastKind.ActorFlags1Bit => (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Flags1 & mask) != 0),
            ZScriptNativeFieldFastKind.ActorFlags2Bit => (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Flags2 & mask) != 0),
            _ => (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Flags3 & mask) != 0)
        };
        var field = AddField(actorCls, name, ZScriptType.Bool, ZScriptScope.Play, getter,
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    bool oldVal = fastKind switch
                    {
                        ZScriptNativeFieldFastKind.ActorFlags1Bit => (e.Flags.Flags1 & mask) != 0,
                        ZScriptNativeFieldFastKind.ActorFlags2Bit => (e.Flags.Flags2 & mask) != 0,
                        _ => (e.Flags.Flags3 & mask) != 0
                    };
                    bool newVal = val.AsBool();
                    if (oldVal != newVal)
                    {
                        setter(e, newVal);
                        e.WakeForTick();
                    }
                }
            });
        field.FastKind = fastKind;
        field.FastFlagMask = mask;
    }

    private static void AddActorZDoomFlagBit(ZScriptClass actorCls, string name, ZDoomEntityFlags flag)
    {
        AddActorFlag(actorCls, name, e => (e.ZDoomFlags & flag) != 0, (e, v) => SetZDoomFlag(e, flag, v));
        if (actorCls.FieldsByName.TryGetValue(name, out var field))
        {
            field.FastKind = ZScriptNativeFieldFastKind.ActorZDoomFlagBit;
            field.FastFlagMask = (int)flag;
        }
    }

    internal static Entity? FindAimTarget(Entity shooter, double range)
    {
        if (range <= 0.0 || shooter.IsDisposed)
            return null;

        Vec3D start = shooter.Position + new Vec3D(0, 0, shooter is Player p ? p.ViewZ : shooter.Height * 0.5);
        double pitch = shooter is Player pl ? pl.PitchRadians : 0.0;
        if (shooter is Player || Math.Abs(pitch) > 1e-6 || WorldStatic.Sector3D)
        {
            Vec3D dir3 = Vec3D.UnitSphere(shooter.AngleRadians, pitch);
            var hit = ExecuteWorldTrace(shooter.World, shooter, start, dir3, range, 0);
            return hit.HitActor;
        }

        // Fast single-pass, cell-by-cell early-out horizontal raycast for non-player AimTarget().
        // Terminates immediately once cell entry distance exceeds the closest blocking line or shootable actor.
        double dirX = Math.Cos(shooter.AngleRadians);
        double dirY = Math.Sin(shooter.AngleRadians);
        Vec2D endXY = new(start.X + dirX * range, start.Y + dirY * range);
        var world = shooter.World;
        if (!world.TryClipSegmentToBlockmap(start.XY, endXY, out var clipStart, out var clipEnd))
            return null;

        var bm = world.Blockmap;
        var entities = world.DataCache.Entities;
        var blockLines = bm.BlockLines;
        var checkedLines = WorldStatic.CheckedLines;
        int checkCounter = ++WorldStatic.CheckCounter;
        var fullSeg = new Seg2D(start.XY, endXY);
        var segIt = new BlockmapSegIterator(bm, new Seg2D(clipStart, clipEnd));

        double invDx = Math.Abs(dirX) > 1e-9 ? 1.0 / dirX : double.PositiveInfinity;
        double invDy = Math.Abs(dirY) > 1e-9 ? 1.0 / dirY : double.PositiveInfinity;
        double bestT = range;
        Entity? bestActor = null;
        int bmWidth = bm.Width;
        int bmDim = bm.Dimension;
        int bmShift = bm.DimensionShift;
        double bmOriginX = bm.Origin.X;
        double bmOriginY = bm.Origin.Y;
        double rayZ = start.Z;

        int blockIndex;
        while ((blockIndex = segIt.NextIndex()) != -1)
        {
            int bx = blockIndex % bmWidth;
            int by = blockIndex / bmWidth;
            double cellMinX = bmOriginX + (bx << bmShift);
            double cellMinY = bmOriginY + (by << bmShift);
            double tEnter = 0.0;
            double tExit = bestT;
            if (!RayAxisSlab(start.X, invDx, cellMinX, cellMinX + bmDim, ref tEnter, ref tExit) ||
                !RayAxisSlab(start.Y, invDy, cellMinY, cellMinY + bmDim, ref tEnter, ref tExit))
            {
                break;
            }

            ref var blockLineRange = ref bm.Lines[blockIndex];
            int lineEnd = blockLineRange.BlockLineIndex + blockLineRange.BlockLineCount;
            for (int i = blockLineRange.BlockLineIndex; i < lineEnd; i++)
            {
                ref var line = ref blockLines[i];
                if (checkedLines[line.LineId] == checkCounter)
                    continue;
                checkedLines[line.LineId] = checkCounter;

                if (!fullSeg.IntersectionInclusive(line.Segment.Start.X, line.Segment.Start.Y, line.Segment.End.X, line.Segment.End.Y, out double segT))
                    continue;

                double distT = segT * range;
                if (distT < 0.0 || distT >= bestT)
                    continue;

                bool blocks = line.OneSided || line.BlockFlags.Everything || line.BackSector == null ||
                    rayZ <= Math.Max(line.FrontSector.Floor.Z, line.BackSector.Floor.Z) ||
                    rayZ >= Math.Min(line.FrontSector.Ceiling.Z, line.BackSector.Ceiling.Z);
                if (blocks)
                {
                    bestT = distT;
                    bestActor = null;
                }
            }

            ref var blockEnts = ref bm.Entities[blockIndex];
            var physEnts = blockEnts.PhysicsEntities;
            for (int i = blockEnts.PhysicsEntityIndicesLength - 1; i >= 0; i--)
            {
                var ent = physEnts[i];
                if (ent.BlockmapCount == checkCounter)
                    continue;
                ent.BlockmapCount = checkCounter;

                if (!ent.Flags.Shootable() || ent.IsDisposed || ReferenceEquals(ent, shooter))
                    continue;

                if (rayZ < ent.Position.Z || rayZ > ent.Position.Z + Math.Max(1.0, ent.Height))
                    continue;

                double tMin = 0.0;
                double tMax = bestT;
                double r = ent.Radius;
                if (!RayAxisSlab(start.X, invDx, ent.Position.X - r, ent.Position.X + r, ref tMin, ref tMax))
                    continue;
                if (!RayAxisSlab(start.Y, invDy, ent.Position.Y - r, ent.Position.Y + r, ref tMin, ref tMax))
                    continue;

                if (tMin >= 0.0 && tMin < bestT)
                {
                    bestT = tMin;
                    bestActor = ent;
                }
            }
        }

        return bestActor;
    }
}
