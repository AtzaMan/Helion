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
    private static void RegisterLevelAndGeometryBindings(
        ZScriptClass levelCls, ZScriptClass gameInfoCls, ZScriptClass sectorCls, ZScriptClass secPlaneCls,
        ZScriptClass f3dFloorCls, ZScriptClass lineCls, ZScriptClass sideCls, ZScriptClass vertexCls,
        ZScriptClass actorCls, ZScriptClass texIdCls, ZScriptClass particleParamsCls,
        ZScriptClass sectorTagIterCls, ZScriptClass lineIdIterCls)
    {
        // FSpawnParticleParams struct fields
        AddScriptStructField(particleParamsCls, "color1", ZScriptType.Color);
        AddScriptStructField(particleParamsCls, "texture", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(particleParamsCls, "style", ZScriptType.Int);
        AddScriptStructField(particleParamsCls, "flags", ZScriptType.Int);
        AddScriptStructField(particleParamsCls, "lifetime", ZScriptType.Int);
        AddScriptStructField(particleParamsCls, "size", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "sizestep", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "pos", ZScriptType.Vector3);
        AddScriptStructField(particleParamsCls, "vel", ZScriptType.Vector3);
        AddScriptStructField(particleParamsCls, "accel", ZScriptType.Vector3);
        AddScriptStructField(particleParamsCls, "startalpha", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "fadestep", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "startroll", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "rollvel", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "rollacc", ZScriptType.Double);

        AddField(levelCls, "time", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelTime ?? 0), readOnly: true).FastKind = ZScriptNativeFieldFastKind.LevelMapTime;
        AddField(levelCls, "maptime", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelTime ?? 0), readOnly: true).FastKind = ZScriptNativeFieldFastKind.LevelMapTime;
        AddField(levelCls, "totaltime", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.GlobalData.TotalTime ?? 0), readOnly: true);
        AddField(levelCls, "mapname", ZScriptType.String, ZScriptScope.Data, (vm, _) => ZScriptValue.FromString(GetRuntime(vm)?.World.MapName ?? string.Empty), readOnly: true);
        AddField(levelCls, "levelname", ZScriptType.String, ZScriptScope.Data, (vm, _) => ZScriptValue.FromString(GetRuntime(vm)?.World.MapInfo.NiceName ?? GetRuntime(vm)?.World.MapName ?? string.Empty), readOnly: true);
        AddField(levelCls, "levelnum", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.MapInfo.LevelNumber ?? 0), readOnly: true);
        AddField(levelCls, "cluster", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.MapInfo.Cluster ?? 0), readOnly: true);
        AddField(levelCls, "frozen", ZScriptType.Bool, ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.GlobalFreeze ?? false),
            (vm, _, val) => { if (GetRuntime(vm) is { } rt) rt.GlobalFreeze = val.AsBool(); });
        AddField(levelCls, "gravity", ZScriptType.Double, ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromFloat((GetRuntime(vm)?.World.Gravity ?? 1.0) * 800.0),
            (vm, _, val) => { GetRuntime(vm)?.World.SetGravity(val.AsDouble() / 800.0); });
        AddField(levelCls, "aircontrol", ZScriptType.Double, ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromFloat(GetRuntime(vm)?.World.ScriptAirControl ?? Player.AirControl),
            (vm, _, val) => { if (GetRuntime(vm) is { } rt) rt.World.ScriptAirControl = val.AsDouble(); });
        AddField(levelCls, "Total_Monsters", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.TotalMonsters ?? 0), readOnly: true);
        AddField(levelCls, "Killed_Monsters", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.KillCount ?? 0), readOnly: true);
        AddField(levelCls, "Total_Items", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.TotalItems ?? 0), readOnly: true);
        AddField(levelCls, "Found_Items", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.ItemCount ?? 0), readOnly: true);
        AddField(levelCls, "Total_Secrets", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.TotalSecrets ?? 0), readOnly: true);
        AddField(levelCls, "Found_Secrets", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.SecretCount ?? 0), readOnly: true);
        AddField(levelCls, "nomonsters", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.World is { } w && (w.Config.Game.NoMonsters.Value || w.Config.Game.NoMonstersLevel.Value)), readOnly: true);

        AddField(levelCls, "Sectors", ZScriptType.ForArray(ZScriptType.ForClass(sectorCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetSectorsArray()), readOnly: true);
        AddField(levelCls, "Lines", ZScriptType.ForArray(ZScriptType.ForClass(lineCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetLinesArray()), readOnly: true);
        AddField(levelCls, "Sides", ZScriptType.ForArray(ZScriptType.ForClass(sideCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetSidesArray()), readOnly: true);
        AddField(levelCls, "Vertices", ZScriptType.ForArray(ZScriptType.ForClass(vertexCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetVerticesArray()), readOnly: true);

        AddField(gameInfoCls, "gametype", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) =>
            {
                var iwad = GetRuntime(vm)?.World.ArchiveCollection.IWadInfo.IWadBaseType ?? IWadBaseType.Doom2;
                int gt = iwad == IWadBaseType.ChexQuest ? 16 : 1; // GAME_Doom = 1, GAME_Chex = 16
                return ZScriptValue.FromInt(gt);
            }, readOnly: true);
        AddField(gameInfoCls, "normforwardmove", ZScriptType.ForArray(ZScriptType.Double), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GameInfoNormForwardMoveArray), readOnly: true);
        AddField(gameInfoCls, "normsidemove", ZScriptType.ForArray(ZScriptType.Double), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GameInfoNormSideMoveArray), readOnly: true);

        AddMethod(levelCls, "Vec2Diff", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 a && args[1].RefVal is ZScriptVec2 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(b.X - a.X, b.Y - a.Y));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
            }, ("v1", ZScriptType.Vector2, null), ("v2", ZScriptType.Vector2, null));

        AddMethod(levelCls, "Vec3Diff", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec3 a && args[1].RefVal is ZScriptVec3 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(b.X - a.X, b.Y - a.Y, b.Z - a.Z));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
            }, ("v1", ZScriptType.Vector3, null), ("v2", ZScriptType.Vector3, null));

        AddMethod(levelCls, "Vec2Offset", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 a && args[1].RefVal is ZScriptVec2 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(a.X + b.X, a.Y + b.Y));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
            }, ("pos", ZScriptType.Vector2, null), ("dir", ZScriptType.Vector2, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(levelCls, "Vec3Offset", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec3 a && args[1].RefVal is ZScriptVec3 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
            }, ("pos", ZScriptType.Vector3, null), ("dir", ZScriptType.Vector3, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(levelCls, "SphericalCoords", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec3 viewpoint && args[1].RefVal is ZScriptVec3 targetPos)
                {
                    double dx = targetPos.X - viewpoint.X;
                    double dy = targetPos.Y - viewpoint.Y;
                    double dz = targetPos.Z - viewpoint.Z;
                    double horiz = Math.Sqrt(dx * dx + dy * dy);
                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    double targetYaw = Math.Atan2(dy, dx) * ZScriptMath.RadToDeg;
                    double targetPitch = -Math.Atan2(dz, horiz) * ZScriptMath.RadToDeg;
                    double viewYaw = 0.0;
                    double viewPitch = 0.0;
                    if (args.Length > 2 && args[2].RefVal is ZScriptVec2 viewAngles)
                    {
                        viewYaw = viewAngles.X;
                        viewPitch = viewAngles.Y;
                    }
                    double yaw = ZScriptMath.DeltaAngle(targetYaw, viewYaw);
                    double pitch = ZScriptMath.DeltaAngle(targetPitch, viewPitch);
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(yaw, pitch, dist));
                }
                else
                {
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
                }
            }, ("viewpoint", ZScriptType.Vector3, null), ("targetPos", ZScriptType.Vector3, null),
               ("viewAngles", ZScriptType.Vector2, ZScriptValue.Null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(levelCls, "PointInSector", ZScriptType.ForClass(sectorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptVec2 pt) return;
                var sec = rt.World.ToSubsector(pt.X, pt.Y).Sector;
                res[0] = ZScriptValue.FromRef(rt.WrapSector(sec));
            }, ("pos", ZScriptType.Vector2, null));

        AddMethod(levelCls, "IsPointInLevel", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptVec3 pt) { res[0] = ZScriptValue.FromBool(false); return; }
                var sub = rt.World.ToSubsector(pt.X, pt.Y);
                bool inside = sub.BoundingBox.Contains(new Vec2D(pt.X, pt.Y))
                    && pt.Z >= sub.Sector.Floor.Z && pt.Z <= sub.Sector.Ceiling.Z;
                res[0] = ZScriptValue.FromBool(inside);
            }, ("pos", ZScriptType.Vector3, null));

        AddMethod(levelCls, "ExecuteSpecial", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                int special = args[0].AsInt();
                var activator = args.Length > 1 ? (GetEntity(args[1].RefVal as ZScriptObject) ?? rt.World.Player) : rt.World.Player;
                if (activator == null) return;
                var sArgs = new SpecialArgs(
                    args.Length > 4 ? args[4].AsInt() : 0,
                    args.Length > 5 ? args[5].AsInt() : 0,
                    args.Length > 6 ? args[6].AsInt() : 0,
                    args.Length > 7 ? args[7].AsInt() : 0,
                    args.Length > 8 ? args[8].AsInt() : 0);
                bool ok = rt.World.SpecialManager.AddActivatedLineSpecial(activator, (ZDoomLineSpecialType)special, sArgs);
                res[0] = ZScriptValue.FromInt(ok ? 1 : 0);
            },
            ("special", ZScriptType.Int, null), ("activator", ZScriptType.ForClass(actorCls), ZScriptValue.Null),
            ("linedef", ZScriptType.ForClass(lineCls), ZScriptValue.Null), ("lineside", ZScriptType.Bool, ZScriptValue.FromBool(false)),
            ("arg1", ZScriptType.Int, ZScriptValue.Zero), ("arg2", ZScriptType.Int, ZScriptValue.Zero),
            ("arg3", ZScriptType.Int, ZScriptValue.Zero), ("arg4", ZScriptType.Int, ZScriptValue.Zero),
            ("arg5", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(levelCls, "ChangeSky", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string sky1 = args[0].Kind == ZScriptRegKind.String
                    ? args[0].AsString()
                    : (rt.TryGetTextureInfo(GetTextureIndex(args[0]), out string n1, out _, out _) ? n1 : string.Empty);
                string sky2 = args.Length > 1
                    ? (args[1].Kind == ZScriptRegKind.String
                        ? args[1].AsString()
                        : (rt.TryGetTextureInfo(GetTextureIndex(args[1]), out string n2, out _, out _) ? n2 : sky1))
                    : sky1;
                if (!string.IsNullOrEmpty(sky1))
                    rt.World.ChangeSky(sky1, sky2);
            }, ("sky1", ZScriptType.Null, null), ("sky2", ZScriptType.Null, ZScriptValue.Null));

        AddMethod(levelCls, "SpawnParticle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptObject p) return;
                rt.FastSpawnParticle(p);
            }, ("p", ZScriptType.ForClass(particleParamsCls), null)).FastKind = ZScriptNativeMethodFastKind.LevelSpawnParticle;

        AddMethod(levelCls, "CreateSectorTagIterator", ZScriptType.ForClass(sectorTagIterCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var ids = new List<int>();
                if (rt != null && args.Length > 0)
                {
                    int tag = args[0].AsInt();
                    var sectors = rt.World.FindBySectorTag(tag);
                    for (int i = 0; i < sectors.Count; i++)
                        ids.Add(sectors[i].Id);
                }
                res[0] = ZScriptValue.FromRef(sectorTagIterCls.CreateInstance(0, new ZScriptIntEnumerator(ids)));
            }, ("tag", ZScriptType.Int, null), ("defline", ZScriptType.ForClass(lineCls), ZScriptValue.Null));

        AddMethod(levelCls, "CreateLineIdIterator", ZScriptType.ForClass(lineIdIterCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var ids = new List<int>();
                if (rt != null && args.Length > 0)
                {
                    int tag = args[0].AsInt();
                    foreach (var line in rt.World.FindByLineId(tag))
                        ids.Add(line.Id);
                }
                res[0] = ZScriptValue.FromRef(lineIdIterCls.CreateInstance(0, new ZScriptIntEnumerator(ids)));
            }, ("tag", ZScriptType.Int, null));

        AddMethod(sectorTagIterCls, "Next", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptIntEnumerator en && en.MoveNext() ? en.Current : -1);
            });
        AddMethod(lineIdIterCls, "Next", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptIntEnumerator en && en.MoveNext() ? en.Current : -1);
            });

        // SecPlane bindings
        AddField(secPlaneCls, "d", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is SectorPlane sp ? sp.Plane.D : 0.0), readOnly: true);
        AddField(secPlaneCls, "Normal", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is SectorPlane sp
                ? new ZScriptVec3(sp.Plane.A, sp.Plane.B, sp.Plane.C)
                : new ZScriptVec3(0, 0, 1)), readOnly: true);
        AddMethod(secPlaneCls, "ZAtPoint", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is SectorPlane sp ? sp.Z : 0.0);
            }, ("v", ZScriptType.Vector2, null));
        AddMethod(secPlaneCls, "PointOnSide", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (self?.NativeHost is SectorPlane sp && args.Length > 0 && args[0].RefVal is ZScriptVec3 v)
                    res[0] = ZScriptValue.FromInt(v.Z < sp.Z ? -1 : (v.Z > sp.Z ? 1 : 0));
                else
                    res[0] = ZScriptValue.Zero;
            }, ("pos", ZScriptType.Vector3, null));
        AddMethod(secPlaneCls, "ChangeHeight", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is SectorPlane sp && args.Length > 0)
                {
                    sp.SetZ(sp.Z + args[0].AsDouble());
                    GetRuntime(vm)?.World.InvokeSectorMove(sp);
                }
            }, ("diff", ZScriptType.Double, null));

        // F3DFloor bindings
        AddField(f3dFloorCls, "top", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSectorPlane(s3d.ControlTop) : null), readOnly: true);
        AddField(f3dFloorCls, "bottom", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSectorPlane(s3d.ControlBottom) : null), readOnly: true);
        AddField(f3dFloorCls, "model", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSector(s3d.ControlSector) : null), readOnly: true);
        AddField(f3dFloorCls, "target", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSector(s3d.ParentSector) : null), readOnly: true);
        AddField(f3dFloorCls, "flags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector3D s3d ? (int)s3d.Flags : 0), readOnly: true);
        AddField(f3dFloorCls, "alpha", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector3D s3d ? (int)Math.Clamp(s3d.Alpha * 255f, 0f, 255f) : 255), readOnly: true);

        // Sector bindings
        sectorCls.Constants["floor"] = ZScriptValue.FromInt(0);
        sectorCls.Constants["ceiling"] = ZScriptValue.FromInt(1);

        AddMethod(sectorCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.Id : -1); });
        AddField(sectorCls, "lightlevel", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.LightLevel : 0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.SetLightLevel((short)val.AsInt(), 0); });
        AddField(sectorCls, "floorplane", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                return ZScriptValue.FromRef(self?.NativeHost is Sector s ? GetRuntime(vm)?.WrapSectorPlane(s.Floor) : null);
            }, readOnly: true).IsTickQuiescencePure = true;
        AddField(sectorCls, "ceilingplane", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                return ZScriptValue.FromRef(self?.NativeHost is Sector s ? GetRuntime(vm)?.WrapSectorPlane(s.Ceiling) : null);
            }, readOnly: true).IsTickQuiescencePure = true;
        AddField(sectorCls, "special", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? (int)s.SectorSpecialType : 0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.SectorSpecialType = (ZDoomSectorSpecialType)val.AsInt(); });
        AddField(sectorCls, "damageamount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.DamageAmount : 0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.DamageAmount = val.AsInt(); });
        AddField(sectorCls, "damageinterval", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.DamageInterval : 32),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.DamageInterval = Math.Max(1, val.AsInt()); });
        AddField(sectorCls, "friction", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Friction : Constants.DefaultFriction),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.Friction = val.AsDouble(); });
        AddField(sectorCls, "gravity", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Gravity : 1.0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.Gravity = val.AsDouble(); });
        AddField(sectorCls, "CenterSpot", ZScriptType.Vector2, ZScriptScope.Data,
            (_, self) =>
            {
                if (self?.NativeHost is Sector s)
                {
                    var box = s.GetBoundingBox();
                    return ZScriptValue.FromRef(new ZScriptVec2((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5));
                }
                return ZScriptValue.FromRef(new ZScriptVec2());
            }, readOnly: true);
        AddField(sectorCls, "lines", ZScriptType.ForArray(ZScriptType.ForClass(lineCls)), ZScriptScope.Play,
            (vm, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClass(lineCls));
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector s)
                {
                    for (int i = 0; i < s.Lines.Length; i++)
                        arr.Push(ZScriptValue.FromRef(rt.WrapLine(s.Lines[i])));
                }
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);
        AddField(sectorCls, "thinglist", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector s && s.Entities.Head != null)
                    return ZScriptValue.FromRef(rt.GetOrWrapEntity(s.Entities.Head.Value));
                return ZScriptValue.Null;
            }, readOnly: true);

        AddMethod(sectorCls, "FloorZAt", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Floor.Z : 0.0); },
            ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));
        AddMethod(sectorCls, "CeilingZAt", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Ceiling.Z : 0.0); },
            ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));

        var nextLowestFloorMethod = AddMultiReturnMethod(sectorCls, "NextLowestFloorAt",
            [ZScriptType.Double, ZScriptType.ForClass(sectorCls), ZScriptType.ForClass(f3dFloorCls)],
            ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                rc = 3;
                if (self?.NativeHost is not Sector s)
                {
                    res[0] = ZScriptValue.FromFloat(0.0);
                    res[1] = ZScriptValue.Null;
                    res[2] = ZScriptValue.Null;
                    return;
                }

                double z = args.Length > 2 ? args[2].AsDouble() : s.Floor.Z;
                double steph = args.Length > 4 ? args[4].AsDouble() : 0.0;
                double bestZ = s.Floor.Z;
                Sector3D? best3D = null;
                var sectors3D = s.Sectors3D;
                for (int i = 0; i < sectors3D.Length; i++)
                {
                    var s3d = sectors3D[i];
                    if (!s3d.IsSolid)
                        continue;
                    double topZ = s3d.ControlTop.Z;
                    if (topZ <= z + steph && topZ > bestZ)
                    {
                        bestZ = topZ;
                        best3D = s3d;
                    }
                }

                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromFloat(bestZ);
                res[1] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector(best3D.ControlSector) : self);
                res[2] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector3D(best3D) : null);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("steph", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        nextLowestFloorMethod.IsTickQuiescencePure = true;

        AddMultiReturnMethod(sectorCls, "NextHighestCeilingAt",
            [ZScriptType.Double, ZScriptType.ForClass(sectorCls), ZScriptType.ForClass(f3dFloorCls)],
            ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 3;
                if (self?.NativeHost is not Sector s)
                {
                    res[0] = ZScriptValue.FromFloat(0.0);
                    res[1] = ZScriptValue.Null;
                    res[2] = ZScriptValue.Null;
                    return;
                }

                double ztop = args.Length > 3 ? args[3].AsDouble() : (args.Length > 2 ? args[2].AsDouble() : s.Ceiling.Z);
                double bestZ = s.Ceiling.Z;
                Sector3D? best3D = null;
                var sectors3D = s.Sectors3D;
                for (int i = 0; i < sectors3D.Length; i++)
                {
                    var s3d = sectors3D[i];
                    if (!s3d.IsSolid)
                        continue;
                    double bottomZ = s3d.ControlBottom.Z;
                    if (bottomZ >= ztop && bottomZ < bestZ)
                    {
                        bestZ = bottomZ;
                        best3D = s3d;
                    }
                }

                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromFloat(bestZ);
                res[1] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector(best3D.ControlSector) : self);
                res[2] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector3D(best3D) : null);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null),
               ("ztop", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(sectorCls, "GetTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int texIdx = 0;
                if (self?.NativeHost is Sector s)
                {
                    int pos = args.Length > 0 ? args[0].AsInt() : 0;
                    texIdx = pos == 1 ? s.Ceiling.TextureHandle : s.Floor.TextureHandle;
                }
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(texIdx) : texIdCls.CreateInstance(0, texIdx));
            }, ("pos", ZScriptType.Int, null));
        AddMethod(sectorCls, "SetTexture", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || self?.NativeHost is not Sector s || args.Length < 2) return;
                int pos = args[0].AsInt();
                int texIdx = GetTextureIndex(args[1]);
                rt.World.SetPlaneTexture(pos == 1 ? s.Ceiling : s.Floor, texIdx);
            }, ("pos", ZScriptType.Int, null), ("tex", ZScriptType.Null, null), ("floor_or_ceiling", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        // Vertex bindings
        AddField(vertexCls, "p", ZScriptType.Vector2, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is ZScriptVertexHost vh
                ? new ZScriptVec2(vh.Position.X, vh.Position.Y)
                : new ZScriptVec2()), readOnly: true);
        AddMethod(vertexCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptVertexHost vh ? vh.Index : -1); });

        // Line bindings
        lineCls.Constants["ML_BLOCKING"] = ZScriptValue.FromInt(0x0001);
        lineCls.Constants["ML_BLOCKMONSTERS"] = ZScriptValue.FromInt(0x0002);
        lineCls.Constants["ML_TWOSIDED"] = ZScriptValue.FromInt(0x0004);
        lineCls.Constants["ML_DONTPEGTOP"] = ZScriptValue.FromInt(0x0008);
        lineCls.Constants["ML_DONTPEGBOTTOM"] = ZScriptValue.FromInt(0x0010);
        lineCls.Constants["ML_SECRET"] = ZScriptValue.FromInt(0x0020);
        lineCls.Constants["ML_SOUNDBLOCK"] = ZScriptValue.FromInt(0x0040);
        lineCls.Constants["ML_DONTDRAW"] = ZScriptValue.FromInt(0x0080);
        lineCls.Constants["ML_MAPPED"] = ZScriptValue.FromInt(0x0100);
        lineCls.Constants["ML_REPEAT_SPECIAL"] = ZScriptValue.FromInt(0x0200);
        lineCls.Constants["ML_BLOCKINGALL"] = ZScriptValue.FromInt(0x8000);

        AddMethod(lineCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Line l ? l.Id : -1); });
        AddField(lineCls, "v1", ZScriptType.ForClass(vertexCls), ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l ? GetRuntime(vm)?.WrapLineVertex(l, end: false) : null), readOnly: true);
        AddField(lineCls, "v2", ZScriptType.ForClass(vertexCls), ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l ? GetRuntime(vm)?.WrapLineVertex(l, end: true) : null), readOnly: true);
        AddField(lineCls, "delta", ZScriptType.Vector2, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is Line l
                ? new ZScriptVec2(l.Segment.End.X - l.Segment.Start.X, l.Segment.End.Y - l.Segment.Start.Y)
                : new ZScriptVec2()), readOnly: true);
        AddField(lineCls, "flags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is not Line l) return ZScriptValue.Zero;
                int f = 0;
                if (l.Flags.Blocking.Players || l.Flags.Blocking.Monsters) f |= 0x0001;
                if (l.Flags.Blocking.Monsters) f |= 0x0002;
                if (l.Back != null) f |= 0x0004;
                if (l.Flags.Unpegged.Upper) f |= 0x0008;
                if (l.Flags.Unpegged.Lower) f |= 0x0010;
                if (l.Flags.Automap.AlwaysDraw) f |= 0x0100;
                if (l.Flags.BlockSound) f |= 0x0040;
                if (l.Flags.Automap.NeverDraw) f |= 0x0080;
                if (l.Flags.Repeat) f |= 0x0200;
                return ZScriptValue.FromInt(f);
            },
            (_, self, val) =>
            {
                if (self?.NativeHost is not Line l) return;
                int f = val.AsInt();
                l.Flags.Blocking.Players = (f & 0x0001) != 0;
                l.Flags.Blocking.Monsters = (f & 0x0003) != 0;
                l.Flags.BlockSound = (f & 0x0040) != 0;
                l.Flags.Repeat = (f & 0x0200) != 0;
            });
        AddField(lineCls, "activation", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Line l ? (int)l.Special.ActivationType : 0), readOnly: true);
        AddField(lineCls, "special", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Line l ? (int)l.Special.LineSpecialType : 0),
            (_, self, val) => { if (self?.NativeHost is Line l) l.UpdateSpecial((ZDoomLineSpecialType)val.AsInt()); });
        AddField(lineCls, "args", ZScriptType.ForArray(ZScriptType.Int), ZScriptScope.Play,
            (_, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.Int, (index, value) =>
                {
                    if (index < 0 || index > 4 || self?.NativeHost is not Line l) return;
                    var a = l.Args;
                    switch (index)
                    {
                        case 0: a.Arg0 = value.AsInt(); break;
                        case 1: a.Arg1 = value.AsInt(); break;
                        case 2: a.Arg2 = value.AsInt(); break;
                        case 3: a.Arg3 = value.AsInt(); break;
                        case 4: a.Arg4 = value.AsInt(); break;
                    }
                    l.Args = a;
                });
                if (self?.NativeHost is Line ln)
                {
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg0));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg1));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg2));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg3));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg4));
                }
                else arr.Resize(5);
                return ZScriptValue.FromRef(arr);
            });
        AddField(lineCls, "sidedef", ZScriptType.ForArray(ZScriptType.ForClass(sideCls)), ZScriptScope.Play,
            (vm, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClass(sideCls));
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Line l)
                {
                    arr.Push(ZScriptValue.FromRef(rt.WrapSide(l.Front)));
                    arr.Push(l.Back != null ? ZScriptValue.FromRef(rt.WrapSide(l.Back)) : ZScriptValue.Null);
                }
                else arr.Resize(2);
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);
        AddField(lineCls, "frontsector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l ? GetRuntime(vm)?.WrapSector(l.Front.Sector) : null), readOnly: true);
        AddField(lineCls, "backsector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l && l.Back != null ? GetRuntime(vm)?.WrapSector(l.Back.Sector) : null), readOnly: true);
        AddMethod(lineCls, "Activate", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                var rt = GetRuntime(vm);
                if (rt == null || self?.NativeHost is not Line l) return;
                var activator = args.Length > 0 ? (GetEntity(args[0].RefVal as ZScriptObject) ?? rt.World.Player) : rt.World.Player;
                if (activator == null) return;
                int actType = args.Length > 2 ? args[2].AsInt() : 2;
                var ctx = actType switch
                {
                    1 => ActivationContext.CrossLine,
                    8 => ActivationContext.HitscanImpactsWall,
                    _ => ActivationContext.UseLine
                };
                res[0] = ZScriptValue.FromBool(rt.World.ActivateSpecialLine(activator, l, ctx, activator.Position.X, activator.Position.Y));
            }, ("activator", ZScriptType.ForClass(actorCls), null), ("side", ZScriptType.Int, ZScriptValue.Zero), ("type", ZScriptType.Int, ZScriptValue.FromInt(2)));

        // Side bindings
        sideCls.Constants["top"] = ZScriptValue.FromInt(0);
        sideCls.Constants["mid"] = ZScriptValue.FromInt(1);
        sideCls.Constants["bottom"] = ZScriptValue.FromInt(2);

        AddMethod(sideCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Side s ? s.Id : -1); });
        AddField(sideCls, "sector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Side s ? GetRuntime(vm)?.WrapSector(s.Sector) : null), readOnly: true);
        AddField(sideCls, "linedef", ZScriptType.ForClass(lineCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Side s ? GetRuntime(vm)?.WrapLine(s.Line) : null), readOnly: true);

        static Wall GetSideWall(Side s, int which) => which switch
        {
            0 => s.Upper,
            2 => s.Lower,
            _ => s.Middle
        };
        static WallLocation GetWallLoc(int which) => which switch
        {
            0 => WallLocation.Upper,
            2 => WallLocation.Lower,
            _ => WallLocation.Middle
        };

        AddMethod(sideCls, "GetTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int texIdx = self?.NativeHost is Side s && args.Length > 0 ? GetSideWall(s, args[0].AsInt()).TextureHandle : 0;
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(texIdx) : texIdCls.CreateInstance(0, texIdx));
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "SetTexture", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || self?.NativeHost is not Side s || args.Length < 2) return;
                rt.World.SetSideTexture(s, GetWallLoc(args[0].AsInt()), GetTextureIndex(args[1]));
            }, ("which", ZScriptType.Int, null), ("tex", ZScriptType.Null, null));
        AddMethod(sideCls, "GetTextureXOffset", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? s.Offset.X + GetSideWall(s, args[0].AsInt()).Offset.X : 0.0);
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "GetTextureYOffset", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? s.Offset.Y + GetSideWall(s, args[0].AsInt()).Offset.Y : 0.0);
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "SetTextureXOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is Side s && args.Length >= 2)
                    GetSideWall(s, args[0].AsInt()).Offset.X = (float)args[1].AsDouble();
            }, ("which", ZScriptType.Int, null), ("offset", ZScriptType.Double, null));
        AddMethod(sideCls, "SetTextureYOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is Side s && args.Length >= 2)
                    GetSideWall(s, args[0].AsInt()).Offset.Y = (float)args[1].AsDouble();
            }, ("which", ZScriptType.Int, null), ("offset", ZScriptType.Double, null));
        AddMethod(sideCls, "GetTextureXScale", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? GetSideWall(s, args[0].AsInt()).Scale.X : 1.0);
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "GetTextureYScale", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? GetSideWall(s, args[0].AsInt()).Scale.Y : 1.0);
            }, ("which", ZScriptType.Int, null));
    }

    private static bool EntityMatchesTypeFilter(ZScriptVm vm, Entity e, string filter, bool matchAll)
    {
        if (matchAll || e.Definition.IsType(filter))
            return true;
        if (e.ScriptInstance is { } scriptObj)
            return scriptObj.Class.IsDescendantOf(filter);
        var cls = vm.Program.FindClass(e.Definition.Name);
        return cls != null && cls.IsDescendantOf(filter);
    }

    private static void RegisterIteratorBindings(
        ZScriptClass thinkerIterCls, ZScriptClass actorIterCls, ZScriptClass blockIterCls,
        ZScriptClass blockLinesIterCls, ZScriptClass lineTracerCls, ZScriptClass traceResultsCls,
        ZScriptClass actorCls, ZScriptClass thinkerCls, ZScriptClass lineCls, ZScriptClass sectorCls, ZScriptClass texIdCls)
    {
        AddMethod(thinkerIterCls, "Create", ZScriptType.ForClass(thinkerIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string filter = args.Length > 0 ? ReadStringOrName(vm, args[0]) : "Actor";
                int statNum = args.Length > 1 ? args[1].AsInt() : ZScriptThinker.MaxStatNum;
                bool allStats = statNum < 0 || statNum >= ZScriptThinker.MaxStatNum;
                bool matchAll = string.IsNullOrEmpty(filter) ||
                    filter.Equals("Actor", StringComparison.OrdinalIgnoreCase) ||
                    filter.Equals("Thinker", StringComparison.OrdinalIgnoreCase);
                var rt = GetRuntime(vm);

                // Zero-allocation direct bucket path for leaf Inventory classes on STAT_INVENTORY
                if (rt != null && !allStats && statNum == ZScriptThinker.StatInventory && !matchAll &&
                    rt.TryGetLeafAttachedInventoryBucket(filter, out var leafBucket))
                {
                    var fastEnum = new ZScriptObjectEnumerator(leafBucket, rt);
                    var fastIter = thinkerIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), fastEnum);
                    res[0] = ZScriptValue.FromRef(fastIter);
                    return;
                }

                // Zero-allocation direct FIFO bucket path for entities assigned to custom StatNums (e.g. STAT_USER..STAT_USER_MAX)
                if (rt != null && !allStats && statNum != ZScriptThinker.StatDefault && statNum != ZScriptThinker.StatInventory)
                {
                    var statBucket = rt.GetCustomStatBucket(statNum);
                    bool hasStandaloneMatch = false;
                    var standaloneThinkers = vm.Thinkers.Thinkers;
                    for (int i = 0; i < standaloneThinkers.Count; i++)
                    {
                        var t = standaloneThinkers[i];
                        if (!t.IsDestroyed && t.NativeHost == null && t.StatNum == statNum &&
                            (matchAll || t.Class.IsDescendantOf(filter)))
                        {
                            hasStandaloneMatch = true;
                            break;
                        }
                    }

                    if (!hasStandaloneMatch)
                    {
                        var statEnum = new ZScriptObjectEnumerator(statBucket, statNum, filter, matchAll);
                        var statIter = thinkerIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), statEnum);
                        res[0] = ZScriptValue.FromRef(statIter);
                        return;
                    }
                }

                var list = new List<ZScriptObject>();
                if (rt != null)
                {
                    if (allStats || statNum == ZScriptThinker.StatDefault)
                    {
                        if (matchAll)
                        {
                            for (var e = rt.World.EntityManager.Head; e != null; e = e.Next)
                            {
                                if (e.IsDisposed) continue;
                                var wrapped = rt.GetOrWrapEntity(e);
                                if (!allStats && wrapped is ZScriptThinker et && et.StatNum != statNum) continue;
                                list.Add(wrapped);
                            }
                        }
                        else
                        {
                            var em = rt.World.EntityManager;
                            var (matchingDefIds, matchMask) = rt.GetThinkerFilterDefMatch(filter);
                            int expectedCount = 0;
                            for (int i = 0; i < matchingDefIds.Length; i++)
                                expectedCount += em.GetDefinitionEntityCount(matchingDefIds[i]);

                            if (expectedCount > 0)
                            {
                                int seen = 0;
                                for (var e = em.Head; e != null; e = e.Next)
                                {
                                    if (e.IsDisposed) continue;
                                    int defId = e.Definition.Id;
                                    if ((uint)defId >= (uint)matchMask.Length || !matchMask[defId]) continue;
                                    var wrapped = rt.GetOrWrapEntity(e);
                                    if (allStats || wrapped is not ZScriptThinker et || et.StatNum == statNum)
                                        list.Add(wrapped);
                                    if (++seen >= expectedCount)
                                        break;
                                }
                            }
                        }
                    }
                    else if (statNum != ZScriptThinker.StatInventory && rt.GetCustomStatBucket(statNum) is { } customBucket)
                    {
                        customBucket.CompactIfNeeded(statNum);
                        var items = customBucket.Items;
                        for (int i = customBucket.Head; i < items.Count; i++)
                        {
                            var t = items[i];
                            if (t.IsDestroyed || t.StatNum != statNum) continue;
                            if (t.NativeHost is Entity ent && (ent.IsDisposed || !EntityMatchesTypeFilter(vm, ent, filter, matchAll))) continue;
                            list.Add(t);
                        }
                    }
                    if (allStats || statNum == ZScriptThinker.StatInventory)
                    {
                        rt.CollectAttachedInventory(filter, matchAll, list);
                    }
                    foreach (var t in vm.Thinkers.Thinkers)
                    {
                        if (t.IsDestroyed || t.NativeHost != null) continue;
                        if (!allStats && t.StatNum != statNum) continue;
                        if (matchAll || t.Class.IsDescendantOf(filter))
                            list.Add(t);
                    }
                }
                var iterObj = thinkerIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("type", ZScriptType.Null, ZScriptValue.FromString("Actor")), ("statnum", ZScriptType.Int, ZScriptValue.FromInt(ZScriptThinker.MaxStatNum)));

        var thinkerNextMethod = AddMethod(thinkerIterCls, "Next", ZScriptType.ForClass(thinkerCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromRef(ExecuteThinkerIteratorNext(vm, self));
            });
        thinkerNextMethod.FastKind = ZScriptNativeMethodFastKind.ThinkerIteratorNext;

        var thinkerCountRemainingMethod = AddMethod(thinkerIterCls, "__CountRemaining", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteThinkerIteratorCountRemaining(vm, self, args.Length > 0 ? args[0].RefVal as ZScriptClass : null));
            }, ("castTarget", ZScriptType.Null, ZScriptValue.Null));
        thinkerCountRemainingMethod.FastKind = ZScriptNativeMethodFastKind.ThinkerIteratorCountRemaining;

        AddMethod(thinkerIterCls, "__BeginPurePass", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.BeginPurePass(vm);
            });

        AddMethod(thinkerIterCls, "__EndPurePass", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.EndPurePass(vm);
            });

        // ActorIterator.Create(tid, type = "Actor")
        AddMethod(actorIterCls, "Create", ZScriptType.ForClass(actorIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int tid = args.Length > 0 ? args[0].AsInt() : 0;
                string filter = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                bool matchAll = string.IsNullOrEmpty(filter) || filter.Equals("Actor", StringComparison.OrdinalIgnoreCase);
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null)
                {
                    if (tid != 0)
                    {
                        var tidList = rt.World.EntityManager.FindByTid(tid);
                        for (var node = tidList.Head; node != null; node = node.Next)
                        {
                            var e = node.Value;
                            if (e.IsDisposed || !EntityMatchesTypeFilter(vm, e, filter, matchAll)) continue;
                            list.Add(rt.GetOrWrapEntity(e));
                        }
                    }
                    else
                    {
                        for (var e = rt.World.EntityManager.Head; e != null; e = e.Next)
                        {
                            if (e.IsDisposed || !EntityMatchesTypeFilter(vm, e, filter, matchAll)) continue;
                            list.Add(rt.GetOrWrapEntity(e));
                        }
                    }
                }
                var iterObj = actorIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("tid", ZScriptType.Int, ZScriptValue.FromInt(0)), ("type", ZScriptType.Null, ZScriptValue.FromString("Actor")));

        AddMethod(actorIterCls, "Next", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (self?.NativeHost is not ZScriptObjectEnumerator en) return;
                while (en.MoveNext())
                {
                    var cur = en.Current;
                    if (cur == null || cur.IsDestroyed || (cur.NativeHost is Entity ent && ent.IsDisposed)) continue;
                    res[0] = ZScriptValue.FromRef(cur);
                    return;
                }
            });

        AddMethod(blockIterCls, "Create", ZScriptType.ForClass(blockIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var entities = RentBlockThingsList();
                if (rt != null && args.Length >= 2 && GetEntity(args[0].RefVal as ZScriptObject) is Entity origin)
                {
                    double radius = args[1].AsDouble();
                    CollectBlockThingsEntities(rt, origin.Position.X, origin.Position.Y, radius, entities);
                }
                var iterObj = blockIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptBlockThingsEnumerator(rt, entities));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("origin", ZScriptType.ForClass(actorCls), null), ("radius", ZScriptType.Double, ZScriptValue.FromFloat(128)));

        AddMethod(blockIterCls, "CreateFromPos", ZScriptType.ForClass(blockIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var entities = RentBlockThingsList();
                if (rt != null && args.Length >= 5)
                    CollectBlockThingsEntities(rt, args[0].AsDouble(), args[1].AsDouble(), args[4].AsDouble(), entities);
                var iterObj = blockIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptBlockThingsEnumerator(rt, entities));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null),
               ("h", ZScriptType.Double, null), ("radius", ZScriptType.Double, null), ("checkswitchrange", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        var blockIterNextMethod = AddMethod(blockIterCls, "Next", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(ExecuteBlockThingsIteratorNext(self));
            });
        blockIterNextMethod.FastKind = ZScriptNativeMethodFastKind.BlockThingsIteratorNext;

        AddField(blockIterCls, "thing", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is ZScriptBlockThingsEnumerator en ? en.GetCurrentWrapped() : null), readOnly: true);

        // BlockLinesIterator
        AddMethod(blockLinesIterCls, "Create", ZScriptType.ForClass(blockLinesIterCls), ZScriptScope.Play, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null && args.Length >= 2 && GetEntity(args[0].RefVal as ZScriptObject) is Entity origin)
                    CollectBlockLines(rt, origin.Position.X, origin.Position.Y, args[1].AsDouble(), list);
                var iterObj = blockLinesIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("origin", ZScriptType.ForClass(actorCls), null), ("radius", ZScriptType.Double, ZScriptValue.FromFloat(128)));

        AddMethod(blockLinesIterCls, "CreateFromPos", ZScriptType.ForClass(blockLinesIterCls), ZScriptScope.Play, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null && args.Length >= 3 && args[0].RefVal is ZScriptVec3 pos)
                    CollectBlockLines(rt, pos.X, pos.Y, args[2].AsDouble(), list);
                var iterObj = blockLinesIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("pos", ZScriptType.Vector3, null), ("height", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("radius", ZScriptType.Double, ZScriptValue.FromFloat(128)));

        AddMethod(blockLinesIterCls, "Next", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(self?.NativeHost is ZScriptObjectEnumerator en && en.MoveNext());
            });

        AddField(blockLinesIterCls, "CurLine", ZScriptType.ForClass(lineCls), ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is ZScriptObjectEnumerator en ? en.Current : null), readOnly: true);

        // TraceResults & LineTracer
        RegisterTraceConstants(traceResultsCls.Constants);
        RegisterTraceConstants(lineTracerCls.Constants);
        AddScriptStructField(traceResultsCls, "HitType", ZScriptType.Int);
        AddScriptStructField(traceResultsCls, "HitPos", ZScriptType.Vector3);
        AddScriptStructField(traceResultsCls, "HitVector", ZScriptType.Vector3);
        AddScriptStructField(traceResultsCls, "Distance", ZScriptType.Double);
        AddScriptStructField(traceResultsCls, "Fraction", ZScriptType.Double);
        AddScriptStructField(traceResultsCls, "HitActor", ZScriptType.ForClass(actorCls));
        AddScriptStructField(traceResultsCls, "HitLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(traceResultsCls, "HitSector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(traceResultsCls, "HitTexture", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(traceResultsCls, "Side", ZScriptType.Int);
        AddScriptStructField(traceResultsCls, "Tier", ZScriptType.Int);
        AddScriptStructField(traceResultsCls, "CrossedWater", ZScriptType.Bool);
        AddScriptStructField(traceResultsCls, "Crossed3DWater", ZScriptType.Bool);

        AddScriptStructField(lineTracerCls, "Results", ZScriptType.ForClass(traceResultsCls));
        var trHitType = traceResultsCls.FindField("HitType");
        var trHitPos = traceResultsCls.FindField("HitPos");
        var trHitVector = traceResultsCls.FindField("HitVector");
        var trDistance = traceResultsCls.FindField("Distance");
        var trFraction = traceResultsCls.FindField("Fraction");
        var trHitActor = traceResultsCls.FindField("HitActor");
        var trHitLine = traceResultsCls.FindField("HitLine");
        var trHitSector = traceResultsCls.FindField("HitSector");
        var trHitTexture = traceResultsCls.FindField("HitTexture");
        var trSide = traceResultsCls.FindField("Side");
        var trTier = traceResultsCls.FindField("Tier");
        var ltResultsField = lineTracerCls.FindField("Results");

        var traceCallbackMethod = AddMethod(lineTracerCls, "TraceCallback", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(1); }); // TRACE_Stop
        AddMethod(lineTracerCls, "Trace", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                var rt = GetRuntime(vm);
                if (rt == null || self == null || args.Length < 4) return;
                Vec3D start = args[0].RefVal is ZScriptVec3 startV ? startV.ToVec3D() : Vec3D.Zero;
                Sector? startSector = args[1].RefVal is ZScriptObject secObj ? secObj.NativeHost as Sector : null;
                Vec3D dir = args[2].RefVal is ZScriptVec3 dirV ? dirV.ToVec3D() : new Vec3D(1, 0, 0);
                double maxDist = Math.Max(0.0, args[3].AsDouble());
                int traceFlags = args.Length > 4 ? args[4].AsInt() : 0;
                bool ignoreAllActors = args.Length > 6 && args[6].AsBool();
                var ignoreEnt = args.Length > 7 ? GetEntity(args[7].RefVal as ZScriptObject) : null;

                double dirLen = dir.Length();
                if (dirLen > 1e-9) dir /= dirLen;

                var resultsObj = ltResultsField != null ? self.GetScriptField(ltResultsField).RefVal as ZScriptObject : null;
                if (resultsObj == null && ltResultsField != null)
                {
                    resultsObj = traceResultsCls.CreateInstance(0);
                    self.SetScriptField(ltResultsField, ZScriptValue.FromRef(resultsObj));
                }

                int cbVtIdx = traceCallbackMethod.VTableIndex;
                var resolvedCb = (uint)cbVtIdx < (uint)self.Class.VTable.Count
                    ? self.Class.VTable[cbVtIdx]
                    : self.Class.FindMethod("TraceCallback");
                var cb = resolvedCb is { NativeImpl: null } customCb ? customCb : null;

                // Trace level geometry first to establish maximum ray distance to first blocking wall/plane
                var geomTrace = ExecuteWorldTrace(rt.World, ignoreEnt, start, dir, maxDist, 2, noSky: (traceFlags & 1) != 0, startSector: startSector);
                double geomT = geomTrace.Distance;

                // Test intersecting actors along [0, geomT] in ascending distance order so TraceCallback can Skip/Continue
                if (!ignoreAllActors && (traceFlags & 2) == 0 && geomT > 0.0)
                {
                    var actorHits = RentTraceActorHitList();
                    try
                    {
                        CollectWorldTraceActors(rt.World, ignoreEnt, start, dir, geomT, traceFlags, actorHits);
                        if (actorHits.Count > 0)
                        {
                            var zeroTexVal = ZScriptValue.FromRef(rt.CreateTextureId(0));
                            for (int i = 0; i < actorHits.Count; i++)
                            {
                                var (ent, hitT) = actorHits[i];
                                if (ent.IsDisposed) continue;
                                if (resultsObj != null)
                                {
                                    SetCachedStructField(resultsObj, trHitType, ZScriptValue.FromInt(4)); // TRACE_HitActor
                                    SetCachedVec3StructField(resultsObj, trHitPos, start + dir * hitT);
                                    SetCachedVec3StructField(resultsObj, trHitVector, dir);
                                    SetCachedStructField(resultsObj, trDistance, ZScriptValue.FromFloat(hitT));
                                    SetCachedStructField(resultsObj, trFraction, ZScriptValue.FromFloat(maxDist > 0.0 ? Math.Clamp(hitT / maxDist, 0.0, 1.0) : 1.0));
                                    SetCachedStructField(resultsObj, trHitActor, ZScriptValue.FromRef(rt.GetOrWrapEntity(ent)));
                                    SetCachedStructField(resultsObj, trHitLine, ZScriptValue.Null);
                                    SetCachedStructField(resultsObj, trHitSector, ZScriptValue.FromRef(rt.WrapSector(ent.Sector)));
                                    SetCachedStructField(resultsObj, trHitTexture, zeroTexVal);
                                    SetCachedStructField(resultsObj, trSide, ZScriptValue.Zero);
                                    SetCachedStructField(resultsObj, trTier, ZScriptValue.Zero);
                                }

                                if (cb == null)
                                {
                                    res[0] = ZScriptValue.FromBool(true);
                                    return;
                                }

                                int status = vm.InvokeMethod(cb, self, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
                                if (status == 1) // TRACE_Stop
                                {
                                    res[0] = ZScriptValue.FromBool(true);
                                    return;
                                }
                                // TRACE_Continue (0) or TRACE_Skip (2): keep advancing to subsequent actors / geometry
                            }
                        }
                    }
                    finally
                    {
                        ReturnTraceActorHitList(actorHits);
                    }
                }

                // Populate Results with the geometry trace hit (or miss at maxDist)
                if (resultsObj != null)
                {
                    SetCachedStructField(resultsObj, trHitType, ZScriptValue.FromInt(geomTrace.HitType));
                    SetCachedVec3StructField(resultsObj, trHitPos, geomTrace.HitPos);
                    SetCachedVec3StructField(resultsObj, trHitVector, dir);
                    SetCachedStructField(resultsObj, trDistance, ZScriptValue.FromFloat(geomTrace.Distance));
                    SetCachedStructField(resultsObj, trFraction, ZScriptValue.FromFloat(geomTrace.Fraction));
                    SetCachedStructField(resultsObj, trHitActor, ZScriptValue.Null);
                    SetCachedStructField(resultsObj, trHitLine, geomTrace.HitLine != null ? ZScriptValue.FromRef(rt.WrapLine(geomTrace.HitLine)) : ZScriptValue.Null);
                    SetCachedStructField(resultsObj, trHitSector, geomTrace.HitSector != null ? ZScriptValue.FromRef(rt.WrapSector(geomTrace.HitSector)) : ZScriptValue.Null);
                    SetCachedStructField(resultsObj, trHitTexture, ZScriptValue.FromRef(rt.CreateTextureId(geomTrace.HitTexture)));
                    SetCachedStructField(resultsObj, trSide, ZScriptValue.FromInt(geomTrace.LineSide));
                    SetCachedStructField(resultsObj, trTier, ZScriptValue.FromInt(geomTrace.LinePart));
                }

                if (geomTrace.HitType != 0 && cb != null)
                {
                    int status = vm.InvokeMethod(cb, self, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
                    if (status == 2 && resultsObj != null) // TRACE_Skip
                    {
                        SetCachedStructField(resultsObj, trHitType, ZScriptValue.Zero);
                        SetCachedVec3StructField(resultsObj, trHitPos, start + dir * maxDist);
                        SetCachedStructField(resultsObj, trDistance, ZScriptValue.FromFloat(maxDist));
                        SetCachedStructField(resultsObj, trFraction, ZScriptValue.FromFloat(1.0));
                        res[0] = ZScriptValue.FromBool(false);
                        return;
                    }
                }

                res[0] = ZScriptValue.FromBool(geomTrace.HitType != 0);
            },
            ("start", ZScriptType.Vector3, null), ("sec", ZScriptType.ForClass(sectorCls), null),
            ("direction", ZScriptType.Vector3, null), ("maxDist", ZScriptType.Double, null),
            ("traceFlags", ZScriptType.Int, ZScriptValue.Zero),
            ("wallMask", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("ignoreAllActors", ZScriptType.Bool, ZScriptValue.FromBool(false)),
            ("ignore", ZScriptType.ForClass(actorCls), ZScriptValue.Null));
    }

    [ThreadStatic]
    private static Stack<List<(Entity Ent, double T)>>? s_traceActorHitPool;

    private static List<(Entity Ent, double T)> RentTraceActorHitList()
    {
        var pool = s_traceActorHitPool;
        if (pool != null && pool.Count > 0)
            return pool.Pop();
        return new List<(Entity Ent, double T)>(8);
    }

    private static void ReturnTraceActorHitList(List<(Entity Ent, double T)> list)
    {
        list.Clear();
        var pool = s_traceActorHitPool ??= new Stack<List<(Entity Ent, double T)>>(4);
        if (pool.Count < 8)
            pool.Push(list);
    }

    private static void SetCachedStructField(ZScriptObject obj, ZScriptFieldInfo? field, ZScriptValue val)
    {
        if (field != null)
            obj.SetScriptField(field, val);
    }

    private static void SetCachedVec3StructField(ZScriptObject obj, ZScriptFieldInfo? field, Vec3D v)
    {
        if (field == null)
            return;
        if (obj.GetScriptField(field).RefVal is ZScriptVec3 existing)
        {
            existing.X = v.X;
            existing.Y = v.Y;
            existing.Z = v.Z;
            return;
        }
        obj.SetScriptField(field, ZScriptValue.FromRef(new ZScriptVec3(v.X, v.Y, v.Z)));
    }

    private static void CollectWorldTraceActors(IWorld world, Entity? ignoreEnt, Vec3D start, Vec3D dir, double maxT, int flags, List<(Entity Ent, double T)> hits)
    {
        bool allActors = (flags & 1) != 0;    // TRF_ALLACTORS
        bool solidActors = (flags & 16) != 0; // TRF_SOLIDACTORS

        double invDx = Math.Abs(dir.X) > 1e-9 ? 1.0 / dir.X : double.PositiveInfinity;
        double invDy = Math.Abs(dir.Y) > 1e-9 ? 1.0 / dir.Y : double.PositiveInfinity;
        double invDz = Math.Abs(dir.Z) > 1e-9 ? 1.0 / dir.Z : double.PositiveInfinity;

        Vec3D rayEnd = start + dir * maxT;
        if (!world.TryClipSegmentToBlockmap(start.XY, rayEnd.XY, out var clipStart, out var clipEnd))
            return;

        var bm = world.Blockmap;
        var entities = world.DataCache.Entities;
        int checkCounter = ++WorldStatic.CheckCounter;
        var segIt = new BlockmapSegIterator(bm, new Seg2D(clipStart, clipEnd));
        int blockIndex;
        while ((blockIndex = segIt.NextIndex()) != -1)
        {
            ref var block = ref bm.Entities[blockIndex];
            int len = allActors ? block.EntityIndicesLength : block.PhysicsEntityIndicesLength;
            for (int i = len - 1; i >= 0; i--)
            {
                var ent = allActors ? entities[block.EntityIndices[i]] : block.PhysicsEntities[i];
                if (ent.BlockmapCount == checkCounter)
                    continue;
                ent.BlockmapCount = checkCounter;

                if (ent.IsDisposed || ReferenceEquals(ent, ignoreEnt))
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
                else if (!ent.Flags.Shootable() && !ent.Flags.Solid())
                {
                    continue;
                }

                double tMin = 0.0;
                double tMax = maxT;
                if (!RayAxisSlab(start.X, invDx, ent.Position.X - ent.Radius, ent.Position.X + ent.Radius, ref tMin, ref tMax))
                    continue;
                if (!RayAxisSlab(start.Y, invDy, ent.Position.Y - ent.Radius, ent.Position.Y + ent.Radius, ref tMin, ref tMax))
                    continue;
                if (!RayAxisSlab(start.Z, invDz, ent.Position.Z, ent.Position.Z + Math.Max(1.0, ent.Height), ref tMin, ref tMax))
                    continue;

                if (tMin >= 0.0 && tMin <= maxT)
                    hits.Add((ent, tMin));
            }
        }

        if (hits.Count > 1)
            hits.Sort((a, b) => a.T.CompareTo(b.T));
    }

    [ThreadStatic]
    private static Stack<List<Entity>>? s_blockThingsListPool;

    private static List<Entity> RentBlockThingsList()
    {
        var pool = s_blockThingsListPool;
        if (pool != null && pool.Count > 0)
            return pool.Pop();
        return new List<Entity>(64);
    }

    private static void ReturnBlockThingsList(List<Entity> list)
    {
        list.Clear();
        if (list.Capacity > 4096)
            return;
        var pool = s_blockThingsListPool ??= new Stack<List<Entity>>(8);
        if (pool.Count < 8)
            pool.Push(list);
    }

    private sealed class ZScriptBlockThingsEnumerator(ZScriptWorldRuntime? runtime, List<Entity> entities)
    {
        private List<Entity>? m_entities = entities;
        private int m_idx = -1;
        private ZScriptObject? m_currentWrapped;

        public bool MoveNext()
        {
            m_currentWrapped = null;
            var list = m_entities;
            if (list == null)
                return false;

            while (++m_idx < list.Count)
            {
                if (!list[m_idx].IsDisposed)
                    return true;
            }

            m_entities = null;
            ReturnBlockThingsList(list);
            return false;
        }

        public ZScriptObject? GetCurrentWrapped()
        {
            if (m_currentWrapped != null)
                return m_currentWrapped;
            var list = m_entities;
            if (list == null || (uint)m_idx >= (uint)list.Count)
                return null;
            var e = list[m_idx];
            if (e.IsDisposed)
                return null;
            m_currentWrapped = e.ScriptInstance ?? runtime?.GetOrWrapEntity(e);
            return m_currentWrapped;
        }
    }

    private static void CollectBlockThingsEntities(ZScriptWorldRuntime rt, double cx, double cy, double radius, List<Entity> list)
    {
        if (radius < 0) return;
        double rSq = radius * radius;
        int checkCounter = ++WorldStatic.CheckCounter;
        var blockmap = rt.World.Blockmap;
        var dataEntities = rt.World.DataCache.Entities;
        var it = blockmap.CreateBoxIteration(cx, cy, radius);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref blockmap.Entities[by * it.Width + bx];
                for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                {
                    var e = dataEntities[block.EntityIndices[i]];
                    if (e.BlockmapCount == checkCounter) continue;
                    e.BlockmapCount = checkCounter;
                    if (e.IsDisposed) continue;
                    double dx = e.Position.X - cx;
                    double dy = e.Position.Y - cy;
                    if (dx * dx + dy * dy <= rSq)
                        list.Add(e);
                }
            }
        }
    }

    private static void CollectBlockLines(ZScriptWorldRuntime rt, double cx, double cy, double radius, List<ZScriptObject> list)
    {
        if (radius < 0) return;
        int checkCounter = ++WorldStatic.CheckCounter;
        var blockmap = rt.World.Blockmap;
        var worldLines = rt.World.Lines;
        var it = blockmap.CreateBoxIteration(cx, cy, radius);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                var block = blockmap.Lines[by * it.Width + bx];
                int end = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < end; i++)
                {
                    int lineId = blockmap.BlockLines[i].LineId;
                    if ((uint)lineId >= (uint)worldLines.Count) continue;
                    var line = worldLines[lineId];
                    if (line.BlockmapCount == checkCounter) continue;
                    line.BlockmapCount = checkCounter;
                    if (rt.WrapLine(line) is { } wrapped)
                        list.Add(wrapped);
                }
            }
        }
    }


    private static void RegisterExtendedWorldBindings2(
        ZScriptCompiledProgram program, ZScriptClass actorCls, ZScriptClass levelCls,
        ZScriptClass sectorCls, ZScriptClass secPlaneCls, ZScriptClass f3dFloorCls,
        ZScriptClass lineCls, ZScriptClass texIdCls, ZScriptClass lineTraceDataCls,
        ZScriptClass visualThinkerCls, out ZScriptClass terrainDefCls)
    {
        // FLineTraceData.Hit3DFloor as F3DFloor struct ref
        AddScriptStructField(lineTraceDataCls, "Hit3DFloor", ZScriptType.ForClass(f3dFloorCls));

        // Sector & F3DFloor constants
        sectorCls.Constants["SECMF_FAKEFLOORONLY"] = ZScriptValue.FromInt(2);
        sectorCls.Constants["SECMF_UNDERWATER"] = ZScriptValue.FromInt(4);
        sectorCls.Constants["SECMF_UNDERWATERMASK"] = ZScriptValue.FromInt(12);
        f3dFloorCls.Constants["FF_EXISTS"] = ZScriptValue.FromInt(1);
        f3dFloorCls.Constants["FF_SOLID"] = ZScriptValue.FromInt(2);
        f3dFloorCls.Constants["FF_RENDERSIDES"] = ZScriptValue.FromInt(4);
        f3dFloorCls.Constants["FF_RENDERPLANES"] = ZScriptValue.FromInt(8);
        f3dFloorCls.Constants["FF_RENDERALL"] = ZScriptValue.FromInt(12);
        f3dFloorCls.Constants["FF_SWIMMABLE"] = ZScriptValue.FromInt(16);
        var destructibleCls = EnsureClass(program, "Destructible", null, ZScriptScope.Play, isStruct: true);
        AddMethod(destructibleCls, "ProjectileHitPlane", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Static, NoOpNative);
        AddMethod(destructibleCls, "ProjectileHitLinedef", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Static, NoOpNative);

        terrainDefCls = EnsureClass(program, "TerrainDef", null, ZScriptScope.Data, isStruct: true);
        AddScriptStructField(terrainDefCls, "TerrainName", ZScriptType.Name);
        AddScriptStructField(terrainDefCls, "IsLiquid", ZScriptType.Bool);
        AddScriptStructField(terrainDefCls, "FootClip", ZScriptType.Double);
        AddScriptStructField(terrainDefCls, "Friction", ZScriptType.Double);
        AddScriptStructField(terrainDefCls, "DamageAmount", ZScriptType.Int);
        AddScriptStructField(terrainDefCls, "DamageTimeMask", ZScriptType.Int);
        AddScriptStructField(terrainDefCls, "Splash", ZScriptType.Int);

        var fCheckPosCls = EnsureClass(program, "FCheckPosition", null, ZScriptScope.Play, isStruct: true);
        AddScriptStructField(fCheckPosCls, "thing", ZScriptType.ForClass(actorCls));
        AddScriptStructField(fCheckPosCls, "pos", ZScriptType.Vector3);
        AddScriptStructField(fCheckPosCls, "sector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "floorz", ZScriptType.Double);
        AddScriptStructField(fCheckPosCls, "ceilingz", ZScriptType.Double);
        AddScriptStructField(fCheckPosCls, "dropoffz", ZScriptType.Double);
        AddScriptStructField(fCheckPosCls, "floorpic", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(fCheckPosCls, "floorsector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "ceilingpic", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(fCheckPosCls, "ceilingsector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "touchmidtex", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "abovemidtex", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "floatok", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "FromPMove", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "ceilingline", ZScriptType.ForClass(lineCls));
        AddScriptStructField(fCheckPosCls, "stepthing", ZScriptType.ForClass(actorCls));
        AddScriptStructField(fCheckPosCls, "DoRipping", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "portalstep", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "portalgroup", ZScriptType.Int);
        AddScriptStructField(fCheckPosCls, "BlockingMobj", ZScriptType.ForClass(actorCls));
        AddScriptStructField(fCheckPosCls, "BlockingLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(fCheckPosCls, "Blocking3DFloor", ZScriptType.ForClass(f3dFloorCls));
        AddScriptStructField(fCheckPosCls, "BlockingCeiling", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "BlockingFloor", ZScriptType.ForClass(sectorCls));
        AddMethod(fCheckPosCls, "ClearLastRipped", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);

        var lookExParamsCls = EnsureClass(program, "LookExParams", null, ZScriptScope.Data, isStruct: true);
        AddScriptStructField(lookExParamsCls, "Fov", ZScriptType.Double);
        AddScriptStructField(lookExParamsCls, "minDist", ZScriptType.Double);
        AddScriptStructField(lookExParamsCls, "maxDist", ZScriptType.Double);
        AddScriptStructField(lookExParamsCls, "maxHearDist", ZScriptType.Double);
        AddScriptStructField(lookExParamsCls, "flags", ZScriptType.Int);
        AddScriptStructField(lookExParamsCls, "seestate", ZScriptType.State);

        // VisualThinker native-backed fields & methods
        static ZScriptVisualThinkerHost? GetVisualThinker(ZScriptObject? self) =>
            self?.NativeHost as ZScriptVisualThinkerHost;

        AddField(visualThinkerCls, "Pos", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec3.FromVec3D(vt.Pos) : new ZScriptVec3()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec3 v) vt.Pos = v.ToVec3D(); });
        AddField(visualThinkerCls, "Prev", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec3.FromVec3D(vt.Prev) : new ZScriptVec3()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec3 v) vt.Prev = v.ToVec3D(); });
        AddField(visualThinkerCls, "Vel", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec3.FromVec3D(vt.Vel) : new ZScriptVec3()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec3 v) vt.Vel = v.ToVec3D(); });
        AddField(visualThinkerCls, "Scale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec2.FromVec2D(vt.Scale) : new ZScriptVec2(1, 1)),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec2 v) vt.Scale = v.ToVec2D(); });
        AddField(visualThinkerCls, "PrevScale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec2.FromVec2D(vt.PrevScale) : new ZScriptVec2(1, 1)),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec2 v) vt.PrevScale = v.ToVec2D(); });
        AddField(visualThinkerCls, "Offset", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec2.FromVec2D(vt.Offset) : new ZScriptVec2()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec2 v) vt.Offset = v.ToVec2D(); });
        AddField(visualThinkerCls, "Alpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.Alpha ?? 1.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Alpha = val.AsDouble(); });
        AddField(visualThinkerCls, "PrevAlpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.PrevAlpha ?? 1.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.PrevAlpha = val.AsDouble(); });
        AddField(visualThinkerCls, "Roll", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.Roll ?? 0.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Roll = val.AsDouble(); });
        AddField(visualThinkerCls, "PrevRoll", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.PrevRoll ?? 0.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.PrevRoll = val.AsDouble(); });
        AddField(visualThinkerCls, "Flags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.Flags ?? 0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Flags = val.AsInt(); });
        AddField(visualThinkerCls, "ScFlags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.ScFlags ?? 0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.ScFlags = val.AsInt(); });
        AddField(visualThinkerCls, "LightLevel", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.LightLevel ?? -1),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.LightLevel = val.AsInt(); });
        AddField(visualThinkerCls, "Translation", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.Translation ?? 0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Translation = val.AsInt(); });
        AddField(visualThinkerCls, "SColor", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt((int)(GetVisualThinker(self)?.SColor ?? 0xFFFFFFu)),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.SColor = (uint)(val.AsInt() & 0xFFFFFF); });
        AddField(visualThinkerCls, "Texture", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                int idx = GetVisualThinker(self)?.TextureIndex ?? 0;
                var rt = GetRuntime(vm);
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            },
            (vm, self, val) =>
            {
                if (GetVisualThinker(self) is not { } vt)
                    return;
                int texIdx = 0;
                if (val.RefVal is ZScriptObject tObj)
                {
                    if (tObj.NativeHost is int h)
                        texIdx = h;
                    else if (tObj.Class.FindField("TexIndex") is { } tf)
                        texIdx = tObj.GetScriptField(tf).AsInt();
                }
                else
                {
                    texIdx = val.AsInt();
                }
                vt.TextureIndex = texIdx;
                if (texIdx > 0 && GetRuntime(vm) is { } rt && rt.TryGetTextureInfo(texIdx, out string texName, out _, out _))
                    vt.TextureName = texName;
                else
                    vt.TextureName = null;
            });

        AddMethod(visualThinkerCls, "SetRenderStyle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetVisualThinker(self) is { } vt && args.Length > 0)
                    vt.RenderStyle = (RenderStyle)args[0].AsInt();
            }, ("style", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(visualThinkerCls, "GetRenderStyle", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt((int)(GetVisualThinker(self)?.RenderStyle ?? RenderStyle.Normal));
            });
        AddMethod(visualThinkerCls, "UpdateWaterLevel", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(visualThinkerCls, "Tick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetVisualThinker(self) is not { } vt)
                    return;
                vt.Prev = vt.Pos;
                vt.PrevRoll = vt.Roll;
                vt.PrevScale = vt.Scale;
                vt.PrevAlpha = vt.Alpha;
                vt.Pos += vt.Vel;
                vt.HasTicked = true;
            });
        // Sector FColormap struct & Sector.ColorMap field (so cursector.colormap.lightcolor returns white 0x00FFFFFF)
        var fColormapCls = EnsureClass(program, "FColormap", null, ZScriptScope.Data, isStruct: true);
        AddField(fColormapCls, "LightColor", ZScriptType.Color, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromInt(0x00FFFFFF));
        AddField(fColormapCls, "FadeColor", ZScriptType.Color, ZScriptScope.Data,
            (_, _) => ZScriptValue.Zero);
        AddField(fColormapCls, "Desaturation", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.Zero);
        AddField(fColormapCls, "BlendFactor", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.Zero);
        var defaultColorMapObj = fColormapCls.CreateInstance(0);
        AddField(sectorCls, "ColorMap", ZScriptType.ForClass(fColormapCls), ZScriptScope.Data,
            (_, _) => ZScriptValue.FromRef(defaultColorMapObj), readOnly: true);
        // LevelLocals methods
        var levelIsFrozenMethod = AddMethod(levelCls, "IsFrozen", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetRuntime(vm)?.GlobalFreeze ?? false); });
        levelIsFrozenMethod.IsTickQuiescencePure = true;
        levelIsFrozenMethod.FastKind = ZScriptNativeMethodFastKind.LevelIsFrozen;
        AddMethod(levelCls, "SetFrozen", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (GetRuntime(vm) is { } rt && args.Length > 0)
                    rt.GlobalFreeze = args[0].AsBool();
            });
        AddMethod(levelCls, "ExitLevel", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                GetRuntime(vm)?.World.ExitLevel(ExitLevelArgs.NextMap());
            });
        AddMethod(levelCls, "IsJumpingAllowed", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromBool(rt == null || !rt.World.MapInfo.HasOption(Resources.Definitions.MapInfo.MapOptions.NoJump));
            });
        AddMethod(levelCls, "PointOnLineSide", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 pt && args[1].RefVal is ZScriptObject lo && lo.NativeHost is Line line)
                    res[0] = ZScriptValue.FromInt(line.Segment.OnRight(new Vec2D(pt.X, pt.Y)) ? 1 : 0);
                else res[0] = ZScriptValue.Zero;
            });
        AddMethod(levelCls, "SpawnVisualThinker", ZScriptType.ForClass(visualThinkerCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                ZScriptClass? targetCls = null;
                if (args.Length > 0)
                {
                    if (args[0].RefVal is ZScriptClass c)
                        targetCls = c;
                    else
                    {
                        string clsName = ReadStringOrName(vm, args[0]);
                        if (!string.IsNullOrEmpty(clsName))
                            targetCls = vm.Program.FindClass(clsName);
                    }
                }
                targetCls ??= visualThinkerCls;

                var host = new ZScriptVisualThinkerHost();
                int objId = rt?.Thinkers.AllocateObjectId() ?? 0;
                var instance = targetCls.CreateInstance(objId, host);
                if (rt != null && instance is ZScriptThinker thinker)
                {
                    thinker.PostBeginPlayCalled = true;
                    if (targetCls.HasCustomPostBeginPlay)
                    {
                        var pbp = targetCls.FindMethod("PostBeginPlay");
                        if (pbp != null)
                            vm.InvokeMethod(pbp, thinker, ReadOnlySpan<ZScriptValue>.Empty);
                    }
                    if (!thinker.IsDestroyed)
                    {
                        rt.Thinkers.Register(thinker);
                        rt.VisualThinkers.Add(thinker);
                    }
                }
                res[0] = ZScriptValue.FromRef(instance);
            }, ("type", ZScriptType.ForClassRef(visualThinkerCls), null));
        AddMethod(levelCls, "TimeFormatted", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                int tics = GetRuntime(vm)?.World.LevelTime ?? 0;
                int totalSec = tics / 35;
                int h = totalSec / 3600;
                int m = (totalSec % 3600) / 60;
                int s = totalSec % 60;
                res[0] = ZScriptValue.FromString(h > 0 ? $"{h:D2}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}");
            });

        // Sector & SecPlane methods
        AddMethod(sectorCls, "Get3DFloorCount", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Sector sec ? sec.Sectors3D.Length : 0); });
        AddMethod(sectorCls, "Get3DFloor", ZScriptType.ForClass(f3dFloorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                if (rt != null && self?.NativeHost is Sector sec && (uint)idx < (uint)sec.Sectors3D.Length)
                    res[0] = ZScriptValue.FromRef(rt.WrapSector3D(sec.Sectors3D[idx]));
                else
                    res[0] = ZScriptValue.Null;
            });
        var secPlaneIsSlopeMethod = AddMethod(secPlaneCls, "IsSlope", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                if (vm.TraceTickPurity) vm.TraceReadPosition = true;
                rc = 1;
                res[0] = ZScriptValue.FromBool(self?.NativeHost is SectorPlane sp && (Math.Abs(sp.Plane.A) > 1e-6 || Math.Abs(sp.Plane.B) > 1e-6));
            });
        secPlaneIsSlopeMethod.IsTickQuiescencePure = true;

        AddMethod(sectorCls, "GetHeightSec", ZScriptType.ForClass(sectorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector sec && sec.TransferHeights != null)
                    res[0] = ZScriptValue.FromRef(rt.WrapSector(sec.TransferHeights.ControlSector));
                else
                    res[0] = ZScriptValue.Null;
            });
        AddMethod(sectorCls, "GetTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector sec)
                {
                    int pos = args.Length > 0 ? args[0].AsInt() : 0;
                    int handle = pos == 1 ? sec.Ceiling.TextureHandle : sec.Floor.TextureHandle;
                    res[0] = ZScriptValue.FromRef(rt.CreateTextureId(handle));
                }
                else res[0] = ZScriptValue.Null;
            });
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static ZScriptObject? ExecuteThinkerIteratorNext(ZScriptVm vm, ZScriptObject? self)
    {
        if (self?.NativeHost is not ZScriptObjectEnumerator en)
            return null;
        while (en.MoveNext(vm))
        {
            var cur = en.Current;
            if (cur == null || cur.IsDestroyed) continue;
            if (cur.NativeHost is Entity ent && ent.IsDisposed) continue;
            if (cur.NativeHost is ZScriptAttachedInventory att && att.Owner.IsDisposed) continue;
            return cur;
        }
        return null;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static void ExecuteThinkerIteratorReinit(ZScriptObject? self)
    {
        if (self?.NativeHost is ZScriptObjectEnumerator en)
            en.Reset();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static int ExecuteThinkerIteratorCountRemaining(ZScriptVm vm, ZScriptObject? self, ZScriptClass? castTarget) =>
        self?.NativeHost is ZScriptObjectEnumerator en ? en.CountRemaining(vm, castTarget) : 0;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool ExecuteBlockThingsIteratorNext(ZScriptObject? self) =>
        self?.NativeHost is ZScriptBlockThingsEnumerator en && en.MoveNext();

    private sealed class ZScriptObjectEnumerator
    {
        private readonly List<ZScriptObject>? m_items;
        private readonly ZScriptAttachedInventoryBucket? m_bucket;
        private readonly ZScriptCustomStatBucket? m_customStatBucket;
        private readonly int m_customStatNum;
        private readonly string? m_customFilter;
        private readonly bool m_customMatchAll;
        private ZScriptClass? m_customFilterClass;
        private bool m_customFilterResolved;
        private readonly ZScriptWorldRuntime? m_runtime;
        private int m_idx = -1;
        private int m_bucketPhase; // 0 = Active, 1 = Quiescent (full bucket scan)
        private bool m_pureMode;
        private bool m_canQuiescePrev;
        private bool m_hasBudgetDist;
        private bool m_hasLiveRenderer;
        private int m_renderCutoffTick;
        private double m_budgetDistSq;
        private double m_playerX, m_playerY;
        private ZScriptObject? m_prevToken;
        private Entity? m_prevOwner;
        private double m_snapAngle, m_snapPitch, m_snapRoll, m_snapScaleX, m_snapScaleY;
        private Vec3D m_snapPos, m_snapVel, m_snapWorldOffset;
        private int m_snapHealth, m_snapRenderFlags, m_snapFlags1, m_snapFlags2, m_snapFlags3, m_snapMoveDir, m_snapFrameIdx;
        private ZDoomEntityFlags m_snapZDoomFlags;

        public ZScriptObject? Current { get; private set; }

        public ZScriptObjectEnumerator(List<ZScriptObject> items)
        {
            m_items = items;
        }

        public ZScriptObjectEnumerator(ZScriptAttachedInventoryBucket? bucket, ZScriptWorldRuntime runtime)
        {
            m_bucket = bucket;
            m_runtime = runtime;
        }

        public ZScriptObjectEnumerator(ZScriptCustomStatBucket? customStatBucket, int statNum, string filter, bool matchAll)
        {
            m_customStatBucket = customStatBucket;
            m_customStatNum = statNum;
            m_customFilter = filter;
            m_customMatchAll = matchAll;
            m_customStatBucket?.CompactIfNeeded(statNum);
            m_idx = (m_customStatBucket?.Head ?? 0) - 1;
        }

        public void Reset()
        {
            if (m_customStatBucket != null)
            {
                m_customStatBucket.CompactIfNeeded(m_customStatNum);
                m_idx = m_customStatBucket.Head - 1;
            }
            else
            {
                m_idx = -1;
            }
            m_bucketPhase = 0;
            Current = null;
        }

        public void BeginPurePass(ZScriptVm vm)
        {
            if (m_bucket == null || m_runtime == null)
                return;
            m_runtime.PreparePureBucketPass(m_bucket);
            m_pureMode = true;
            m_canQuiescePrev = false;
            m_idx = m_bucket.Active.Count;
            m_prevToken = null;
            m_prevOwner = null;
            vm.TrackedIterationToken = null;
            vm.TrackedIterationMutated = false;

            var world = m_runtime.World;
            m_budgetDistSq = world.EffectiveSmoothRotationDistanceSquared;
            m_hasBudgetDist = !double.IsPositiveInfinity(m_budgetDistSq);
            m_hasLiveRenderer = world.LastRenderGametick > 0;
            m_renderCutoffTick = world.LastRenderGametick - 2;
            var player = world.Player;
            if (player != null)
            {
                m_playerX = player.Position.X;
                m_playerY = player.Position.Y;
            }
            else
            {
                m_hasBudgetDist = false;
            }
        }

        public void EndPurePass(ZScriptVm vm)
        {
            if (!m_pureMode)
                return;
            FinalizePreviousPureItem(vm);
            m_pureMode = false;
        }

        public bool MoveNext()
        {
            if (m_items != null)
            {
                if (++m_idx < m_items.Count)
                {
                    Current = m_items[m_idx];
                    return true;
                }
                Current = null;
                return false;
            }
            return MoveNextBucketFull();
        }

        public int CountRemaining(ZScriptVm vm, ZScriptClass? castTarget)
        {
            if (m_customStatBucket != null)
            {
                m_customStatBucket.CompactIfNeeded(m_customStatNum);
                int startIdx = m_idx < m_customStatBucket.Head - 1 ? m_customStatBucket.Head - 1 : m_idx;
                var items = m_customStatBucket.Items;
                int itemCount = items.Count;

                // O(1) exact path when scanning an entire custom stat bucket of Actor/Thinker entities
                if (startIdx < m_customStatBucket.Head && m_customMatchAll &&
                    (castTarget == null ||
                     castTarget.Name.Equals("Actor", StringComparison.OrdinalIgnoreCase) ||
                     castTarget.Name.Equals("Thinker", StringComparison.OrdinalIgnoreCase)))
                {
                    m_idx = itemCount;
                    Current = null;
                    return m_customStatBucket.LiveCount;
                }

                if (!m_customMatchAll && !m_customFilterResolved)
                {
                    m_customFilterResolved = true;
                    m_customFilterClass = !string.IsNullOrEmpty(m_customFilter) ? vm.Program.FindClass(m_customFilter) : null;
                }

                int total = 0;
                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items);
                var filterCls = m_customFilterClass;
                for (int i = startIdx + 1; i < span.Length; i++)
                {
                    var t = span[i];
                    if (t.IsDestroyed || t.StatNum != m_customStatNum)
                        continue;
                    if (t.NativeHost is Entity ent)
                    {
                        if (ent.IsDisposed)
                            continue;
                        if (!m_customMatchAll)
                        {
                            if (filterCls != null)
                            {
                                if (!t.Class.IsDescendantOf(filterCls))
                                    continue;
                            }
                            else if (!EntityMatchesTypeFilter(vm, ent, m_customFilter ?? string.Empty, matchAll: false))
                            {
                                continue;
                            }
                        }
                    }
                    else if (!m_customMatchAll)
                    {
                        if (filterCls != null)
                        {
                            if (!t.Class.IsDescendantOf(filterCls))
                                continue;
                        }
                        else if (!t.Class.IsDescendantOf(m_customFilter ?? string.Empty))
                        {
                            continue;
                        }
                    }

                    if (castTarget != null && !t.Class.IsDescendantOf(castTarget))
                    {
                        m_idx = i;
                        Current = null;
                        return total;
                    }
                    total++;
                }

                m_idx = itemCount;
                Current = null;
                return total;
            }

            int count = 0;
            while (MoveNext(vm))
            {
                var cur = Current;
                if (cur == null || cur.IsDestroyed) continue;
                if (cur.NativeHost is Entity ent && ent.IsDisposed) continue;
                if (cur.NativeHost is ZScriptAttachedInventory att && att.Owner.IsDisposed) continue;
                if (castTarget != null && !cur.Class.IsDescendantOf(castTarget))
                    break;
                count++;
            }
            Current = null;
            return count;
        }

        public bool MoveNext(ZScriptVm vm)
        {
            if (m_customStatBucket != null)
            {
                if (!m_customMatchAll && !m_customFilterResolved)
                {
                    m_customFilterResolved = true;
                    m_customFilterClass = !string.IsNullOrEmpty(m_customFilter) ? vm.Program.FindClass(m_customFilter) : null;
                }
                var items = m_customStatBucket.Items;
                var filterCls = m_customFilterClass;
                while (++m_idx < items.Count)
                {
                    var t = items[m_idx];
                    if (t.IsDestroyed || t.StatNum != m_customStatNum)
                        continue;
                    if (t.NativeHost is Entity ent)
                    {
                        if (ent.IsDisposed)
                            continue;
                        if (!m_customMatchAll)
                        {
                            if (filterCls != null)
                            {
                                if (!t.Class.IsDescendantOf(filterCls))
                                    continue;
                            }
                            else if (!EntityMatchesTypeFilter(vm, ent, m_customFilter ?? string.Empty, matchAll: false))
                            {
                                continue;
                            }
                        }
                    }
                    else if (!m_customMatchAll)
                    {
                        if (filterCls != null)
                        {
                            if (!t.Class.IsDescendantOf(filterCls))
                                continue;
                        }
                        else if (!t.Class.IsDescendantOf(m_customFilter ?? string.Empty))
                        {
                            continue;
                        }
                    }
                    Current = t;
                    return true;
                }
                Current = null;
                return false;
            }
            if (!m_pureMode)
                return MoveNext();

            if (m_canQuiescePrev)
                FinalizePreviousPureItem(vm);
            else
            {
                m_prevToken = null;
                m_prevOwner = null;
                vm.TrackedIterationToken = null;
                vm.TrackedIterationMutated = false;
            }

            var active = m_bucket!.Active;
            while (true)
            {
                m_idx--;
                if (m_idx >= active.Count)
                    m_idx = active.Count - 1;
                if (m_idx < 0)
                {
                    Current = null;
                    return false;
                }

                var item = active[m_idx];
                if (item.IsDestroyed)
                    continue;

                Entity? owner = item.NativeHost is ZScriptAttachedInventory att ? att.Owner : null;
                if (owner != null && owner.IsDisposed)
                    continue;

                bool canQuiesce = false;
                if (owner != null)
                {
                    bool isDead = owner.IsDead();
                    bool hasTarget = owner.Target() != null;

                    // Distance / visibility / playsim-budget gating for pure visual-only passes:
                    // skip active combat monsters that are off-screen or beyond SlowTickDistance / dynamic budget.
                    // Dead actors and unalerted actors still run so slope alignment and quiescence settle cleanly.
                    if (!isDead && hasTarget)
                    {
                        if (m_hasLiveRenderer && owner.LastRenderGametick < m_renderCutoffTick)
                            continue;

                        if (m_hasBudgetDist)
                        {
                            double dx = owner.Position.X - m_playerX;
                            double dy = owner.Position.Y - m_playerY;
                            if (dx * dx + dy * dy > m_budgetDistSq)
                                continue;
                        }
                    }

                    canQuiesce = isDead || !hasTarget;
                    if (canQuiesce)
                    {
                        m_prevToken = item;
                        m_prevOwner = owner;
                        m_snapAngle = owner.AngleRadians;
                        m_snapPitch = owner.PitchRadians;
                        m_snapRoll = owner.RollRadians;
                        m_snapScaleX = owner.Scale.X;
                        m_snapScaleY = owner.Scale.Y;
                        m_snapPos = owner.Position;
                        m_snapVel = owner.Velocity;
                        m_snapWorldOffset = owner.WorldOffset;
                        m_snapHealth = owner.Health;
                        m_snapRenderFlags = owner.RenderFlags;
                        m_snapFlags1 = owner.Flags.Flags1;
                        m_snapFlags2 = owner.Flags.Flags2;
                        m_snapFlags3 = owner.Flags.Flags3;
                        m_snapZDoomFlags = owner.ZDoomFlags;
                        m_snapMoveDir = owner.MoveDirInt;
                        m_snapFrameIdx = owner.FrameState.Frame.MasterFrameIndex;
                        vm.TrackedIterationToken = item;
                        vm.TrackedIterationMutated = false;
                    }
                }

                m_canQuiescePrev = canQuiesce;
                Current = item;
                return true;
            }
        }

        private bool MoveNextBucketFull()
        {
            if (m_bucket == null)
            {
                Current = null;
                return false;
            }

            while (true)
            {
                var list = m_bucketPhase == 0 ? m_bucket.Active : m_bucket.Quiescent;
                if (++m_idx < list.Count)
                {
                    Current = list[m_idx];
                    return true;
                }
                if (m_bucketPhase == 0)
                {
                    m_bucketPhase = 1;
                    m_idx = -1;
                    continue;
                }
                Current = null;
                return false;
            }
        }

        private void FinalizePreviousPureItem(ZScriptVm vm)
        {
            var tok = m_prevToken;
            var owner = m_prevOwner;
            m_prevToken = null;
            m_prevOwner = null;
            bool mutated = vm.TrackedIterationMutated;
            vm.TrackedIterationToken = null;
            vm.TrackedIterationMutated = false;

            if (tok == null || owner == null || mutated || tok.IsDestroyed || owner.IsDisposed)
                return;

            if ((owner.IsDead() || owner.Target() == null) &&
                owner.Velocity == Vec3D.Zero &&
                owner.Position == owner.PrevPosition &&
                owner.PrevAngleRadians == owner.AngleRadians &&
                owner.PrevPitchRadians == owner.PitchRadians &&
                owner.PrevRollRadians == owner.RollRadians &&
                owner.AngleRadians == m_snapAngle &&
                owner.PitchRadians == m_snapPitch &&
                owner.RollRadians == m_snapRoll &&
                owner.RenderFlags == m_snapRenderFlags &&
                owner.Health == m_snapHealth &&
                owner.Position == m_snapPos &&
                owner.Velocity == m_snapVel &&
                owner.Scale.X == m_snapScaleX &&
                owner.Scale.Y == m_snapScaleY &&
                owner.WorldOffset == m_snapWorldOffset &&
                owner.Flags.Flags1 == m_snapFlags1 &&
                owner.Flags.Flags2 == m_snapFlags2 &&
                owner.Flags.Flags3 == m_snapFlags3 &&
                owner.ZDoomFlags == m_snapZDoomFlags &&
                owner.MoveDirInt == m_snapMoveDir &&
                owner.FrameState.Frame.MasterFrameIndex == m_snapFrameIdx)
            {
                m_runtime!.MarkAttachedInventoryQuiescent(tok, owner);
            }
        }
    }

    private sealed class ZScriptIntEnumerator(List<int> items)
    {
        private readonly List<int> m_items = items;
        private int m_idx = -1;
        public int Current => (uint)m_idx < (uint)m_items.Count ? m_items[m_idx] : -1;
        public bool MoveNext() => ++m_idx < m_items.Count;
    }
}
