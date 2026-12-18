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
    private static void RegisterExtendedActorBindings(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls, ZScriptClass ammoCls,
        ZScriptClass basicArmorCls, ZScriptClass basicArmorPickupCls, ZScriptClass basicArmorBonusCls,
        ZScriptClass sectorCls, ZScriptClass lineCls, ZScriptClass texIdCls)
    {
        // Actor fields
        AddField(actorCls, "CeilingPic", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                int idx = GetEntity(self)?.Sector.Ceiling.TextureHandle ?? 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, readOnly: true);

        AddField(actorCls, "FloorPic", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                int idx = GetEntity(self)?.Sector.Floor.TextureHandle ?? 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, readOnly: true);

        AddField(actorCls, "FloorSector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? GetRuntime(vm)?.WrapSector(e.Sector) : null), readOnly: true);

        AddField(actorCls, "CeilingSector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? GetRuntime(vm)?.WrapSector(e.Sector) : null), readOnly: true);

        AddField(actorCls, "BlockingMobj", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.BlockingEntity is Entity b && !b.IsDisposed ? GetRuntime(vm)?.GetOrWrapEntity(b) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.BlockingEntity = GetEntity(val.RefVal as ZScriptObject); });

        AddField(actorCls, "BlockingLine", ZScriptType.ForClass(lineCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e)
                    return ZScriptValue.Null;
                if (e.ScriptBlockingLine != null)
                    return ZScriptValue.FromRef(rt.WrapLine(e.ScriptBlockingLine));
                if (e.BlockingBlockLineIndex < 0)
                    return ZScriptValue.Null;
                var blockLines = rt.World.Blockmap.BlockLines;
                if ((uint)e.BlockingBlockLineIndex < (uint)blockLines.Length)
                {
                    int lineId = blockLines[e.BlockingBlockLineIndex].LineId;
                    if ((uint)lineId < (uint)rt.World.Lines.Count)
                        return ZScriptValue.FromRef(rt.WrapLine(rt.World.Lines[lineId]));
                }
                return ZScriptValue.Null;
            },
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                    e.ScriptBlockingLine = val.RefVal is ZScriptObject obj ? obj.NativeHost as Helion.World.Geometry.Lines.Line : null;
            });

        AddField(actorCls, "bloodcolor", ZScriptType.Color, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(0), (_, _, _) => { });
        AddField(actorCls, "bouncefactor", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.BounceFactor ?? 0.7),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.BounceFactor = val.AsDouble(); });
        AddField(actorCls, "MaxStepHeight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.MaxStepHeight ?? 24.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.MaxStepHeight = val.AsDouble(); });
        AddField(actorCls, "maxDropOffHeight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.MaxDropOffHeight ?? 24.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.MaxDropOffHeight = val.AsDouble(); });
        AddField(actorCls, "SpawnPoint", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec3.FromVec3D(e.SpawnPoint) : new ZScriptVec3()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v) e.SpawnPoint = v.ToVec3D(); });
        AddField(actorCls, "ripperlevel", ZScriptType.Int, ZScriptScope.Play, (_, _) => ZScriptValue.Zero, (_, _, _) => { });
        AddField(actorCls, "Inv", ZScriptType.ForClass(invCls), ZScriptScope.Play, (_, _) => ZScriptValue.Null, readOnly: true);
        AddField(actorCls, "bRIPPER", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.Ripper() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetRipper(val.AsBool()); });
        AddField(actorCls, "bSkyExplode", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.SkyExplode) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.SkyExplode;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.SkyExplode;
                }
            });
        AddField(actorCls, "bTHRUACTORS", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.ThruActors() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetThruActors(val.AsBool()); });
        AddField(actorCls, "bBounceOnActors", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnActors) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnActors;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnActors;
                }
            });
        AddField(actorCls, "bONMOBJ", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.OnEntity() != null), (_, _, _) => { });
        AddField(actorCls, "bMBFBOUNCER", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.MbfBouncer() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetMbfBouncer(val.AsBool()); });
        AddField(actorCls, "bSTEALTH", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.Stealth() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetStealth(val.AsBool()); });

        AddField(actorCls, "Floorclip", ZScriptType.Double, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromFloat(0.0), (_, _, _) => { });

        AddField(actorCls, "bloodtranslation", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.ColormapIndex ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.ColormapIndex = val.AsInt(); });

        AddField(actorCls, "spawnFlags", ZScriptType.Int, ZScriptScope.Play,
            (_, _) => ZScriptValue.Zero, (_, _, _) => { });

        AddField(actorCls, "DamageType", ZScriptType.Name, ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(GetEntity(self)?.Properties.DamageType ?? "Normal")),
            (vm, self, val) => { if (GetEntity(self) is Entity e) e.Properties.DamageType = ReadStringOrName(vm, val); });

        AddField(actorCls, "bNoAttenPickupSound", ZScriptType.Bool, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromBool(false), (_, _, _) => { });
        AddField(actorCls, "bSpriteFlip", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.RenderFlags & (int)ZScriptRenderFlags.XFlip) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool()) e.RenderFlags |= (int)ZScriptRenderFlags.XFlip;
                    else e.RenderFlags &= ~(int)ZScriptRenderFlags.XFlip;
                }
            });
        AddField(actorCls, "bFloorHugger", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Definition.FloorHugger ?? false), (_, _, _) => { });
        AddField(actorCls, "bCeilingHugger", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Definition.CeilingHugger ?? false), (_, _, _) => { });

        // Actor methods
        AddMethod(actorCls, "SetInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 2) return;
                string type = ReadStringOrName(vm, args[0]);
                int desired = Math.Max(0, args[1].AsInt());
                int cur = ZScriptWorldRuntime.CountScriptInventory(e, type);
                if (desired > cur)
                    rt.GiveScriptInventory(e, type, desired - cur);
                else if (desired < cur)
                    rt.TakeScriptInventory(e, type, cur - desired);
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.Zero), ("createTossable", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "CopyBloodColor", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity dst || args.Length == 0 || GetEntity(args[0].RefVal as ZScriptObject) is not Entity src)
                    return;
                dst.Properties.BloodColor = src.Properties.BloodColor;
                dst.Properties.BloodPaletteColor = src.Properties.BloodPaletteColor;
                dst.Properties.ColormapIndex = src.Properties.ColormapIndex;
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Vel3DFromAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length < 3) return;
                double speed = args[0].AsDouble();
                double angRad = args[1].AsDouble() * ZScriptMath.DegToRad;
                double pitchRad = args[2].AsDouble() * ZScriptMath.DegToRad;
                double cosP = Math.Cos(pitchRad);
                e.Velocity = new Vec3D(speed * cosP * Math.Cos(angRad), speed * cosP * Math.Sin(angRad), -speed * Math.Sin(pitchRad));
                e.WakeForTick();
            }, ("speed", ZScriptType.Double, null), ("angle", ZScriptType.Double, null), ("pitch", ZScriptType.Double, null));

        AddMethod(actorCls, "SetZ", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.Position.Z = args[0].AsDouble();
                    e.WakeForTick();
                }
            }, ("z", ZScriptType.Double, null));

        AddMethod(actorCls, "Thrust", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double speed = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double angRad = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : e.AngleRadians;
                e.Velocity.X += speed * Math.Cos(angRad);
                e.Velocity.Y += speed * Math.Sin(angRad);
                e.WakeForTick();
            }, ("speed", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("angle", ZScriptType.Double, null));

        AddMethod(actorCls, "ExplodeMissile", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && e.Definition.DeathState.HasValue)
                {
                    e.Velocity = Vec3D.Zero;
                    e.Flags.ClearMissile();
                    e.FrameState.SetFrameIndex(e, e.Definition.DeathState.Value);
                }
            }, ("lin", ZScriptType.ForClass(lineCls), ZScriptValue.Null), ("target", ZScriptType.ForClass(actorCls), ZScriptValue.Null), ("onsky", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_SetBlend", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player || args.Length < 3 || GetRuntime(vm) is not { } rt) return;
                ParseZScriptColor(args[0], out byte r1, out byte g1, out byte b1);
                float a1 = (float)Math.Clamp(args[1].AsDouble(), 0.0, 1.0);
                int tics = Math.Max(0, args[2].AsInt());
                byte r2 = r1, g2 = g1, b2 = b1;
                if (args.Length > 3 && (args[3].Kind == ZScriptRegKind.String || args[3].AsInt() != 0))
                    ParseZScriptColor(args[3], out r2, out g2, out b2);
                float a2 = args.Length > 4 ? (float)Math.Clamp(args[4].AsDouble(), 0.0, 1.0) : 0f;
                double durationSec = tics / Constants.TicksPerSecond;
                rt.World.AcsExecutor.Hud.SetFadeRange(r1, g1, b1, a1, r2, g2, b2, a2, durationSec);
            }, ("color1", ZScriptType.Color, ZScriptValue.Zero), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("tics", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_SpriteOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    double x = args.Length > 0 ? args[0].AsDouble() : 0.0;
                    double y = args.Length > 1 ? args[1].AsDouble() : 0.0;
                    e.SpriteOffset = new Vec2D(x, y);
                }
            }, ("x", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("y", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_SetTranslation", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                string transName = ReadStringOrName(vm, args[0]);
                e.ScriptTranslation = transName;
                if (string.IsNullOrEmpty(transName))
                    e.Properties.ColormapIndex = null;
                else if (e.World.ArchiveCollection.Definitions.NamedTranslations.TryGetValue(transName, out int cmapIdx))
                    e.Properties.ColormapIndex = cmapIdx;
            }, ("transname", ZScriptType.Null, null));

        AddMethod(actorCls, "A_AttachLightDef", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 2) return;
                string lightId = ReadStringOrName(vm, args[0]);
                string lightDefName = ReadStringOrName(vm, args[1]);
                if (string.IsNullOrEmpty(lightId) || string.IsNullOrEmpty(lightDefName)) return;
                if (!e.World.ArchiveCollection.Definitions.GldefsDefinition.DynamicLights.TryGetValue(lightDefName, out var def))
                    return;
                e.AttachDynamicLight(new Entity.AttachedDynamicLight
                {
                    Id = lightId,
                    Type = def.Type,
                    Color = def.Color,
                    Size = def.Size,
                    SecondarySize = def.SecondarySize,
                    Interval = def.Interval,
                    Chance = def.Chance,
                    Offset = def.Offset,
                    Subtractive = def.Subtractive,
                    DontLightSelf = def.DontLightSelf,
                    IsWorldOffset = false,
                    SpawnTick = e.World.Gametick
                });
            }, ("lightid", ZScriptType.Null, null), ("lightdef", ZScriptType.Null, null));
        AddMethod(actorCls, "A_RemoveLight", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                e.RemoveDynamicLight(ReadStringOrName(vm, args[0]));
            }, ("lightid", ZScriptType.Null, null));

        AddMethod(actorCls, "A_Log", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length > 0)
                    Log.Debug("[ZScript A_Log] {0}", args[0].AsString());
            }, ("text", ZScriptType.String, ZScriptValue.FromString(string.Empty)), ("local", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(actorCls, "A_LogInt", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action, NoOpNative, ("v", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(actorCls, "A_LogFloat", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action, NoOpNative, ("v", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "GetAge", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Entity e ? Math.Max(0, e.World.Gametick - e.SpawnGametick) : 0);
            });

        AddMethod(actorCls, "Warp", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                var dest = GetEntity(args[0].RefVal as ZScriptObject);
                if (dest == null) return;
                double xofs = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double yofs = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double zofs = args.Length > 3 ? args[3].AsDouble() : 0.0;
                double angDeg = args.Length > 4 ? args[4].AsDouble() : 0.0;
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                double baseAng = (flags & 4) != 0 ? e.AngleRadians : dest.AngleRadians; // WARPF_USECALLERANGLE
                double finalAng = (flags & 2) != 0 ? angDeg * ZScriptMath.DegToRad : baseAng + angDeg * ZScriptMath.DegToRad;
                Vec3D newPos;
                if ((flags & 1024) != 0) // WARPF_ABSOLUTEPOSITION
                    newPos = new Vec3D(xofs, yofs, zofs);
                else if ((flags & 1) != 0) // WARPF_ABSOLUTEOFFSET
                    newPos = dest.Position + new Vec3D(xofs, yofs, zofs);
                else
                {
                    double c = Math.Cos(finalAng), s = Math.Sin(finalAng);
                    newPos = dest.Position + new Vec3D(xofs * c - yofs * s, xofs * s + yofs * c, zofs);
                }
                if ((flags & 256) != 0) // WARPF_TOFLOOR
                    newPos.Z = dest.HighestFloorZ + zofs;
                if ((flags & 512) == 0) // !WARPF_TESTONLY
                {
                    e.Position = newPos;
                    e.AngleRadians = finalAng;
                    if ((flags & 128) != 0) // WARPF_STOP
                        e.Velocity = Vec3D.Zero;
                    e.WakeForTick();
                }
                res[0] = ZScriptValue.FromBool(true);
            }, ("dest", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "GiveBody", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                int num = args[0].AsInt();
                int max = args.Length > 1 ? args[1].AsInt() : 0;
                int cap = max > 0 ? max : (e.PlayerObj != null ? e.Definition.Properties.Health : e.Definition.Properties.Health);
                if (cap <= 0) cap = 100;
                if (num > 0 && e.Health < cap)
                {
                    e.Health = Math.Min(cap, e.Health + num);
                    res[0] = ZScriptValue.FromBool(true);
                }
            }, ("num", ZScriptType.Int, ZScriptValue.Zero), ("max", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "AddInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) return;
                if (args[0].RefVal is ZScriptObject itemObj)
                    rt.GiveScriptInventory(e, itemObj.Class.Name, 1);
            }, ("item", ZScriptType.ForClass(invCls), null));

        AddMethod(actorCls, "SpawnBlood", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 3 || args[0].RefVal is not ZScriptVec3 pos) return;
                var selfEnt = GetEntity(self);
                string bloodClass = selfEnt?.Definition.Properties.BloodType ?? "Blood";
                if (string.IsNullOrEmpty(bloodClass)) bloodClass = "Blood";
                double dirRad = args[1].AsDouble() * (Math.PI / 180.0);
                int damage = args[2].AsInt();
                int stateOffset = damage <= 12 ? (damage >= 9 ? 1 : 2) : 0;
                var blood = rt.World.EntityManager.Create(
                    bloodClass,
                    pos.ToVec3D(),
                    beforeInit: b =>
                    {
                        b.AngleRadians = dirRad;
                        b.PrevAngleRadians = dirRad;
                        if (selfEnt != null)
                        {
                            b.SetTarget(selfEnt);
                            b.SetOwner(selfEnt);
                        }
                    },
                    skipNoDelay: stateOffset > 0);
                if (blood != null && !blood.IsDisposed)
                {
                    if (stateOffset > 0 && blood.Definition.SpawnState.HasValue)
                        blood.FrameState.SetFrameIndex(blood, blood.Definition.SpawnState.Value + stateOffset);
                    if (!blood.IsDisposed)
                        res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(blood));
                }
            }, ("pos1", ZScriptType.Vector3, null), ("dir", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("damage", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(actorCls, "IsInvulnerable", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Invulnerable() || (e is Player p && p.IsInvulnerable)));
            });

        AddMethod(actorCls, "PlayerNumber", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Player p ? p.PlayerNumber : -1);
            });

        AddMethod(actorCls, "PlayIdle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "PlayRunning", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "PlayAttacking", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "PlayAttacking2", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);

        AddMethod(actorCls, "A_OverlayPivotAlign", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 3) return;
                var w = p.AnimationWeapon ?? p.Weapon;
                w?.SetOverlayPivotAlign(args[0].AsInt(), args[1].AsInt(), args[2].AsInt());
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("halign", ZScriptType.Int, ZScriptValue.Zero), ("valign", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_OverlayRotate", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 1) return;
                var w = p.AnimationWeapon ?? p.Weapon;
                w?.SetOverlayRotate(args[0].AsInt(), args.Length > 1 ? args[1].AsDouble() : 0.0, args.Length > 2 ? args[2].AsInt() : 0);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("degrees", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_SetOverlaySprite", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 2 || GetRuntime(vm) is not { } rt) return;
                var w = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (w == null) return;
                int layer = args[0].AsInt();
                string spriteName = ReadStringOrName(vm, args[1]);
                if (!string.IsNullOrEmpty(spriteName))
                {
                    int spriteIdx = rt.World.ArchiveCollection.EntityFrameTable.GetSpriteIndex(spriteName);
                    w.SetOverlaySprite(layer, spriteIdx);
                }
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("sprite", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        AddMethod(actorCls, "SetPlayerProperty", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 3) return;
                bool set = args[1].AsInt() != 0;
                int which = args[2].AsInt();
                int mask = which switch
                {
                    0 => 64,   // CF_FROZEN
                    1 => 8,    // CF_NOTARGET
                    2 => 1024, // CF_INSTANTWEAPSWITCH
                    3 => 16,   // CF_FLY
                    4 => 2048, // CF_TOTALLYFROZEN
                    _ => 0
                };
                if (mask != 0)
                    p.ScriptCheatsMask = set ? (p.ScriptCheatsMask | mask) : (p.ScriptCheatsMask & ~mask);
            }, ("allplayers", ZScriptType.Int, ZScriptValue.Zero), ("set", ZScriptType.Int, ZScriptValue.Zero), ("which", ZScriptType.Int, ZScriptValue.Zero));

        // Inventory / Weapon / Armor fields
        AddField(invCls, "PickupSound", ZScriptType.Sound, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromString(GetEntity(self)?.Definition.Properties.Inventory.PickupSound ?? string.Empty),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Inventory.PickupSound = val.AsString(); });

        AddField(invCls, "UseSound", ZScriptType.Sound, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromString(GetEntity(self)?.Definition.Properties.Inventory.UseSound ?? string.Empty),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Inventory.UseSound = val.AsString(); });

        AddField(invCls, "Icon", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                string icon = GetEntity(self)?.Definition.Properties.Inventory.Icon ?? string.Empty;
                int idx = rt != null && !string.IsNullOrEmpty(icon) ? rt.ResolveTextureHandle(icon) : 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, (_, _, _) => { });

        AddField(weaponCls, "AmmoType1", ZScriptType.ForClassRef(ammoCls), ZScriptScope.Play,
            (vm, self) =>
            {
                string name = self?.NativeHost is Weapon w ? (w.Definition.Properties.Weapons.AmmoType1 ?? w.Definition.Properties.Weapons.AmmoType ?? string.Empty)
                    : (GetEntity(self)?.Definition.Properties.Weapons.AmmoType1 ?? GetEntity(self)?.Definition.Properties.Weapons.AmmoType ?? string.Empty);
                return ZScriptValue.FromRef(!string.IsNullOrEmpty(name) ? vm.Program.FindClass(name) : null);
            }, (_, _, _) => { });

        AddField(weaponCls, "AmmoType2", ZScriptType.ForClassRef(ammoCls), ZScriptScope.Play,
            (vm, self) =>
            {
                string name = self?.NativeHost is Weapon w ? (w.Definition.Properties.Weapons.AmmoType2 ?? string.Empty)
                    : (GetEntity(self)?.Definition.Properties.Weapons.AmmoType2 ?? string.Empty);
                return ZScriptValue.FromRef(!string.IsNullOrEmpty(name) ? vm.Program.FindClass(name) : null);
            }, (_, _, _) => { });

        AddField(weaponCls, "AmmoUse1", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoUse : (GetEntity(self)?.Definition.Properties.Weapons.AmmoUse ?? 0)),
            (_, _, _) => { });

        AddField(weaponCls, "AmmoUse2", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoUse2 : (GetEntity(self)?.Definition.Properties.Weapons.AmmoUse2 ?? 0)),
            (_, _, _) => { });
        AddField(weaponCls, "AmmoGive1", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoGive : (GetEntity(self)?.Definition.Properties.Weapons.AmmoGive ?? 0)),
            (_, _, _) => { });
        AddField(weaponCls, "AmmoGive2", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoGive2 : (GetEntity(self)?.Definition.Properties.Weapons.AmmoGive2 ?? 0)),
            (_, _, _) => { });

        AddField(weaponCls, "SlotNumber", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.SlotNumber : (GetEntity(self)?.Definition.Properties.Weapons.SlotNumber ?? -1)),
            (_, _, _) => { });

        AddField(weaponCls, "SlotPriority", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.SlotPriority : (GetEntity(self)?.Definition.Properties.Weapons.SlotPriority ?? 0.0)),
            (_, _, _) => { });

        AddField(basicArmorCls, "SavePercent", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.Armor.SavePercent ?? 0.33335),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SavePercent = val.AsDouble(); });
        AddField(basicArmorCls, "ActualSaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.SaveAmount ?? 0), (_, _, _) => { });

        AddField(basicArmorPickupCls, "SavePercent", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.Armor.SavePercent ?? 0.33335),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SavePercent = val.AsDouble(); });
        AddField(basicArmorPickupCls, "SaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.SaveAmount ?? 100),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SaveAmount = val.AsInt(); });

        AddField(basicArmorBonusCls, "SavePercent", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.Armor.SavePercent ?? 0.33335),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SavePercent = val.AsDouble(); });
        AddField(basicArmorBonusCls, "SaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.SaveAmount ?? 1),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SaveAmount = val.AsInt(); });
        AddField(basicArmorBonusCls, "MaxSaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.MaxSaveAmount ?? 200),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.MaxSaveAmount = val.AsInt(); });
    }


    private static void RegisterExtendedActorBindings2(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls, ZScriptClass ammoCls,
        ZScriptClass dropItemCls, ZScriptClass terrainDefCls)
    {
        // Actor fields
        AddField(actorCls, "AttackSound", ZScriptType.Sound, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(GetEntity(self)?.Definition.Properties.AttackSound ?? string.Empty)), readOnly: false);
        AddField(actorCls, "BounceSound", ZScriptType.Sound, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(GetEntity(self)?.Definition.Properties.BounceSound ?? string.Empty)), readOnly: false);
        AddField(actorCls, "bBounceOnFloors", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e &&
                ((e.ZDoomFlags & ZDoomEntityFlags.BounceOnFloors) != 0 ||
                 (e.Definition.Properties.BounceType != DecorateBounceType.None && !e.BounceOnCeilings && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnWalls) == 0))),
            (_, self, v) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (v.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnFloors;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnFloors;
                    e.RefreshZDoomBounceActive();
                }
            });
        AddField(actorCls, "bBounceOnWalls", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnWalls) != 0),
            (_, self, v) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (v.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnWalls;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnWalls;
                    e.RefreshZDoomBounceActive();
                }
            });
        AddField(actorCls, "bAllowBounceOnActors", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnActors) != 0),
            (_, self, v) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (v.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnActors;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnActors;
                }
            });
        AddField(actorCls, "bBounceAutoOff", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && e.HasZDoomBounceAutoOff()),
            (_, _, _) => { });
        AddField(actorCls, "bHitOwner", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), (_, _, _) => { });
        AddField(actorCls, "bNOBOSSRIP", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), (_, _, _) => { });
        AddField(actorCls, "bXFLIP", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.RenderFlags & (int)ZScriptRenderFlags.XFlip) != 0),
            (_, self, v) => { if (GetEntity(self) is Entity e) { if (v.AsBool()) e.RenderFlags |= (int)ZScriptRenderFlags.XFlip; else e.RenderFlags &= ~(int)ZScriptRenderFlags.XFlip; } });
        AddField(actorCls, "bouncecount", ZScriptType.Int, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Definition.Properties.BounceCount ?? 0),
            (_, _, _) => { });
        AddField(actorCls, "FloatBobStrength", ZScriptType.Double, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.FloatBobStrength ?? 1.0),
            (_, _, _) => { });
        AddField(actorCls, "MinVel", ZScriptType.Double, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromFloat(0.0), (_, _, _) => { });
        AddField(actorCls, "MissileHeight", ZScriptType.Double, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.MissileHeight ?? 32.0), (_, _, _) => { });
        AddField(actorCls, "SpawnAngle", ZScriptType.Int, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)Math.Round(e.AngleRadians * ZScriptMath.RadToDeg) : 0),
            (_, _, _) => { });
        AddField(actorCls, "special1", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Args.Arg0 ?? 0),
            (_, self, v) => { if (GetEntity(self) is Entity e) e.Args.Arg0 = v.AsInt(); });
        AddField(actorCls, "special2", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Args.Arg1 ?? 0),
            (_, self, v) => { if (GetEntity(self) is Entity e) e.Args.Arg1 = v.AsInt(); });

        // Inventory & Weapon fields + methods
        AddField(invCls, "pickupMsg", ZScriptType.String, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromString(GetEntity(self)?.Definition.Properties.Inventory.PickupMessage ?? string.Empty),
            (_, _, _) => { });
        AddMethod(invCls, "BecomeItem", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(invCls, "CanPickup", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); });
        AddMethod(invCls, "GetSpeedFactor", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(1.0); });
        AddMethod(invCls, "OwnerDied", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);

        AddField(weaponCls, "bMELEEWEAPON", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && e.Flags.WeaponMeleeWeapon()),
            (_, self, v) => { if (GetEntity(self) is Entity e) { if (v.AsBool()) e.Flags.SetWeaponMeleeWeapon(); else e.Flags.ClearWeaponMeleeWeapon(); } });
        AddMethod(weaponCls, "AddAmmo", ZScriptType.ForClass(ammoCls), ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 3) return;
                var owner = GetEntity(args[0].RefVal as ZScriptObject);
                string ammoName = args[1].RefVal is ZScriptClass ac ? ac.Name : ReadStringOrName(vm, args[1]);
                int amount = args[2].AsInt();
                if (owner is Player p && !string.IsNullOrEmpty(ammoName) && amount > 0)
                {
                    var def = rt.World.EntityManager.DefinitionComposer.GetByName(ammoName);
                    if (def != null)
                        p.Inventory.Add(def, amount);
                }
            });
        AddMethod(weaponCls, "GetReadyState", ZScriptType.State, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                if (e != null && e.Definition.States.Labels.TryGetValue("Ready", out int idx) && (uint)idx < (uint)WorldStatic.Frames.Count)
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[idx]);
                else
                    res[0] = ZScriptValue.Null;
            });

        // Actor methods
        AddMethod(actorCls, "A_AttachLight", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 4) return;
                string lightId = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(lightId)) return;
                int rawType = args[1].AsInt();
                var lightType = (uint)rawType <= 4u
                    ? (Helion.Resources.Definitions.Zdoom.DynamicLightType)rawType
                    : Helion.Resources.Definitions.Zdoom.DynamicLightType.Point;
                uint argb = args[2].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[2].AsString())
                    : unchecked((uint)args[2].AsInt());
                Vec3F color = new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f);
                float radius1 = MathF.Max(0f, (float)args[3].AsDouble());
                float radius2 = args.Length > 4 ? MathF.Max(0f, (float)args[4].AsDouble()) : 0f;
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                Vec3F ofs = Vec3F.Zero;
                if (args.Length > 6 && args[6].RefVal is ZScriptVec3 v3)
                    ofs = new Vec3F((float)v3.X, (float)v3.Y, (float)v3.Z);
                float param = args.Length > 7 ? (float)args[7].AsDouble() : 1f;
                e.AttachDynamicLight(new Entity.AttachedDynamicLight
                {
                    Id = lightId,
                    Type = lightType,
                    Color = color,
                    Size = radius1,
                    SecondarySize = radius2 > 0f ? radius2 : radius1,
                    Interval = param > 0.01f ? param : 1f,
                    Chance = Math.Clamp(param, 0f, 1f),
                    Offset = ofs,
                    Subtractive = (flags & 1) != 0,
                    DontLightSelf = (flags & 4) != 0,
                    IsWorldOffset = true,
                    SpawnTick = e.World.Gametick
                });
            });
        AddMethod(actorCls, "A_CallSpecial", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "A_SetFriendly", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    if (args[0].AsBool()) e.Flags.SetFriendly();
                    else e.Flags.ClearFriendly();
                }
            });

        AddMethod(actorCls, "OverlayID", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(1); }); // PSP_WEAPON

        AddMethod(actorCls, "Distance2DSquared", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double dx = a.Position.X - b.Position.X, dy = a.Position.Y - b.Position.Y;
                    res[0] = ZScriptValue.FromFloat(dx * dx + dy * dy);
                }
                else res[0] = ZScriptValue.FromFloat(0.0);
            });
        AddMethod(actorCls, "Distance3DSquared", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double dx = a.Position.X - b.Position.X, dy = a.Position.Y - b.Position.Y, dz = a.Position.Z - b.Position.Z;
                    res[0] = ZScriptValue.FromFloat(dx * dx + dy * dy + dz * dz);
                }
                else res[0] = ZScriptValue.FromFloat(0.0);
            });
        AddMethod(actorCls, "DistanceBySpeed", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length >= 2 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double speed = Math.Max(0.001, args[1].AsDouble());
                    double dx = a.Position.X - b.Position.X, dy = a.Position.Y - b.Position.Y;
                    res[0] = ZScriptValue.FromFloat(Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy) / speed));
                }
                else res[0] = ZScriptValue.FromFloat(1.0);
            });

        AddMethod(actorCls, "Vec2Angle", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                double len = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double angRad = (args.Length > 1 ? args[1].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                var e = GetEntity(self);
                double ox = e != null ? e.Position.X : 0.0;
                double oy = e != null ? e.Position.Y : 0.0;
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(ox + Math.Cos(angRad) * len, oy + Math.Sin(angRad) * len));
            });
        AddMethod(actorCls, "Vec2OffsetZ", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double x = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double y = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double z = args.Length > 2 ? args[2].AsDouble() : (e?.Position.Z ?? 0.0);
                res[0] = ZScriptValue.FromRef(new ZScriptVec3((e?.Position.X ?? 0.0) + x, (e?.Position.Y ?? 0.0) + y, z));
            });
        AddMethod(actorCls, "PosRelative", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromRef(e != null ? ZScriptVec3.FromVec3D(e.Position) : new ZScriptVec3());
            });

        AddMethod(actorCls, "GetTag", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var def = ResolveActorEntityDef(vm, self);
                string defStr = args.Length > 0 ? args[0].AsString() : string.Empty;
                string tag = def?.Properties.Tag ?? string.Empty;
                if (string.IsNullOrEmpty(tag))
                    tag = !string.IsNullOrEmpty(defStr) ? defStr : (def?.Name ?? self?.Class.Name ?? string.Empty);
                if (tag.StartsWith('$') && GetRuntime(vm) is { } rt)
                    tag = rt.World.ArchiveCollection.Definitions.Language.GetMessage(tag);
                res[0] = ZScriptValue.FromString(tag);
            });
        AddMethod(actorCls, "SetTag", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.Definition.Properties.Tag = args[0].AsString();
            });
        AddMethod(actorCls, "GetCharacterName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromString(e?.Definition.Properties.Tag ?? e?.Definition.Name ?? self?.Class.Name ?? string.Empty);
            });
        AddMethod(actorCls, "DisplayNameTag", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None, NoOpNative);

        AddMethod(actorCls, "IsFriend", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    bool aGood = a.PlayerObj != null || a.Flags.Friendly();
                    bool bGood = b.PlayerObj != null || b.Flags.Friendly();
                    res[0] = ZScriptValue.FromBool(aGood && bGood);
                }
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "IsVisible", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromBool(a.World.CheckLineOfSight(a, b));
                else
                    res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "CheckRange", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    double range = args[0].AsDouble();
                    bool twoD = args.Length > 1 && args[1].AsBool();
                    var p = e.World.Player;
                    if (p == null) { res[0] = ZScriptValue.FromBool(true); return; }
                    double dx = e.Position.X - p.Position.X, dy = e.Position.Y - p.Position.Y;
                    double dz = twoD ? 0.0 : (e.Position.Z - p.Position.Z);
                    res[0] = ZScriptValue.FromBool((dx * dx + dy * dy + dz * dz) > range * range);
                }
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "CheckNoDelay", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); });
        AddMethod(actorCls, "ClearCounters", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    e.Flags.ClearCountKill();
                    e.Flags.ClearCountItem();
                }
            });
        AddMethod(actorCls, "ClearInterpolation", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; GetEntity(self)?.ResetInterpolation(); });
        AddMethod(actorCls, "CopyFriendliness", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    if (b.Flags.Friendly() || b.PlayerObj != null) a.Flags.SetFriendly();
                    else a.Flags.ClearFriendly();
                }
            });
        AddMethod(actorCls, "HandleSpawnFlags", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "GetPointer", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var e = GetEntity(self);
                if (rt == null || e == null) { res[0] = ZScriptValue.Null; return; }
                int ptr = args.Length > 0 ? args[0].AsInt() : 0;
                Entity? target = ResolveActorPointer(e, ptr);
                res[0] = target != null ? ZScriptValue.FromRef(rt.GetOrWrapEntity(target)) : ZScriptValue.Null;
            });
        AddMethod(actorCls, "AimTarget", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var e = GetEntity(self);
                var hit = e != null ? FindAimTarget(e, 2048.0) : null;
                res[0] = hit != null && rt != null ? ZScriptValue.FromRef(rt.GetOrWrapEntity(hit)) : ZScriptValue.Null;
            });
        AddMethod(actorCls, "AimLineAttack", ZScriptType.Double, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(GetEntity(self)?.PlayerObj?.PitchRadians * -ZScriptMath.RadToDeg ?? 0.0);
            });
        AddMultiReturnMethod(actorCls, "LineAttack",
            [ZScriptType.ForClass(actorCls), ZScriptType.Int],
            ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 2;
                res[0] = ZScriptValue.Null;
                res[1] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 6) return;
                double angRad = args[0].AsDouble() * ZScriptMath.DegToRad;
                double dist = Math.Max(0.0, args[1].AsDouble());
                double pitchRad = -args[2].AsDouble() * ZScriptMath.DegToRad;
                int damage = args[3].AsInt();
                string puffName = args[5].RefVal is ZScriptClass pc ? pc.Name : ReadStringOrName(vm, args[5]);
                int flags = args.Length > 6 ? args[6].AsInt() : 0;
                double ofsZ = args.Length > 8 ? args[8].AsDouble() : 0.0;
                Vec3D start = e.Position + new Vec3D(0, 0, (e.PlayerObj != null ? e.PlayerObj.ViewZ : e.Height * 0.5) + ofsZ);
                Vec3D dir = Vec3D.UnitSphere(angRad, pitchRad);
                var hit = ExecuteWorldTrace(e.World, e, start, dir, dist, 0);
                if (hit.HitType != 0)
                {
                    if (hit.HitActor != null && damage > 0 && (flags & 16) == 0)
                    {
                        e.World.DamageEntity(hit.HitActor, e, damage, DamageType.Normal, Thrust.HorizontalAndVertical);
                        res[1] = ZScriptValue.FromInt(damage);
                    }
                    if (!string.IsNullOrEmpty(puffName))
                    {
                        var puff = e.World.EntityManager.Create(puffName, hit.HitPos);
                        if (puff != null)
                            res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(puff));
                    }
                }
            });

        AddMethod(actorCls, "GetAmmoCapacity", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string ammoName = args[0].RefVal is ZScriptClass ac ? ac.Name : ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByName(ammoName);
                if (def == null) return;
                var e = GetEntity(self);
                int max = def.Properties.Inventory.MaxAmount;
                if (e is Player p && p.Inventory.HasItemOfClass("Backpack"))
                    max = Math.Max(max, def.Properties.Ammo.BackpackMaxAmount);
                res[0] = ZScriptValue.FromInt(max);
            });
        AddMethod(actorCls, "GetMaxHealth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                int maxHp = e != null ? (e.Definition.Properties.Health > 0 ? e.Definition.Properties.Health : 100) : 100;
                res[0] = ZScriptValue.FromInt(maxHp);
            });
        AddMethod(actorCls, "GetCrouchFactor", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double factor = e is Player p && p.Definition.Properties.Height > 0
                    ? Math.Clamp(p.Height / p.Definition.Properties.Height, 0.5, 1.0)
                    : 1.0;
                res[0] = ZScriptValue.FromFloat(factor);
            });
        AddMethod(actorCls, "GetCameraHeight", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromFloat(e is Player p ? p.ViewZ : (e?.Height * 0.5 ?? 41.0));
            });
        AddMethod(actorCls, "GetDeathHeight", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromFloat(e?.Definition.Properties.DeathHeight ?? 14.0);
            });
        AddMethod(actorCls, "GetGravity", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.Gravity ?? 1.0);
            });
        AddMethod(actorCls, "GetBobOffset", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(0.0); });
        AddMethod(actorCls, "GetZAt", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                if (e == null) { res[0] = ZScriptValue.FromFloat(0.0); return; }
                double px = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double py = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double angDeg = args.Length > 2 ? args[2].AsDouble() : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                bool absPos = (flags & 1) != 0; // GZF_ABSOLUTEPOS
                bool ceiling = (flags & 2) != 0; // GZF_CEILING
                double wx, wy;
                if (absPos)
                {
                    wx = px;
                    wy = py;
                }
                else
                {
                    double angRad = e.AngleRadians + angDeg * ZScriptMath.DegToRad;
                    double c = Math.Cos(angRad), s = Math.Sin(angRad);
                    wx = e.Position.X + px * c - py * s;
                    wy = e.Position.Y + px * s + py * c;
                }
                var sec = e.World.ToSubsector(wx, wy).Sector;
                res[0] = ZScriptValue.FromFloat(ceiling ? sec.Ceiling.Z : sec.Floor.Z);
            },
            ("px", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("py", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("pick_pointer", ZScriptType.Int, ZScriptValue.FromInt(0)));
        AddMethod(actorCls, "GetDropItems", ZScriptType.ForClass(dropItemCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.Null; });
        AddMethod(actorCls, "GetFloorTerrain", ZScriptType.ForClass(terrainDefCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var inst = terrainDefCls.CreateInstance(0);
                var e = GetEntity(self);
                if (e != null)
                {
                    var flatTex = e.World.ArchiveCollection.TextureManager.GetTexture(e.Sector.Floor.TextureHandle);
                    if (e.World.ArchiveCollection.Definitions.Terrain.TryGetTerrainForFlat(flatTex.Name, out var terrainDef))
                    {
                        SetStructField(inst, "TerrainName", ZScriptValue.FromInt(vm.Program.Names.Intern(terrainDef.Name)));
                        SetStructField(inst, "IsLiquid", ZScriptValue.FromBool(terrainDef.Liquid));
                        SetStructField(inst, "FootClip", ZScriptValue.FromFloat(terrainDef.FootClip));
                        SetStructField(inst, "Friction", ZScriptValue.FromFloat(terrainDef.Friction));
                    }
                }
                res[0] = ZScriptValue.FromRef(inst);
            });

        AddMethod(actorCls, "ApplyDamageFactor", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(args.Length > 1 ? args[1].AsInt() : 0); });
        AddMethod(actorCls, "GetModifiedDamage", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(args.Length > 1 ? args[1].AsInt() : 0); });
        AddMethod(actorCls, "GetRadiusDamage", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity src && args.Length >= 3 && GetEntity(args[0].RefVal as ZScriptObject) is Entity thing)
                {
                    int dmg = args[1].AsInt();
                    double dist = Math.Max(1.0, args[2].AsDouble());
                    double d = src.Position.Distance(thing.Position);
                    res[0] = ZScriptValue.FromInt(Math.Max(0, (int)Math.Round(dmg * (1.0 - Math.Min(1.0, d / dist)))));
                }
                else res[0] = ZScriptValue.Zero;
            });

        AddMethod(actorCls, "BounceActor", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "BouncePlane", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "BounceWall", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "PlayBounceSound", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "ReflectOffActor", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "CheckLOF", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(GetEntity(self) is Entity e && e.Target() is Entity t && e.World.CheckLineOfSight(e, t));
            });
        AddMethod(actorCls, "CheckMove", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is ZScriptVec2 xy)
                    res[0] = ZScriptValue.FromBool(e.World.PhysicsManager.TryMoveXY(e, xy.X, xy.Y).Success);
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "TryMove", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is ZScriptVec2 xy)
                    res[0] = ZScriptValue.FromBool(e.World.PhysicsManager.TryMoveXY(e, xy.X, xy.Y).Success);
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "CheckPortalTransition", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "DropInventory", ZScriptType.ForClass(invCls), ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is Player p && args.Length > 0 && args[0].RefVal is ZScriptObject itemObj)
                {
                    int amt = args.Length > 1 && args[1].AsInt() > 0 ? args[1].AsInt() : 1;
                    p.Inventory.Remove(itemObj.Class.Name, amt);
                }
            });
        AddMethod(actorCls, "Effect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "FindFloorCeiling", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "HitFloor", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "IsZeroDamage", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool((GetEntity(self)?.Definition.Properties.Damage.Value ?? 0) == 0); });
        AddMethod(actorCls, "LookForPlayers", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && e.World.Player is Player p && !p.IsDead() && e.World.CheckLineOfSight(e, p))
                {
                    e.SetTarget(p);
                    res[0] = ZScriptValue.FromBool(true);
                }
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "SetCamera", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "SpawnPuff", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 2 || args[1].RefVal is not ZScriptVec3 pos) return;
                string puffName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                if (!string.IsNullOrEmpty(puffName))
                {
                    var puff = rt.World.EntityManager.Create(puffName, pos.ToVec3D());
                    if (puff != null) res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(puff));
                }
            });
        AddMethod(actorCls, "TraceBleed", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.Flags.NoBlood() || GetRuntime(vm)?.World is not WorldBase wb) return;
                int damage = args.Length > 0 ? args[0].AsInt() : 10;
                Entity? missile = args.Length > 1 ? GetEntity(args[1].RefVal as ZScriptObject) : null;
                double angle = missile != null
                    ? (missile.Velocity.XY.LengthSquared() > 0.01 ? Math.Atan2(missile.Velocity.Y, missile.Velocity.X) : missile.AngleRadians)
                    : e.AngleRadians + Math.PI;
                string decal = damage >= 25 ? "BloodSmear" : "BloodSplat";
                wb.Decals.SprayDecal(wb, e, decal, 172.0, Vec3D.Zero, angleRadians: angle, pitchRadians: 0.0);
            }, ("damage", ZScriptType.Int, ZScriptValue.FromInt(10)), ("missile", ZScriptType.ForClass(actorCls), ZScriptValue.Null));
        AddMethod(actorCls, "TraceBleedAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.Flags.NoBlood() || GetRuntime(vm)?.World is not WorldBase wb) return;
                int damage = args.Length > 0 ? args[0].AsInt() : 10;
                double angleRad = (args.Length > 1 ? args[1].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                double pitchRad = -(args.Length > 2 ? args[2].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                string decal = damage >= 25 ? "BloodSmear" : "BloodSplat";
                wb.Decals.SprayDecal(wb, e, decal, 172.0, Vec3D.Zero, angleRadians: angleRad, pitchRadians: pitchRad);
            }, ("damage", ZScriptType.Int, ZScriptValue.FromInt(10)), ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(actorCls, "TriggerPainChance", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && !e.IsDead() && e.Definition.PainState.HasValue)
                    e.FrameState.SetFrameIndex(e, e.Definition.PainState.Value);
            });
        AddMethod(actorCls, "UpdateWaterLevel", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "UseInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
    }
}
