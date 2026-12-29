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
    private static void RegisterInventoryBindings(ZScriptClass invCls, ZScriptClass ammoCls, ZScriptClass powerupCls, ZScriptClass actorCls)
    {
        AddField(invCls, "Owner", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) =>
            {
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                {
                    var owner = attached.Owner;
                    if (!owner.IsDisposed)
                        return ZScriptValue.FromRef(owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(owner));
                    return ZScriptValue.Null;
                }
                if (self?.NativeHost is Weapon w && !w.IsDetached && !w.Owner.IsDisposed)
                    return ZScriptValue.FromRef(w.Owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(w.Owner));
                if (self?.NativeHost is PowerupBase pb && !pb.Owner.IsDisposed)
                    return ZScriptValue.FromRef(pb.Owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(pb.Owner));
                if (self?.NativeHost is ZScriptPlayerAmmoProxy ammoProxy && !ammoProxy.Owner.IsDisposed)
                    return ZScriptValue.FromRef(ammoProxy.Owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(ammoProxy.Owner));
                if (self?.NativeHost is Entity ent && !ent.IsDisposed)
                {
                    var owner = ent.Owner();
                    return owner != null && !owner.IsDisposed
                        ? ZScriptValue.FromRef(owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(owner))
                        : ZScriptValue.Null;
                }
                return ZScriptValue.Null;
            }).FastKind = ZScriptNativeFieldFastKind.InventoryOwner;

        AddField(invCls, "bPickupGood", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(
                self?.NativeHost is Entity e ? e.ScriptPickupGood
                : self?.NativeHost is ZScriptAttachedInventory att && att.PickupGood),
            (_, self, val) =>
            {
                bool v = val.AsBool();
                if (self?.NativeHost is Entity e)
                    e.ScriptPickupGood = v;
                else if (self?.NativeHost is ZScriptAttachedInventory att)
                    att.PickupGood = v;
            });

        AddField(invCls, "Amount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is ZScriptPlayerAmmoProxy ammoProxy)
                    return ZScriptValue.FromInt(ammoProxy.Amount);
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    return ZScriptValue.FromInt(attached.Amount);
                if (self?.NativeHost is Weapon w)
                    return ZScriptValue.FromInt(w.IsDetached ? 0 : Math.Max(0, w.Amount));
                if (self?.NativeHost is IPowerup)
                    return ZScriptValue.FromInt(1);
                if (self?.NativeHost is Entity ent && ent.Definition != null)
                    return ZScriptValue.FromInt(ent.ScriptDropAmount > 0 ? ent.ScriptDropAmount : Math.Max(1, ent.Definition.Properties.Inventory.Amount));
                return ZScriptValue.Zero;
            },
            (_, self, val) =>
            {
                int v = Math.Max(0, val.AsInt());
                if (self?.NativeHost is ZScriptPlayerAmmoProxy ammoProxy)
                    ammoProxy.SetAmount(v);
                else if (self?.NativeHost is ZScriptAttachedInventory attached)
                    attached.Amount = v;
                else if (self?.NativeHost is Weapon w)
                    w.Amount = v;
                else if (self?.NativeHost is Entity ent)
                    ent.ScriptDropAmount = v;
            });

        AddField(invCls, "MaxAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is ZScriptPlayerAmmoProxy ammoProxy)
                    return ZScriptValue.FromInt(ammoProxy.MaxAmount);
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    return ZScriptValue.FromInt(attached.MaxAmount);
                if (self?.NativeHost is Weapon w)
                    return ZScriptValue.FromInt(Math.Max(1, w.Definition.Properties.Inventory.MaxAmount));
                if (self?.NativeHost is IPowerup)
                    return ZScriptValue.FromInt(1);
                if (self?.NativeHost is Entity ent && ent.Definition != null)
                    return ZScriptValue.FromInt(Math.Max(1, ent.Definition.Properties.Inventory.MaxAmount));
                return ZScriptValue.FromInt(1);
            },
            (_, self, val) =>
            {
                int v = Math.Max(1, val.AsInt());
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    attached.MaxAmount = v;
            });

        AddMethod(invCls, "DoEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(invCls, "AttachToOwner", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative, ("other", ZScriptType.ForClass(actorCls), null));
        AddMethod(invCls, "DetachFromOwner", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(invCls, "DepleteOrDestroy", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (self == null) return;
                if (self.NativeHost is ZScriptAttachedInventory attached)
                {
                    if (attached.KeepDepleted)
                    {
                        attached.Amount = 0;
                        return;
                    }
                    if (rt != null && !attached.Owner.IsDisposed)
                        rt.RemoveScriptInventory(attached.Owner, self);
                    else
                        self.IsDestroyed = true;
                }
                else if (rt != null && self.NativeHost is Entity owner)
                {
                    rt.RemoveScriptInventory(owner, self);
                }
                else
                {
                    self.IsDestroyed = true;
                }
            });
        AddMethod(invCls, "PickupMessage", ZScriptType.String, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var def = ResolveActorEntityDef(vm, self);
                var rt = GetRuntime(vm);
                string msg = def?.Properties.Inventory.PickupMessage ?? string.Empty;
                if (def?.Properties.HealthProperty is { } hp &&
                    !string.IsNullOrEmpty(hp.LowMessage) &&
                    rt?.PickupPreviousHealth is int prevHp &&
                    prevHp < hp.LowMessageHealth)
                {
                    msg = hp.LowMessage;
                }
                if (msg.StartsWith('$') && rt != null)
                    msg = rt.World.ArchiveCollection.Definitions.Language.GetMessage(msg);
                res[0] = ZScriptValue.FromString(msg);
            });
        AddMethod(invCls, "TryPickup", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); },
            ("toucher", ZScriptType.ForClass(actorCls), null));
        AddMethod(invCls, "Use", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); },
            ("pickup", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(invCls, "HandlePickup", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); },
            ("item", ZScriptType.ForClass(invCls), null));

        var modDmg = new ZScriptMethodInfo("ModifyDamage", invCls, [ZScriptType.Void], ZScriptModifiers.Virtual | ZScriptModifiers.Native, ZScriptScope.Play)
        {
            NativeImpl = (_, _, args, res, out rc) =>
            {
                res[0] = args.Length > 2 ? args[2] : (args.Length > 0 ? args[0] : ZScriptValue.Zero);
                rc = 1;
            }
        };
        modDmg.Parameters.Add(new ZScriptParamInfo("damage", ZScriptType.Int, ZScriptModifiers.None, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("damageType", ZScriptType.Name, ZScriptModifiers.None, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("newdamage", ZScriptType.Int, ZScriptModifiers.Out, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("passive", ZScriptType.Bool, ZScriptModifiers.None, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("inflictor", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        modDmg.Parameters.Add(new ZScriptParamInfo("source", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        modDmg.Parameters.Add(new ZScriptParamInfo("flags", ZScriptType.Int, ZScriptModifiers.None, ZScriptValue.Zero));
        invCls.MethodsByName["ModifyDamage"] = modDmg;

        var absDmg = new ZScriptMethodInfo("AbsorbDamage", invCls, [ZScriptType.Void], ZScriptModifiers.Virtual | ZScriptModifiers.Native, ZScriptScope.Play)
        {
            NativeImpl = (_, _, args, res, out rc) =>
            {
                res[0] = args.Length > 2 ? args[2] : (args.Length > 0 ? args[0] : ZScriptValue.Zero);
                rc = 1;
            }
        };
        absDmg.Parameters.Add(new ZScriptParamInfo("damage", ZScriptType.Int, ZScriptModifiers.None, null));
        absDmg.Parameters.Add(new ZScriptParamInfo("damageType", ZScriptType.Name, ZScriptModifiers.None, null));
        absDmg.Parameters.Add(new ZScriptParamInfo("newdamage", ZScriptType.Int, ZScriptModifiers.Out, null));
        absDmg.Parameters.Add(new ZScriptParamInfo("inflictor", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        absDmg.Parameters.Add(new ZScriptParamInfo("source", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        invCls.MethodsByName["AbsorbDamage"] = absDmg;

        // Ammo bindings
        AddField(ammoCls, "BackpackAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Ammo.BackpackAmount ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Ammo.BackpackAmount = val.AsInt(); });
        AddField(ammoCls, "BackpackMaxAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Ammo.BackpackMaxAmount ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Ammo.BackpackMaxAmount = val.AsInt(); });
        AddMethod(ammoCls, "GetParentAmmo", ZScriptType.ForClassRef(ammoCls), ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var cls = self?.Class;
                if (cls == null)
                {
                    res[0] = ZScriptValue.Null;
                    return;
                }
                while (cls.Parent != null && !cls.Parent.Name.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
                    cls = cls.Parent;
                res[0] = ZScriptValue.FromRef(cls.IsDescendantOf("Ammo") ? cls : null);
            }).IsTransientSafe = true;

        // Powerup bindings
        AddField(powerupCls, "EffectTics", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is IPowerup p) return ZScriptValue.FromInt(p.Ticks);
                if (GetEntity(self) is Entity e) return ZScriptValue.FromInt(e.Properties.Powerup.Duration);
                return ZScriptValue.Zero;
            },
            (_, self, val) =>
            {
                if (self?.NativeHost is PowerupBase pb)
                    pb.SetEffectTics(val.AsInt());
            });
        AddField(powerupCls, "Strength", ZScriptType.Double, ZScriptScope.Data,
            (_, self) =>
            {
                if (self?.NativeHost is IPowerup p) return ZScriptValue.FromFloat(p.PowerupDefinition.Properties.Powerup.Strength);
                if (GetEntity(self) is Entity e) return ZScriptValue.FromFloat(e.Properties.Powerup.Strength);
                return ZScriptValue.FromFloat(0.0);
            }, readOnly: true);
        AddField(powerupCls, "BlendColor", ZScriptType.Color, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is PowerupBase pb && pb.PowerupColor is { } dc)
                    return ZScriptValue.FromInt(ZScriptColor.Pack((int)(pb.PowerupAlpha * 255), dc.R, dc.G, dc.B));
                if (GetEntity(self)?.Properties.Powerup.Color is { } pc && !string.IsNullOrEmpty(pc.Color))
                {
                    uint rgb = ZScriptColor.Parse(pc.Color) & 0x00FFFFFFu;
                    uint a = (uint)Math.Clamp((int)(pc.Alpha * 255), 0, 255);
                    return ZScriptValue.FromInt((a << 24) | rgb);
                }
                return ZScriptValue.Zero;
            }, readOnly: true);
        AddMethod(powerupCls, "InitEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(powerupCls, "EndEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is PowerupBase pb)
                    pb.SuppressScriptVisualEffect();
            });
        AddMethod(powerupCls, "DoEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is PowerupBase pb)
                    pb.RestoreScriptVisualEffect();
            });
    }

    private static void RegisterExtendedInventoryBindings2(
        ZScriptCompiledProgram program, ZScriptClass weaponCls,
        ZScriptClass basicArmorCls, ZScriptClass basicArmorPickupCls, ZScriptClass basicArmorBonusCls,
        out ZScriptClass dropItemCls, out ZScriptClass weaponSlotsCls)
    {
        // PowerHighJump class
        EnsureClass(program, "PowerHighJump", "Powerup", ZScriptScope.Play, isStruct: false);
        var invBarStateCls = EnsureClass(program, "InventoryBarState", "Object", ZScriptScope.Ui, isStruct: false);
        AddMethod(invBarStateCls, "Create", ZScriptType.ForClass(invBarStateCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromRef(invBarStateCls.CreateInstance(0)); });

        dropItemCls = EnsureClass(program, "DropItem", "Object", ZScriptScope.Play, isStruct: false);
        AddScriptStructField(dropItemCls, "Name", ZScriptType.Name);
        AddScriptStructField(dropItemCls, "Probability", ZScriptType.Int);
        AddScriptStructField(dropItemCls, "Amount", ZScriptType.Int);
        AddScriptStructField(dropItemCls, "Next", ZScriptType.ForClass(dropItemCls));

        weaponSlotsCls = EnsureClass(program, "WeaponSlots", null, ZScriptScope.Data, isStruct: true);
        AddMultiReturnMethod(weaponSlotsCls, "LocateWeapon",
            [ZScriptType.Bool, ZScriptType.Int, ZScriptType.Int],
            ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 3;
                res[0] = ZScriptValue.FromBool(false);
                res[1] = ZScriptValue.Zero;
                res[2] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string wName = args[0].RefVal is ZScriptClass wc ? wc.Name : ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByExactName(wName)
                    ?? rt.World.EntityManager.DefinitionComposer.GetByName(wName);
                if (def == null) return;
                var player = (self?.NativeHost as Player)
                    ?? (rt.World.EntityManager.Players.Count > 0 ? rt.World.EntityManager.Players[0] : null);
                if (player != null)
                {
                    var ws = player.Inventory.Weapons.GetWeaponSlot(def);
                    if (ws.Slot >= 0)
                    {
                        res[0] = ZScriptValue.FromBool(true);
                        res[1] = ZScriptValue.FromInt(ws.Slot);
                        res[2] = ZScriptValue.FromInt(ws.SubSlot);
                        return;
                    }
                }
                int slot = def.Properties.Weapons.SlotNumber;
                if (slot < 0)
                    return;
                res[0] = ZScriptValue.FromBool(true);
                res[1] = ZScriptValue.FromInt(slot);
                res[2] = ZScriptValue.FromInt((int)Math.Round(def.Properties.Weapons.SlotPriority * 100.0));
            }, ("weap", ZScriptType.ForClassRef(weaponCls), null));
        // BasicArmor / BasicArmorPickup / BasicArmorBonus fields & methods
        foreach (var armorC in new[] { basicArmorCls, basicArmorPickupCls, basicArmorBonusCls })
        {
            AddScriptStructField(armorC, "MaxAbsorb", ZScriptType.Int);
            AddScriptStructField(armorC, "MaxFullAbsorb", ZScriptType.Int);
            AddScriptStructField(armorC, "BonusCount", ZScriptType.Int);
            AddScriptStructField(armorC, "ArmorType", ZScriptType.Name);
        }
        AddMethod(basicArmorPickupCls, "GetSaveAmount", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e)
                    res[0] = ZScriptValue.FromInt(e.Definition.Properties.Armor.SaveAmount);
                else if (self != null && self.Class.FindField("SaveAmount") is { } f)
                    res[0] = self.GetScriptField(f);
                else
                    res[0] = ZScriptValue.FromInt(100);
            });
    }
}
