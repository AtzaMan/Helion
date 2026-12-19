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
    private static void RegisterPlayerBindings(ZScriptClass playerInfoCls, ZScriptClass userCmdCls, ZScriptClass pSpriteCls, ZScriptClass actorCls, ZScriptClass weaponCls, ZScriptClass playerPawnCls)
    {
        // PlayerPawn properties
        AddField(playerPawnCls, "JumpZ", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Player p ? (p.ScriptJumpZ ?? p.Definition.Properties.Player.JumpZ) : 8.0),
            (_, self, val) => { if (GetEntity(self) is Player p) p.ScriptJumpZ = val.AsDouble(); });
        AddField(playerPawnCls, "AttackZOffset", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.Player.AttackZOffset ?? 8.0), readOnly: true);

        // UserCmd bindings
        AddField(userCmdCls, "buttons", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is not Player p) return ZScriptValue.Zero;
                int btns = p.ScriptButtons | p.ScriptUserButtons | p.PendingScriptUserButtons;
                if (p.TickCommand.Has(TickCommands.Attack)) btns |= 1;
                if (p.TickCommand.Has(TickCommands.Use)) btns |= 2;
                if (p.TickCommand.Has(TickCommands.Jump)) btns |= 4;
                if (p.TickCommand.Has(TickCommands.Crouch)) btns |= 8;
                if (p.TickCommand.Has(TickCommands.AltAttack)) btns |= 32;
                if (p.TickCommand.Has(TickCommands.Speed)) btns |= 256;
                if (p.TickCommand.Has(TickCommands.Strafe)) btns |= 512;
                if (p.TickCommand.Has(TickCommands.Right) || p.TickCommand.SideMoveSpeed > 0) btns |= 1024;
                if (p.TickCommand.Has(TickCommands.Left) || p.TickCommand.SideMoveSpeed < 0) btns |= 2048;
                if (p.TickCommand.Has(TickCommands.Backward) || p.TickCommand.ForwardMoveSpeed < 0) btns |= 4096;
                if (p.TickCommand.Has(TickCommands.Forward) || p.TickCommand.ForwardMoveSpeed > 0) btns |= 8192;
                if (p.TickCommand.Has(TickCommands.TurnRight)) btns |= 16384;
                if (p.TickCommand.Has(TickCommands.TurnLeft)) btns |= 32768;
                if (p.TickCommand.Has(TickCommands.LookUp)) btns |= 65536;
                if (p.TickCommand.Has(TickCommands.LookDown)) btns |= 131072;
                if (p.TickCommand.Has(TickCommands.User1)) btns |= 0x200000;
                if (p.TickCommand.Has(TickCommands.User2)) btns |= 0x400000;
                if (p.TickCommand.Has(TickCommands.User3)) btns |= 0x800000;
                if (p.TickCommand.Has(TickCommands.User4)) btns |= 0x1000000;
                return ZScriptValue.FromInt(btns);
            },
            (_, self, val) => { if (self?.NativeHost is Player p) p.ScriptUserButtons = val.AsInt(); });
        AddField(userCmdCls, "yaw", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (int)Math.Clamp(p.ScriptLastYawInput * (32768.0 / Math.PI), -32767, 32767) : 0));
        AddField(userCmdCls, "pitch", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (int)Math.Clamp(p.ScriptLastPitchInput * (32768.0 / Math.PI), -32767, 32767) : 0));
        AddField(userCmdCls, "roll", ZScriptType.Int, ZScriptScope.Play, (_, _) => ZScriptValue.Zero);
        AddField(userCmdCls, "forwardmove", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (p.ScriptForwardMove != 0 ? p.ScriptForwardMove : (int)(p.TickCommand.ForwardMoveSpeed * 12800.0)) : 0));
        AddField(userCmdCls, "sidemove", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (p.ScriptSideMove != 0 ? p.ScriptSideMove : (int)(p.TickCommand.SideMoveSpeed * 10240.0)) : 0));
        AddField(userCmdCls, "upmove", ZScriptType.Int, ZScriptScope.Play, (_, _) => ZScriptValue.Zero);

        // PlayerInfo bindings
        AddField(playerInfoCls, "mo", ZScriptType.ForClass(playerPawnCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Entity p ? GetRuntime(vm)?.GetOrWrapEntity(p) : null), readOnly: true);
        AddField(playerInfoCls, "camera", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Entity p ? GetRuntime(vm)?.GetOrWrapEntity(p) : null),
            (_, _, _) => { });
        AddField(playerInfoCls, "cmd", ZScriptType.ForClass(userCmdCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapUserCmd(p) : null), readOnly: true);
        AddField(playerInfoCls, "original_cmd", ZScriptType.ForClass(userCmdCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapUserCmd(p) : null), readOnly: true);
        AddField(playerInfoCls, "oldbuttons", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PrevScriptButtons : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PrevScriptButtons = val.AsInt(); });
        AddField(playerInfoCls, "original_oldbuttons", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PrevScriptButtons : 0), readOnly: true);
        AddField(playerInfoCls, "minpitch", ZScriptType.Double, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromFloat(-90.0), (_, _, _) => { });
        AddField(playerInfoCls, "maxpitch", ZScriptType.Double, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromFloat(90.0), (_, _, _) => { });
        AddField(playerInfoCls, "health", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Entity p ? p.Health : 0),
            (_, self, val) => { if (self?.NativeHost is Entity p) p.Health = val.AsInt(); });
        AddField(playerInfoCls, "killcount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PlayerStats.MonsterKillCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PlayerStats.MonsterKillCount = val.AsInt(); });
        AddField(playerInfoCls, "itemcount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PlayerStats.ItemCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PlayerStats.ItemCount = val.AsInt(); });
        AddField(playerInfoCls, "secretcount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PlayerStats.SecretCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PlayerStats.SecretCount = val.AsInt(); });
        AddField(playerInfoCls, "damagecount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.DamageCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.DamageCount = Math.Max(0, val.AsInt()); });
        AddField(playerInfoCls, "bonuscount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.BonusCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.BonusCount = Math.Max(0, val.AsInt()); });
        AddField(playerInfoCls, "poisoncount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.ScriptPoisonCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ScriptPoisonCount = Math.Max(0, val.AsInt()); });
        AddField(playerInfoCls, "extralight", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.ExtraLight : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ExtraLight = val.AsInt(); });
        AddField(playerInfoCls, "fixedcolormap", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p && p.Inventory.IsPowerupActive(PowerupType.Invulnerable) ? 1 : 0), readOnly: true);
        AddField(playerInfoCls, "viewz", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Entity p ? p.Position.Z + p.ViewZ : 0));
        AddField(playerInfoCls, "viewheight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Player p ? p.ViewHeight : 41.0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ViewHeight = val.AsDouble(); });
        AddField(playerInfoCls, "crouchfactor", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Player p
                ? Math.Clamp(p.ViewHeight / Math.Max(1.0, p.Definition.Properties.Player.ViewHeight), 0.5, 1.0)
                : 1.0),
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p)
                {
                    double baseVh = Math.Max(1.0, p.Definition.Properties.Player.ViewHeight);
                    p.ViewHeight = Math.Clamp(val.AsDouble(), 0.25, 2.0) * baseVh;
                }
            });
        AddField(playerInfoCls, "cheats", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.ScriptCheatsMask : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ScriptCheatsMask = val.AsInt(); });
        AddField(playerInfoCls, "ReadyWeapon", ZScriptType.ForClass(weaponCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p && p.Weapon != null ? GetRuntime(vm)?.WrapWeapon(p.Weapon) : null),
            (_, self, val) =>
            {
                if (self?.NativeHost is not Player p)
                    return;
                if (val.RefVal is ZScriptObject wo && wo.NativeHost is Weapon w)
                {
                    p.Weapon = w;
                    p.AnimationWeapon = w;
                    p.PendingWeapon = null;
                    w.ReadyState = false;
                    w.IsAltFire = false;
                    var slot = p.Inventory.Weapons.GetWeaponSlot(w.Definition);
                    if (slot.Slot >= 0)
                    {
                        p.WeaponSlot = slot.Slot;
                        p.WeaponSubSlot = slot.SubSlot;
                    }
                }
                else if (val.RefVal == null)
                {
                    p.Weapon = null;
                    p.AnimationWeapon = null;
                }
            });
        AddField(playerInfoCls, "PendingWeapon", ZScriptType.ForClass(weaponCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p && p.PendingWeapon != null ? GetRuntime(vm)?.WrapWeapon(p.PendingWeapon) : null),
            (_, self, val) =>
            {
                if (self?.NativeHost is not Player p)
                    return;
                if (val.RefVal is ZScriptObject wo && wo.NativeHost is Weapon w)
                {
                    if (p.Weapon == null || p.Weapon.ReadyState)
                    {
                        if (!p.ChangeWeapon(w))
                            p.PendingWeapon = w;
                    }
                    else
                    {
                        p.PendingWeapon = w;
                    }
                }
                else if (val.RefVal == null)
                {
                    p.PendingWeapon = null;
                }
            });
        AddField(playerInfoCls, "psprites", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapPSprite(p, 1) : null), readOnly: true);
        AddField(playerInfoCls, "WeaponState", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (p.AnimationWeapon?.WeaponStateFlags ?? p.Weapon?.WeaponStateFlags ?? 0) : 0),
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p && (p.AnimationWeapon ?? p.Weapon) is Weapon w)
                {
                    int mask = val.AsInt();
                    w.ReadyState = (mask & 1) != 0;
                    w.ReadyToFire = (mask & 4) != 0;
                    w.ReadyToAltFire = (mask & 8) != 0;
                }
            });

        AddMethod(playerInfoCls, "GetPSprite", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                int layer = args.Length > 0 ? args[0].AsInt() : 1;
                res[0] = ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapPSprite(p, layer) : null);
            }, ("id", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(playerInfoCls, "SetPsprite", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not Player p || args.Length < 2) return;
                int layer = args[0].AsInt();
                SetPSpriteState(p, layer, args[1].RefVal as EntityFrame);
            }, ("id", ZScriptType.Int, null), ("st", ZScriptType.State, null), ("pending", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "GetPlayerInput", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Zero;
                if (GetEntity(self) is not Player p || args.Length == 0) return;
                int inputNum = args[0].AsInt();
                if (inputNum is 12 or 14) // MODINPUT_YAW / INPUT_YAW
                {
                    int yawUnits = (int)Math.Clamp(p.ScriptLastYawInput * (32768.0 / Math.PI), -32767, 32767);
                    res[0] = ZScriptValue.FromInt(yawUnits);
                }
                else if (inputNum is 13 or 15) // MODINPUT_PITCH / INPUT_PITCH
                {
                    int pitchUnits = (int)Math.Clamp((p.TickCommand.MousePitch + p.TickCommand.PitchTurn) * (32768.0 / Math.PI), -32767, 32767);
                    res[0] = ZScriptValue.FromInt(pitchUnits);
                }
                else if (inputNum is 0 or 2) // MODINPUT_BUTTONS / INPUT_BUTTONS
                {
                    int btns = p.ScriptButtons | p.ScriptUserButtons | p.PendingScriptUserButtons;
                    if (p.TickCommand.Has(TickCommands.Attack)) btns |= 1;
                    if (p.TickCommand.Has(TickCommands.Use)) btns |= 2;
                    if (p.TickCommand.Has(TickCommands.Jump)) btns |= 4;
                    if (p.TickCommand.Has(TickCommands.Crouch)) btns |= 8;
                    if (p.TickCommand.Has(TickCommands.AltAttack)) btns |= 32;
                    res[0] = ZScriptValue.FromInt(btns);
                }
                else if (inputNum is 1 or 3) // MODINPUT_OLDBUTTONS / INPUT_OLDBUTTONS
                {
                    res[0] = ZScriptValue.FromInt(p.PrevScriptButtons);
                }
            }, ("inputnum", ZScriptType.Int, null));

        // Multi-layer PSprite bindings synced with Player.WeaponOffset (layer 1) and Weapon.OverlayMeta (overlay layers)
        static (Player? Plr, int Layer) GetPSpriteHost(ZScriptObject? self) => self?.NativeHost switch
        {
            ZScriptPSpriteHost h => (h.Player, h.Layer),
            Player p => (p, 1),
            _ => (null, 1)
        };

        AddField(pSpriteCls, "id", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetPSpriteHost(self).Layer), readOnly: true);

        AddField(pSpriteCls, "x", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(0.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.WeaponOffset.X);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.Offset.X : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                if (layer == 1) p.WeaponOffset.X = val.AsDouble();
                else (p.AnimationWeapon ?? p.Weapon)?.SetOverlayOffset(layer, val.AsDouble(), 0, flags: 2);
            });

        AddField(pSpriteCls, "y", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(32.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.WeaponOffset.Y);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.Offset.Y : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                if (layer == 1) p.WeaponOffset.Y = val.AsDouble();
                else (p.AnimationWeapon ?? p.Weapon)?.SetOverlayOffset(layer, 0, val.AsDouble(), flags: 1);
            });

        AddField(pSpriteCls, "oldx", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(0.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.PrevWeaponOffset.X);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.PrevOffset.X : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                (p.AnimationWeapon ?? p.Weapon)?.SetOverlayPrevOffset(layer, val.AsDouble(), null);
            });
        AddField(pSpriteCls, "oldy", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(32.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.PrevWeaponOffset.Y);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.PrevOffset.Y : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                (p.AnimationWeapon ?? p.Weapon)?.SetOverlayPrevOffset(layer, null, val.AsDouble());
            });

        AddField(pSpriteCls, "scale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromRef(ZScriptVec2.FromVec2D(m.Scale));
                return ZScriptValue.FromRef(new ZScriptVec2(1, 1));
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null && val.RefVal is ZScriptVec2 v)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayScale(layer, v.X, v.Y);
            });

        AddField(pSpriteCls, "pivot", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromRef(ZScriptVec2.FromVec2D(m.Pivot));
                return ZScriptValue.FromRef(new ZScriptVec2(0, 0));
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null && val.RefVal is ZScriptVec2 v)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayPivot(layer, v.X, v.Y);
            });

        AddField(pSpriteCls, "rotation", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.Rotation : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayRotate(layer, val.AsDouble());
            });

        AddField(pSpriteCls, "alpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromFloat(m.Alpha);
                return ZScriptValue.FromFloat(1.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayAlpha(layer, (float)val.AsDouble());
            });

        AddField(pSpriteCls, "bFlip", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromBool(false);
                if (layer == 1) return ZScriptValue.FromBool(p.WeaponFlipX);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromBool(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) && (m.Flags & Weapon.PsprFlagFlip) != 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                bool flip = val.AsBool();
                if (layer == 1) p.WeaponFlipX = flip;
                (p.AnimationWeapon ?? p.Weapon)?.SetOverlayFlags(layer, Weapon.PsprFlagFlip, flip);
            });

        AddField(pSpriteCls, "bAddWeapon", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromBool((m.Flags & Weapon.PsprFlagAddWeapon) != 0);
                return ZScriptValue.FromBool(layer != 1);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlayFlags(layer, Weapon.PsprFlagAddWeapon, val.AsBool());
            });

        AddField(pSpriteCls, "bAddBob", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromBool((m.Flags & Weapon.PsprFlagAddBob) != 0);
                return ZScriptValue.FromBool(true);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlayFlags(layer, Weapon.PsprFlagAddBob, val.AsBool());
            });

        AddField(pSpriteCls, "CurState", ZScriptType.State, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromRef(fs?.Frame);
            }, readOnly: true);

        AddField(pSpriteCls, "tics", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromInt(fs?.CurrentTick ?? 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w == null) return;
                if (layer == 1) w.FrameState.CurrentTick = val.AsInt();
                else if (layer == 1000) w.FlashState.CurrentTick = val.AsInt();
                else if (w.Overlays != null && w.Overlays.TryGetValue(layer, out var ov))
                {
                    ov.CurrentTick = val.AsInt();
                    w.Overlays[layer] = ov;
                }
            });

        AddField(pSpriteCls, "frame", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) && m.FrameOverride >= 0)
                    return ZScriptValue.FromInt(m.FrameOverride);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromInt(fs?.Frame.Frame ?? 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlayFrame(layer, val.AsInt());
            });

        AddField(pSpriteCls, "sprite", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) && m.SpriteIndexOverride >= 0)
                    return ZScriptValue.FromInt(m.SpriteIndexOverride);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromInt(fs?.Frame.SpriteIndex ?? 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlaySprite(layer, val.AsInt());
            });

        AddMethod(pSpriteCls, "SetState", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                var (p, layer) = GetPSpriteHost(self);
                if (p != null && args.Length > 0)
                    SetPSpriteState(p, layer, args[0].RefVal as EntityFrame);
            }, ("st", ZScriptType.State, null), ("pending", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(pSpriteCls, "ResetInterpolation", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                if (layer == 1)
                    p.PrevWeaponOffset = p.WeaponOffset;
                else
                    (p.AnimationWeapon ?? p.Weapon)?.ResetOverlayInterpolation(layer);
            });

        AddField(pSpriteCls, "Next", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var rt = GetRuntime(vm);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (p == null || rt == null || w == null)
                    return ZScriptValue.Null;

                // Walk active PSprite layers in deterministic ascending order:
                // layer 1 -> layer 1000 (if active) -> sorted active Overlays keys -> null
                bool flashActive = !w.FlashState.Frame.IsNullFrame && w.FlashState.Frame.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop;
                if (layer == 1)
                {
                    if (flashActive)
                        return ZScriptValue.FromRef(rt.WrapPSprite(p, 1000));
                    int? firstOv = FindNextOverlayLayer(w, int.MinValue);
                    return firstOv.HasValue ? ZScriptValue.FromRef(rt.WrapPSprite(p, firstOv.Value)) : ZScriptValue.Null;
                }
                if (layer == 1000)
                {
                    int? firstOv = FindNextOverlayLayer(w, int.MinValue);
                    return firstOv.HasValue ? ZScriptValue.FromRef(rt.WrapPSprite(p, firstOv.Value)) : ZScriptValue.Null;
                }
                int? nextOv = FindNextOverlayLayer(w, layer);
                return nextOv.HasValue ? ZScriptValue.FromRef(rt.WrapPSprite(p, nextOv.Value)) : ZScriptValue.Null;
            }, readOnly: true);

        AddMethod(pSpriteCls, "Destroy", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w == null) return;
                if (layer == 1000)
                {
                    w.FlashState.SetState(p!, w.Definition, "NULL", warn: false);
                }
                else if (layer != 1)
                {
                    w.Overlays?.Remove(layer);
                    w.OverlayMeta?.Remove(layer);
                }
            });

        _ = actorCls;
    }

    private static int? FindNextOverlayLayer(Weapon w, int afterLayer)
    {
        if (w.Overlays == null || w.Overlays.Count == 0)
            return null;
        int? best = null;
        foreach (var (layerId, ov) in w.Overlays)
        {
            if (layerId == 1 || layerId == 1000 || layerId <= afterLayer)
                continue;
            if (ov.Frame.IsNullFrame || ov.Frame.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop)
                continue;
            if (!best.HasValue || layerId < best.Value)
                best = layerId;
        }
        return best;
    }

    private static FrameState? GetPSpriteFrameState(Player? p, int layer)
    {
        var w = p?.AnimationWeapon ?? p?.Weapon;
        if (w == null) return null;
        if (layer == 1) return w.FrameState;
        if (layer == 1000) return w.FlashState;
        return w.Overlays != null && w.Overlays.TryGetValue(layer, out var ov) ? ov : null;
    }

    private static void SetPSpriteState(Player p, int layer, EntityFrame? frame)
    {
        var w = p.AnimationWeapon ?? p.Weapon;
        if (w == null) return;
        if (frame == null)
        {
            if (layer != 1 && layer != 1000)
                w.Overlays?.Remove(layer);
            return;
        }
        if (layer == 1)
        {
            w.FrameState.SetState(p, frame);
        }
        else if (layer == 1000)
        {
            w.SetFlashState(frame);
        }
        else
        {
            w.Overlays ??= new Dictionary<int, FrameState>();
            var ov = w.Overlays.TryGetValue(layer, out var existing) ? existing : new FrameState(FrameStateOptions.PlayerSprite);
            ov.SetState(p, frame);
            w.Overlays[layer] = ov;
        }
    }

    private static void RegisterExtendedPlayerAndIteratorBindings(
        ZScriptClass playerInfoCls, ZScriptClass pSpriteCls, ZScriptClass levelCls,
        ZScriptClass actorCls, ZScriptClass actorIterCls, ZScriptClass thinkerIterCls, ZScriptClass texIdCls)
    {
        // PlayerInfo.FindPSprite & playerstate
        AddField(playerInfoCls, "playerstate", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p && p.IsDead() ? 1 : 0),
            (_, _, _) => { });

        AddMethod(playerInfoCls, "FindPSprite", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (self?.NativeHost is not Player p) return;
                int layer = args.Length > 0 ? args[0].AsInt() : 1;
                var fs = GetPSpriteFrameState(p, layer);
                if (fs.HasValue && !fs.Value.Frame.IsNullFrame)
                    res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.WrapPSprite(p, layer));
            }, ("id", ZScriptType.Int, ZScriptValue.FromInt(1)));

        // ThinkerIterator.Reinit & ActorIterator.Reinit
        AddMethod(thinkerIterCls, "Reinit", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.Reset();
            });

        AddMethod(actorIterCls, "Reinit", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.Reset();
            });

        // LevelLocals.CreateActorIterator & map info fields
        AddMethod(levelCls, "CreateActorIterator", ZScriptType.ForClass(actorIterCls), ZScriptScope.Data, ZScriptModifiers.None,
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
                res[0] = ZScriptValue.FromRef(actorIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list)));
            }, ("tid", ZScriptType.Int, ZScriptValue.Zero), ("type", ZScriptType.Null, ZScriptValue.FromString("Actor")));

        if (!levelCls.FieldsByName.ContainsKey("mapname"))
        {
            AddField(levelCls, "mapname", ZScriptType.String, ZScriptScope.Data,
                (vm, _) => ZScriptValue.FromString(GetRuntime(vm)?.World.MapInfo.MapName ?? string.Empty), readOnly: true);
        }
        if (!levelCls.FieldsByName.ContainsKey("SkyFlatNum"))
        {
            AddField(levelCls, "SkyFlatNum", ZScriptType.ForClass(texIdCls), ZScriptScope.Data,
                (vm, _) =>
                {
                    var rt = GetRuntime(vm);
                    int idx = rt != null ? rt.ResolveSkyFlatTextureHandle() : 0;
                    return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
                }, readOnly: true);
        }
    }


    private static void RegisterExtendedPlayerBindings2(
        ZScriptClass playerPawnCls, ZScriptClass playerInfoCls, ZScriptClass weaponSlotsCls)
    {
        // PlayerPawn fields & methods
        AddField(playerPawnCls, "FullHeight", ZScriptType.Double, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.Height ?? 56.0), readOnly: true);
        AddField(playerPawnCls, "ViewBob", ZScriptType.Double, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromFloat(1.0), (_, _, _) => { });
        AddMethod(playerPawnCls, "CheckFakeFloorTriggers", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(playerPawnCls, "CheckMoveUpDown", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(playerPawnCls, "PlayIdle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);

        // PlayerInfo fields & methods
        AddField(playerInfoCls, "weapons", ZScriptType.ForClass(weaponSlotsCls), ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(weaponSlotsCls.CreateInstance(0, self?.NativeHost)), readOnly: true);
        AddField(playerInfoCls, "vel", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? new ZScriptVec2(p.Velocity.X, p.Velocity.Y) : new ZScriptVec2()),
            (_, self, v) => { if (self?.NativeHost is Player p && v.RefVal is ZScriptVec2 v2) { p.Velocity.X = v2.X; p.Velocity.Y = v2.Y; } });
        AddMethod(playerInfoCls, "GetDisplayColor", ZScriptType.Color, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(unchecked((int)0xFF40C040)); });
        AddMethod(playerInfoCls, "GetMoveBob", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("movebob")?.FloatValue ?? 0.25); });
        AddMethod(playerInfoCls, "GetStillBob", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("stillbob")?.FloatValue ?? 0.0); });
        AddMethod(playerInfoCls, "GetWBobSpeed", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("wbobspeed")?.FloatValue ?? 1.0); });
        AddMethod(playerInfoCls, "GetSkin", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.Zero; });
        AddMethod(playerInfoCls, "GetTeam", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.Zero; });
        AddMethod(playerInfoCls, "GetUserName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString("Player"); });
        AddMethod(playerInfoCls, "IsTotallyFrozen", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is Player p && (p.IsFrozen() || (p.ScriptCheatsMask & 2048) != 0)); });
        AddMethod(playerInfoCls, "Resurrect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; if (self?.NativeHost is Player p && p.IsDead()) p.Health = Math.Max(100, p.Definition.Properties.Health); });
        AddField(playerInfoCls, "FOV", ZScriptType.Double, ZScriptScope.Data,
            (vm, self) =>
            {
                if (self?.NativeHost is Player p && p.ScriptFov > 0)
                    return ZScriptValue.FromFloat(p.ScriptFov);
                return ZScriptValue.FromFloat(GetRuntime(vm)?.World.Config.Render.FieldOfView.Value ?? 90.0);
            },
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p)
                {
                    double fov = val.AsDouble();
                    p.ScriptFov = fov > 0 ? Math.Clamp(fov, 5.0, 170.0) : 0.0;
                }
            });
        AddField(playerInfoCls, "DesiredFOV", ZScriptType.Double, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromFloat(GetRuntime(vm)?.World.Config.Render.FieldOfView.Value ?? 90.0),
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p)
                {
                    double fov = val.AsDouble();
                    p.ScriptFov = fov > 0 ? Math.Clamp(fov, 5.0, 170.0) : 0.0;
                }
            });
        AddMethod(playerInfoCls, "SetFOV", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not Player p) return;
                double fov = args.Length > 0 ? args[0].AsDouble() : 0.0;
                p.ScriptFov = fov > 0 ? Math.Clamp(fov, 5.0, 170.0) : 0.0;
            }, ("fov", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(playerInfoCls, "Uncrouch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not Player p) return;
                double standVh = p.Definition.Properties.Player.ViewHeight > 0 ? p.Definition.Properties.Player.ViewHeight : 41.0;
                p.ViewHeight = standVh;
                p.DeltaViewHeight = 0;
            });
    }
}
