using System;
using System.Collections.Generic;
using System.Linq;
using Helion.Graphics;
using Helion.Models;
using Helion.Util.Container;
using Helion.Util.Extensions;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Composer;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;

namespace Helion.World.Entities.Inventories;

public sealed class Inventory
{
    public const string AmmoClassName = "AMMO";
    public const string BackPackBaseClassName = "BACKPACKITEM";
    public const string WeaponClassName = "WEAPON";
    public const string HealthClassName = "HEALTH";
    public const string ArmorClassName = "ARMOR";
    public const string BasicArmorBonusClassName = "BASICARMORBONUS";
    public const string BasicArmorPickupClassName = "BASICARMORPICKUP";
    public const string KeyClassName = "KEY";
    public const string PowerupGiverClassName = "POWERUPGIVER";
    public const string PowerupClassName = "POWERUP";
    public const string RadSuitClassName = "RADSUIT";

    private static string[]? s_powerEnumValues;
    private static readonly string[] PowerupEnumStringValues = GetPowerEnumValues();
    private static readonly Dictionary<string, string> PowerupLookup = [];
    private static readonly string PowerString = "Power";

    private readonly List<string> m_addedBaseNames = [];
    private readonly Comparison<InventoryItem> m_sortKeyCompare = new(CompareKeys);

    private static string[] GetPowerEnumValues()
    {
        if (s_powerEnumValues != null)
            return s_powerEnumValues;

        var enumValues = Enum.GetValues<PowerupType>();
        s_powerEnumValues = new string[enumValues.Length];
        for (int i = 0; i < enumValues.Length; i++)
            s_powerEnumValues[i] = enumValues[i].ToString();
        return s_powerEnumValues;
    }

    /// <summary>
    /// All of the items owned by the player that are not a special type of
    /// item (ex: weapons, which need more logic).
    /// </summary>
    private readonly Dictionary<string, InventoryItem> Items = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InventoryItem>.AlternateLookup<ReadOnlySpan<char>> ItemsBySpan;
    private readonly LookupArray<InventoryItem?> ItemsById = new();
    private readonly List<InventoryItem> ItemList = [];
    private readonly List<InventoryItem> Keys = [];
    private readonly EntityDefinitionComposer EntityDefinitionComposer;
    private readonly Player Owner;

    /// <summary>
    /// All of the weapons owned by the player.
    /// </summary>
    public Weapons Weapons;

    public List<IPowerup> Powerups = [];

    public IPowerup? PowerupEffectColor;
    public IPowerup? PowerupEffectColorMap;

    public Inventory(Player owner, EntityDefinitionComposer composer)
    {
        Owner = owner;
        EntityDefinitionComposer = composer;
        Weapons = new Weapons(this, BuildWeaponSlots(owner, composer), composer);
        ItemsBySpan = Items.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public Inventory(PlayerModel playerModel, Player owner, EntityDefinitionComposer composer)
    {
        Owner = owner;
        EntityDefinitionComposer = composer;
        Weapons = new Weapons(this, BuildWeaponSlots(owner, composer), composer);
        ItemsBySpan = Items.GetAlternateLookup<ReadOnlySpan<char>>();

        // Pass 1: restore canonical base-inventory items first so stale ammo-subclass duplicates from older
        // savegames (e.g. PB_ShellBox saved alongside PB_Shell) never overwrite or collide with the real base ammo.
        for (int i = 0; i < playerModel.Inventory.Items.Count; i++)
        {
            InventoryItemModel item = playerModel.Inventory.Items[i];
            EntityDefinition? definition = EntityDefinitionComposer.GetByExactName(item.Name);
            if (definition == null)
                continue;

            string baseName = GetBaseInventoryName(definition);
            if (!definition.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (Items.ContainsKey(baseName))
                continue;

            InventoryItem inventoryItem = new(definition, item.Amount);
            AddItem(definition, inventoryItem);
        }

        // Pass 2: migrate any non-canonical ammo-subclass entries only if the base ammo was not already restored.
        for (int i = 0; i < playerModel.Inventory.Items.Count; i++)
        {
            InventoryItemModel item = playerModel.Inventory.Items[i];
            EntityDefinition? definition = EntityDefinitionComposer.GetByExactName(item.Name);
            if (definition == null)
                continue;

            string baseName = GetBaseInventoryName(definition);
            if (definition.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase) || Items.ContainsKey(baseName))
                continue;

            EntityDefinition baseDef = EntityDefinitionComposer.GetAmmoDefinition(baseName) ?? definition;
            InventoryItem inventoryItem = new(baseDef, item.Amount);
            AddItem(baseDef, inventoryItem);
        }

        for (int i = 0; i < playerModel.Inventory.Weapons.Count; i++)
        {
            string weaponName = playerModel.Inventory.Weapons[i];
            EntityDefinition? definition = EntityDefinitionComposer.GetByExactName(weaponName);
            if (definition != null)
            {
                bool isAnimWeapon = weaponName.Equals(playerModel.AnimationWeapon, StringComparison.OrdinalIgnoreCase);
                Weapon? added = isAnimWeapon
                    ? Weapons.Add(definition, owner, playerModel.AnimationWeaponFrame, playerModel.WeaponFlashFrame)
                    : Weapons.Add(definition, owner);
                if (added != null && isAnimWeapon && playerModel.WeaponOverlays != null)
                    added.RestoreOverlays(playerModel.WeaponOverlays);
                if (added != null &&
                    playerModel.Inventory.WeaponAmounts != null &&
                    playerModel.Inventory.WeaponAmounts.TryGetValue(weaponName, out int savedAmount) &&
                    savedAmount > 1)
                {
                    added.Amount = savedAmount;
                }
            }
        }

        for (int i = 0; i < playerModel.Inventory.Powerups.Count; i++)
        {
            var powerupModel = playerModel.Inventory.Powerups[i];
            EntityDefinition? definition = EntityDefinitionComposer.GetByExactName(powerupModel.Name);
            if (definition == null)
                continue;

            EntityDefinition? itemDefinition = powerupModel.ItemName.Length > 0
                ? EntityDefinitionComposer.GetByExactName(powerupModel.ItemName)
                : null;
            EntityDefinition? giverDefinition = itemDefinition != null && itemDefinition.IsType(PowerupGiverClassName)
                ? itemDefinition
                : null;
            Powerups.Add(new PowerupBase(owner, definition, itemDefinition, powerupModel, giverDefinition));
        }

        // Recover legacy saves where a PowerupGiver (e.g. custom PowerupType.None timers like PowerRailgunCoolDown)
        // or Powerup was stored in Items without an active ticking PowerupBase in Powerups.
        for (int i = ItemList.Count - 1; i >= 0; i--)
        {
            EntityDefinition def = ItemList[i].Definition;
            bool isOrphanCandidate = def.IsType(PowerupClassName) ||
                (def.IsType(PowerupGiverClassName) &&
                 (!string.IsNullOrEmpty(def.Properties.Powerup.Type) ||
                  def.Properties.Inventory.MaxAmount == 0 ||
                  (def.ZDoomFlags & ZDoomEntityFlags.InventoryAutoActivate) != 0));
            if (!isOrphanCandidate)
                continue;

            bool hasActivePowerup = false;
            for (int p = 0; p < Powerups.Count; p++)
            {
                IPowerup active = Powerups[p];
                if (active.ItemDefinition?.Id == def.Id || active.PowerupDefinition.Id == def.Id)
                {
                    hasActivePowerup = true;
                    break;
                }
            }

            if (!hasActivePowerup)
                RemoveItem(GetBaseInventoryName(def));
        }

        SortKeys();
        SetPriorityPowerupEffects();
    }

    public void ToInventoryModel(InventoryModel model)
    {
        model.Items.Clear();
        model.Weapons.Clear();
        model.Powerups.Clear();

        model.Items.EnsureCapacity(ItemList.Count);
        for (int i = 0; i < ItemList.Count; i++)
        {
            var item = ItemList[i];
            model.Items.Add(new InventoryItemModel()
            {
                Name = item.Definition.Name,
                Amount = item.Amount
            });
        }

        var weapons = Weapons.GetOwnedWeapons();
        model.Weapons.EnsureCapacity(weapons.Count);
        Dictionary<string, int>? weaponAmounts = null;
        for (int i = 0; i < weapons.Count; i++)
        {
            var weapon = weapons[i];
            model.Weapons.Add(weapon.Definition.Name);
            if (weapon.Amount > 1)
            {
                weaponAmounts ??= new(StringComparer.OrdinalIgnoreCase);
                weaponAmounts[weapon.Definition.Name] = weapon.Amount;
            }
        }
        model.WeaponAmounts = weaponAmounts;

        for (int i = 0; i < Powerups.Count; i++)
            model.Powerups.Add(Powerups[i].ToPowerupModel());
    }

    public static EntityDefinition? GetBaseInventoryDefinition(EntityDefinition definition)
    {
        if (definition.BaseInventoryName == null)
            GetBaseInventoryName(definition);

        return definition.BaseInventoryDefinition;
    }

    public static string GetBaseInventoryName(EntityDefinition definition)
    {
        if (definition.BaseInventoryName != null)
            return definition.BaseInventoryName;

        int index = -1;
        for (int i = 0; i < definition.ParentClassNames.Count; i++)
        {
            if (definition.ParentClassNames[i].Equals(AmmoClassName, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index > 0 && index < definition.ParentClassNames.Count - 1)
        {
            definition.BaseInventoryName = definition.ParentClassNames[index + 1];
            return definition.BaseInventoryName;
        }

        definition.BaseInventoryDefinition = definition;
        definition.BaseInventoryName = definition.Name;
        return definition.BaseInventoryName;
    }

    public static bool IsPowerup(EntityDefinition def) =>
        def.IsType(PowerupGiverClassName) ||
        !string.IsNullOrEmpty(def.Properties.Powerup.Type) ||
        def.IsType("Powerup") ||
        def.IsType("MapRevealer");

    public int ItemCount() => Items.Count;

    public bool IsPowerupActive(PowerupType type)
    {
        if (type == PowerupType.ComputerAreaMap)
            return HasItemOfClass("MapRevealer");

        return GetPowerup(type) != null;
    }

    public bool HasScriptDamagePowerup
    {
        get
        {
            for (int i = 0; i < Powerups.Count; i++)
            {
                var cls = Powerups[i].PowerupDefinition.ScriptClass;
                if (cls != null && (cls.HasCustomModifyDamage || cls.HasCustomAbsorbDamage))
                    return true;
            }
            return false;
        }
    }

    public IPowerup? GetPowerup(PowerupType type)
    {
        if (type == PowerupType.None)
            return null;

        for (int i = 0; i < Powerups.Count; i++)
        {
            if (Powerups[i].PowerupType == type)
                return Powerups[i];
        }

        return null;
    }

    public void RemovePowerup(IPowerup powerup)
    {
        Powerups.Remove(powerup);
        if (powerup.ItemDefinition != null)
            Remove(powerup.ItemDefinition.Name, 1);
        SetPriorityPowerupEffects();
        powerup.Destroy();
    }

    public void ClearPowerups()
    {
        while (Powerups.Count > 0)
        {
            int last = Powerups.Count - 1;
            var powerup = Powerups[last];
            Powerups.RemoveAt(last);
            if (powerup.ItemDefinition != null)
                Remove(powerup.ItemDefinition.Name, 1);
            powerup.Destroy();
        }
        PowerupEffectColor = null;
        PowerupEffectColorMap = null;
    }

    public void Tick()
    {
        bool setPriority = false;
        for (int i = 0; i < Powerups.Count; i++)
        {
            IPowerup powerup = Powerups[i];
            if (powerup.Tick(Owner) == InventoryTickStatus.Destroy)
            {
                if (i < Powerups.Count && ReferenceEquals(Powerups[i], powerup))
                {
                    Powerups.RemoveAt(i);
                    i--;
                }
                else
                {
                    int idx = Powerups.IndexOf(powerup);
                    if (idx >= 0)
                    {
                        Powerups.RemoveAt(idx);
                        if (idx <= i)
                            i--;
                    }
                    else
                    {
                        i = Math.Min(i - 1, Powerups.Count - 1);
                    }
                }
                if (powerup.ItemDefinition != null)
                    Remove(powerup.ItemDefinition.Name, 1);
                RemoveItem(GetBaseInventoryName(powerup.PowerupDefinition));
                setPriority = true;
            }

            if (!powerup.DrawEffectActive && (ReferenceEquals(powerup, PowerupEffectColor) || ReferenceEquals(powerup, PowerupEffectColorMap)))
                setPriority = true;
        }

        if (setPriority)
            SetPriorityPowerupEffects();
    }

    public bool Add(EntityDefinition definition, int amount, EntityFlags? flags = null)
    {
        if (amount <= 0)
            return false;

        bool isPowerupGiver = definition.IsType(PowerupGiverClassName);
        if (isPowerupGiver || definition.IsType(PowerupClassName))
        {
            bool activated = isPowerupGiver
                ? AddPowerupGiver(definition)
                : AddPowerup(definition);
            if (!activated)
                return flags.HasValue ? flags.Value.InventoryAlwaysPickup() : definition.Flags.InventoryAlwaysPickup();

            string powerupItemName = GetBaseInventoryName(definition);
            if (Items.TryGetValue(powerupItemName, out InventoryItem? existingPowerupItem))
            {
                existingPowerupItem.Amount = 1;
                return true;
            }

            AddItem(definition, new InventoryItem(definition, 1));
            return true;
        }

        string name = GetBaseInventoryName(definition);
        int maxAmount = definition.Properties.Inventory.MaxAmount;
        var baseAmmoDef = EntityDefinitionComposer.GetAmmoDefinition(name);
        if (baseAmmoDef != null)
            definition = baseAmmoDef;
        if (definition.IsType(AmmoClassName))
            maxAmount = Owner.GetAmmoCapacity(definition);

        bool isKey = definition.IsType(KeyClassName);

        if (Items.TryGetValue(name, out InventoryItem? item))
        {
            // If the player is maxed on this item, return true if AlwaysPickup is set to remove from the world
            bool alwaysPickup = flags.HasValue ? flags.Value.InventoryAlwaysPickup() : definition.Flags.InventoryAlwaysPickup();
            if (isKey || item.Amount >= maxAmount)
                return alwaysPickup;

            item.Amount += amount;
            if (item.Amount > maxAmount)
                item.Amount = maxAmount;

            return true;
        }
        else
        {
            var findDefinition = EntityDefinitionComposer.GetAmmoDefinition(name);
            if (findDefinition == null)
                return false;

            int initialAmount = isKey ? 1 : (definition.IsType(AmmoClassName) && maxAmount > 0 ? Math.Min(amount, maxAmount) : amount);
            InventoryItem inventoryItem = new(findDefinition, initialAmount);
            AddItem(findDefinition, inventoryItem);

            if (isKey)
                SortKeys();
        }

        return true;
    }

    /// <summary>
    /// Copies or updates an already-owned inventory item directly without applying pickup-time
    /// capacity clamping so map transitions and voodoo-doll syncs preserve backpack and
    /// script-upgraded ammo amounts regardless of item iteration order.
    /// </summary>
    public void SetOrAddExact(EntityDefinition definition, int amount)
    {
        if (amount <= 0)
            return;

        var resolvedDef = EntityDefinitionComposer.GetByExactName(definition.Name) ?? definition;
        string name = GetBaseInventoryName(resolvedDef);

        if (Items.TryGetValue(name, out InventoryItem? existing))
        {
            existing.Amount = amount;
            return;
        }

        bool isKey = resolvedDef.IsType(KeyClassName);
        InventoryItem inventoryItem = new(resolvedDef, isKey ? 1 : amount);
        AddItem(resolvedDef, inventoryItem);

        if (isKey)
            SortKeys();
    }

    public bool SetAmount(EntityDefinition definition, int amount)
    {
        if (amount < 0)
            return false;

        if (!ItemsById.TryGetValue(definition.Id, out InventoryItem? item) &&
            !Items.TryGetValue(GetBaseInventoryName(definition), out item))
        {
            return false;
        }

        item.Amount = amount;
        return true;
    }

    private bool AddPowerup(EntityDefinition definition)
    {
        PowerupType powerupType = ResolvePowerupType(definition);
        if (powerupType == PowerupType.None && definition.ParentClassNames.Count > 0)
        {
            var parentDef = EntityDefinitionComposer.GetByName(definition.ParentClassNames[^1]);
            if (parentDef != null)
                powerupType = ResolvePowerupType(parentDef);
        }

        if (powerupType != PowerupType.None || definition.IsType(PowerupClassName))
            return DoGivePowerup(definition, definition, powerupType, giverDef: null);

        return false;
    }

    private bool AddPowerupGiver(EntityDefinition definition)
    {
        var typeKey = definition.Properties.Powerup.Type;
        if (string.IsNullOrEmpty(typeKey))
            return false;

        // ZDoom Powerup.Type lookup: try exact class name if it's a Powerup subclass, otherwise prefix "Power".
        EntityDefinition? powerupDef = EntityDefinitionComposer.GetByName(typeKey);
        if (powerupDef == null || !powerupDef.IsType(PowerupClassName))
        {
            if (!PowerupLookup.TryGetValue(typeKey, out var powerupName))
            {
                powerupName = typeKey.StartsWith(PowerString, StringComparison.OrdinalIgnoreCase)
                    ? typeKey
                    : PowerString + typeKey;
                PowerupLookup[typeKey] = powerupName;
            }
            var prefixed = EntityDefinitionComposer.GetByName(powerupName);
            powerupDef = prefixed != null && prefixed.IsType(PowerupClassName) ? prefixed : null;
        }

        PowerupType powerupType = powerupDef != null
            ? ResolvePowerupType(powerupDef)
            : GetPowerupType(typeKey.StartsWith(PowerString, StringComparison.OrdinalIgnoreCase) ? typeKey.AsSpan(PowerString.Length) : typeKey.AsSpan());

        if (powerupType == PowerupType.None && powerupDef == null)
            return false;

        return DoGivePowerup(powerupDef ?? definition, definition, powerupType, giverDef: definition);
    }

    private bool DoGivePowerup(EntityDefinition powerupDef, EntityDefinition? itemDef, PowerupType powerupType, EntityDefinition? giverDef)
    {
        if (powerupType == PowerupType.None && !powerupDef.IsType(PowerupClassName))
            return false;

        // PowerDamage, PowerProtection, and custom Powerup subclasses (PowerupType.None) can stack across
        // distinct classes (e.g. DoubleDamage + QuadDamage, or independent cooldown/visor timers), while
        // matching the exact class name refreshes its timer. Other built-in powerups deduplicate by PowerupType.
        IPowerup? existingPowerup = null;
        if (powerupType is PowerupType.None or PowerupType.Damage or PowerupType.Protection)
        {
            for (int i = 0; i < Powerups.Count; i++)
            {
                if (Powerups[i].PowerupType == powerupType &&
                    Powerups[i].PowerupDefinition.Name.Equals(powerupDef.Name, StringComparison.OrdinalIgnoreCase))
                {
                    existingPowerup = Powerups[i];
                    break;
                }
            }
        }
        else
        {
            existingPowerup = GetPowerup(powerupType);
        }

        if (existingPowerup != null)
        {
            bool sameGiver = existingPowerup.GiverDefinition?.Id == giverDef?.Id &&
                             existingPowerup.PowerupDefinition.Id == powerupDef.Id;
            if (sameGiver)
            {
                existingPowerup.Reset();
                SetPriorityPowerupEffects();
                return true;
            }

            int newDurationTics = PowerupBase.ComputeDurationTics(powerupDef, giverDef);
            if (powerupType != PowerupType.Morph && newDurationTics < existingPowerup.Ticks)
                return false;

            Powerups.Remove(existingPowerup);
            existingPowerup.Destroy();
            if (existingPowerup.ItemDefinition != null && existingPowerup.ItemDefinition.Id != itemDef?.Id)
                Remove(existingPowerup.ItemDefinition.Name, 1);
        }

        Powerups.Add(new PowerupBase(Owner, powerupDef, powerupType, giverDef, itemDef));
        SetPriorityPowerupEffects();
        return true;
    }

    public void RemoveActiveMorphPowerups()
    {
        bool removed = false;
        for (int i = Powerups.Count - 1; i >= 0; i--)
        {
            if (Powerups[i].PowerupType == PowerupType.Morph)
            {
                var p = Powerups[i];
                Powerups.RemoveAt(i);
                if (p.ItemDefinition != null)
                    Remove(p.ItemDefinition.Name, 1);
                removed = true;
            }
        }

        if (removed)
            SetPriorityPowerupEffects();
    }

    public void AddScriptMorphPowerup(EntityDefinition morphClassDef, int durationTics)
    {
        RemoveActiveMorphPowerups();
        Powerups.Add(new PowerupBase(Owner, morphClassDef, PowerupType.Morph, giverDef: null, itemDef: null, durationTicsOverride: durationTics, skipInitEffect: true));
        SetPriorityPowerupEffects();
    }

    public void CopyPersistentPowerupsFrom(Inventory previousInventory, bool includeLevelLongPowerups)
    {
        bool copied = false;
        for (int i = 0; i < previousInventory.Powerups.Count; i++)
        {
            IPowerup powerup = previousInventory.Powerups[i];
            bool keep = includeLevelLongPowerups
                ? PowerupBase.IsPersistentAcrossRespawn(powerup)
                : (powerup.Ticks > 0 && PowerupBase.HasPersistentPowerFlag(powerup));
            if (!keep)
                continue;

            Powerups.Add(new PowerupBase(Owner, powerup.PowerupDefinition, powerup.ToPowerupModel(), powerup.GiverDefinition, powerup.ItemDefinition));
            copied = true;
        }

        if (copied)
            SetPriorityPowerupEffects();
    }

    public static PowerupType ResolvePowerupType(EntityDefinition def)
    {
        if (def.IsType("PowerInvulnerable")) return PowerupType.Invulnerable;
        if (def.IsType("PowerStrength")) return PowerupType.Strength;
        if (def.IsType("PowerInvisibility")) return PowerupType.Invisibility;
        if (def.IsType("PowerIronFeet")) return PowerupType.IronFeet;
        if (def.IsType("PowerTorch")) return PowerupType.Torch;
        if (def.IsType("PowerLightAmp")) return PowerupType.LightAmp;
        if (def.IsType("PowerDamage")) return PowerupType.Damage;
        if (def.IsType("PowerProtection")) return PowerupType.Protection;
        if (def.IsType("PowerDoubleFiringSpeed")) return PowerupType.DoubleFiringSpeed;
        if (def.IsType("PowerSpeed")) return PowerupType.Speed;
        if (def.IsType("PowerInfiniteAmmo")) return PowerupType.InfiniteAmmo;
        if (def.IsType("PowerRegeneration")) return PowerupType.Regeneration;
        if (def.IsType("PowerTimeFreezer")) return PowerupType.TimeFreezer;
        if (def.IsType("PowerBuddha")) return PowerupType.Buddha;
        if (def.IsType("PowerDrain")) return PowerupType.Drain;
        if (def.IsType("PowerFlight")) return PowerupType.Flight;
        if (def.IsType("PowerFrightener")) return PowerupType.Frightener;
        if (def.IsType("PowerHighJump")) return PowerupType.HighJump;
        if (def.IsType("PowerMorph")) return PowerupType.Morph;
        if (def.IsType("PowerScanner")) return PowerupType.Scanner;
        if (def.IsType("PowerTargeter")) return PowerupType.Targeter;
        if (def.IsType("PowerWeaponLevel2")) return PowerupType.WeaponLevel2;

        int idx = def.Name.StartsWith(PowerString, StringComparison.OrdinalIgnoreCase) ? PowerString.Length : 0;
        return GetPowerupType(def.Name.AsSpan(idx));
    }

    public double GetPowerDamageMultiplier(string? customDamageType)
    {
        double mult = 1.0;
        for (int i = 0; i < Powerups.Count; i++)
        {
            if (Powerups[i].PowerupType == PowerupType.Damage)
                mult *= Powerups[i].GetDamageFactor(customDamageType);
        }
        return mult;
    }

    public double GetPowerProtectionMultiplier(string? customDamageType)
    {
        double mult = 1.0;
        for (int i = 0; i < Powerups.Count; i++)
        {
            if (Powerups[i].PowerupType == PowerupType.Protection)
                mult *= Powerups[i].GetDamageFactor(customDamageType);
        }
        return mult;
    }

    public double GetPowerSpeedMultiplier()
    {
        double mult = 1.0;
        for (int i = 0; i < Powerups.Count; i++)
        {
            if (Powerups[i].PowerupType == PowerupType.Speed)
                mult *= Powerups[i].GetSpeedMultiplier();
        }
        return mult;
    }

    private static PowerupType GetPowerupType(ReadOnlySpan<char> type)
    {
        for (int i = 0; i < PowerupEnumStringValues.Length; i++)
        {
            if (MemoryExtensions.Equals(type, PowerupEnumStringValues[i], StringComparison.OrdinalIgnoreCase))
                return (PowerupType)i;
        }

        return PowerupType.None;
    }

    public IPowerup? GetActiveColorMapPowerup(bool skipInverseColorMap = false)
    {
        IPowerup? best = null;
        int bestPriority = int.MaxValue;
        for (int i = 0; i < Powerups.Count; i++)
        {
            IPowerup powerup = Powerups[i];
            if (powerup.EffectType != PowerupEffectType.ColorMap || !powerup.DrawEffectActive || !powerup.DrawPowerupEffect)
                continue;
            if (skipInverseColorMap && powerup.IsInverseColorMap)
                continue;

            int priority = powerup.IsInverseColorMap
                ? -1
                : (powerup.PowerupType == PowerupType.None ? int.MaxValue - 1 : (int)powerup.PowerupType);
            if (priority < bestPriority)
            {
                best = powerup;
                bestPriority = priority;
            }
        }
        return best;
    }

    public bool TryGetBlendedPowerupColor(
        float berserkIntensity,
        float radSuitIntensity,
        out Color color,
        out float alpha,
        bool excludeVanillaPaletteTypes = false)
    {
        float blendR = 0f;
        float blendG = 0f;
        float blendB = 0f;
        float blendA = 0f;

        for (int i = 0; i < Powerups.Count; i++)
        {
            IPowerup powerup = Powerups[i];
            if (powerup.EffectType != PowerupEffectType.Color ||
                !powerup.DrawEffectActive ||
                !powerup.DrawPowerupEffect ||
                !powerup.DrawColor.HasValue)
                continue;

            if (excludeVanillaPaletteTypes && powerup.PowerupType is PowerupType.Strength or PowerupType.IronFeet)
                continue;

            float a = powerup.DrawAlpha;
            if (powerup.PowerupType == PowerupType.Strength)
                a *= berserkIntensity;
            else if (powerup.PowerupType == PowerupType.IronFeet)
                a *= radSuitIntensity;

            if (a <= 0f)
                continue;

            Color c = powerup.DrawColor.Value;
            float r = c.R / 255f;
            float g = c.G / 255f;
            float b = c.B / 255f;

            // ZDoom R_AddBlend
            float a2 = blendA + (1f - blendA) * a;
            if (a2 <= 0f)
                continue;
            float a3 = blendA / a2;
            blendR = blendR * a3 + r * (1f - a3);
            blendG = blendG * a3 + g * (1f - a3);
            blendB = blendB * a3 + b * (1f - a3);
            blendA = a2;
        }

        if (blendA <= 0f)
        {
            color = default;
            alpha = 0f;
            return false;
        }

        color = new Color(
            255,
            (byte)Math.Clamp((int)MathF.Round(blendR * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(blendG * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(blendB * 255f), 0, 255));
        alpha = Math.Clamp(blendA, 0f, 1f);
        return true;
    }

    private void SetPriorityPowerupEffects()
    {
        PowerupEffectColor = GetPriorityPowerupColor(PowerupEffectType.Color, checkActive: true);
        PowerupEffectColorMap = GetPriorityPowerupColor(PowerupEffectType.ColorMap, checkActive: false);
    }

    private IPowerup? GetPriorityPowerupColor(PowerupEffectType effectType, bool checkActive)
    {
        IPowerup? color = null;
        int type = int.MaxValue;
        foreach (var powerup in Powerups)
        {
            if (powerup.EffectType == effectType && (!checkActive || powerup.DrawEffectActive))
            {
                int priority = effectType == PowerupEffectType.ColorMap && powerup.IsInverseColorMap
                    ? -1
                    : (powerup.PowerupType == PowerupType.None ? int.MaxValue - 1 : (int)powerup.PowerupType);
                if (priority < type)
                {
                    color = powerup;
                    type = priority;
                }
            }
        }
        return color;
    }

    public static EntityDefinition GetBaseAmmoDef(EntityDefinition ammoDef)
    {
        string name = GetBaseInventoryName(ammoDef);
        var def = WorldStatic.EntityManager.DefinitionComposer.GetAmmoDefinition(name);
        if (def != null)
            return def;
        return ammoDef;
    }

    public static int GetAmmoGiveAmount(EntityDefinition ammoDef, EntityDefinition baseAmmoDef, EntityDefinition? weaponDef, int amount, EntityFlags? flags)
    {
        if (ammoDef.Flags.InventoryIgnoreSkill() || baseAmmoDef.Flags.InventoryIgnoreSkill())
            return amount;

        double? multiplier = baseAmmoDef.Properties.Ammo.GetSkillMultiplier(WorldStatic.World.SkillLevel);

        int giveAmount = amount;
        bool isDropped = flags.HasValue && flags.Value.Dropped() || ammoDef.Properties.Inventory.AmountModifier == AmountModifier.Dropped;
        if (isDropped && ammoDef.Properties.Ammo.DropAmount.HasValue)
        {
            // Null flags for SkillDefinition to not apply 0.5 dropped multiplier
            flags = null;
            giveAmount = ammoDef.Properties.Ammo.DropAmount.Value;
        }

        if (ammoDef.Properties.Inventory.AmountModifier == AmountModifier.Deathmatch)
            giveAmount = (int)(giveAmount * 2.5);
        else if (weaponDef != null && weaponDef.Properties.Weapons.DeathmatchAmmoGive.HasValue && WorldStatic.World.WorldType == WorldType.Deathmatch)
            giveAmount = weaponDef.Properties.Weapons.DeathmatchAmmoGive.Value;

        if (multiplier.HasValue)
            giveAmount = (int)(giveAmount * multiplier);
        else
        {
            // Don't apply 0.5 skill dropped multiplier for ammo drops set by dehacked. Only weapons were hard coded to give half when dropped.
            if (weaponDef == null && ammoDef.Properties.Inventory.IgnoreAmmoDroppedModifier)
                flags = null;
            giveAmount = WorldStatic.World.SkillDefinition.GetAmmoAmount(giveAmount, 1, flags);
        }

        return giveAmount;
    }

    public void AddBackPackAmmo(EntityDefinitionComposer definitionComposer, bool dropped)
    {
        m_addedBaseNames.Clear();
        var ammoDefinitions = definitionComposer.GetAmmoDefinitions();
        foreach (EntityDefinition ammo in ammoDefinitions)
        {
            int amount = dropped && ammo.Properties.Ammo.DropBackpackAmmo.HasValue ? ammo.Properties.Ammo.DropBackpackAmmo.Value : ammo.Properties.Ammo.BackpackAmount;
            if (amount <= 0)
                continue;

            string baseName = GetBaseInventoryName(ammo);
            if (!ammo.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase) &&
                definitionComposer.GetByExactName(baseName) is { Properties.Ammo.BackpackAmount: > 0 })
                continue;
            if (m_addedBaseNames.Contains(baseName))
                continue;

            amount = GetAmmoGiveAmount(ammo, GetBaseAmmoDef(ammo), null, amount, null);
            Add(ammo, amount);
            m_addedBaseNames.Add(baseName);
        }
    }

    public void GiveAllAmmo(EntityDefinitionComposer definitionComposer)
    {
        EntityDefinition? backpackDef = definitionComposer.GetByName(BackPackBaseClassName);
        if (backpackDef != null)
        {
            bool firstBackpack = !HasItemOfClass(BackPackBaseClassName);
            Add(backpackDef, 1);
            if (firstBackpack)
                Owner.ApplyBackpackAmmoCapacities(definitionComposer);
        }
        var ammoDefinitions = definitionComposer.GetAmmoDefinitions();
        foreach (var ammo in ammoDefinitions)
        {
            if (ammo.Name.EqualsIgnoreCase(AmmoClassName))
                continue;
            string baseName = GetBaseInventoryName(ammo);
            if (!ammo.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase) &&
                definitionComposer.GetByExactName(baseName) != null)
                continue;
            if (ammo.Properties.Inventory.MaxAmount <= 0 && ammo.Properties.Ammo.BackpackMaxAmount <= 0)
                continue;
            int cap = Owner.GetAmmoCapacity(ammo);
            Add(ammo, Math.Max(cap, Math.Max(ammo.Properties.Ammo.BackpackMaxAmount, ammo.Properties.Inventory.Amount)));
        }
    }

    public void GiveAllKeys(EntityDefinitionComposer definitionComposer)
    {
        var keys = definitionComposer.GetKeyDefinitions();
        foreach (var key in keys)
        {
            if (key.EditorId.HasValue)
                Add(key, 1);
        }
    }

    public void ClearKeys()
    {
        for (int i = 0; i < Keys.Count; i++)
            RemoveItem(Keys[i].Definition.Name);
        Keys.Clear();
    }

    public void Clear()
    {
        Items.Clear();
        ItemsById.SetAll(null);

        ItemList.Clear();
        Keys.Clear();
        Weapons.Clear();
    }

    public bool HasItem(EntityDefinition definition) =>
        ItemsById.TryGetValue(definition.Id, out _) || Items.ContainsKey(GetBaseInventoryName(definition));

    public bool HasItem(string name) => TryGetItemByName(name, out _);

    public bool HasAnyItem(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            if (HasItem(name))
                return true;
        }

        return false;
    }

    public bool HasItemOfClass(string name) => TryGetItemOfClass(name, out _);

    public bool TryGetItemOfClass(string name, out InventoryItem found)
    {
        foreach (var item in ItemList)
        {
            if (item.Definition.IsType(name))
            {
                found = item;
                return true;
            }
        }

        found = null!;
        return false;
    }

    // Returns the amount owned. If it's an owned weapon or active powerup then 1 is returned.
    public int CheckInventory(ReadOnlySpan<char> name)
    {
        if (name.Equals("BasicArmor", StringComparison.OrdinalIgnoreCase))
            return Owner.Armor;

        if (TryGetItemByName(name, out var item))
            return item.Amount;

        for (int i = 0; i < Powerups.Count; i++)
        {
            if (Powerups[i].PowerupDefinition.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
                return 1;
        }

        var weapon = Weapons.GetWeapon(name);
        return weapon == null ? 0 : Math.Max(1, weapon.Amount);
    }

    public int Amount(string name) => TryGetItemByName(name, out var item) ? item.Amount : 0;

    public int Amount(EntityDefinition definition)
    {
        if (ItemsById.TryGetValue(definition.Id, out InventoryItem? item) ||
            Items.TryGetValue(GetBaseInventoryName(definition), out item))
        {
            return item.Amount;
        }

        return 0;
    }

    private bool TryGetItemByName(ReadOnlySpan<char> name, out InventoryItem item)
    {
        if (ItemsBySpan.TryGetValue(name, out item!))
            return true;

        var def = EntityDefinitionComposer.GetAmmoDefinition(name);
        if (def != null)
        {
            string baseName = GetBaseInventoryName(def);
            if (Items.TryGetValue(baseName, out item!))
                return true;
        }

        item = null!;
        return false;
    }

    public void Remove(ReadOnlySpan<char> name, int amount)
    {
        if (amount <= 0)
            return;

        if (name.Equals("BasicArmor", StringComparison.OrdinalIgnoreCase))
        {
            Owner.Armor = Math.Max(0, Owner.Armor - amount);
            if (Owner.Armor <= 0)
                Owner.ArmorDefinition = null;
            return;
        }

        // Also cancel any active powerup matching this name (e.g. TakeInventory("PowerTimeFreezer", 1))
        for (int i = Powerups.Count - 1; i >= 0; i--)
        {
            if (Powerups[i].PowerupDefinition.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                var p = Powerups[i];
                Powerups.RemoveAt(i);
                p.Destroy();
                if (p.ItemDefinition != null && !p.ItemDefinition.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
                    Remove(p.ItemDefinition.Name, 1);
                SetPriorityPowerupEffects();
            }
        }

        if (TryGetItemByName(name, out InventoryItem item))
        {
            if (amount < item.Amount)
                item.Amount -= amount;
            else
                RemoveItem(GetBaseInventoryName(item.Definition));

            if (item.Definition.IsType(KeyClassName))
            {
                Keys.Remove(item);
                SortKeys();
            }

            return;
        }

        // If we didn't find it, then it's possibly indexed in some other
        // data structure (ex: weapons).
        var weapon = Weapons.GetWeapon(name);
        if (weapon != null)
        {
            if (amount < weapon.Amount)
                weapon.Amount -= amount;
            else
                Weapons.Remove(name);
        }
    }

    public bool CheckAmmo(Weapon weapon, int ammoCount = -1) =>
        CheckAmmo(weapon, altFire: false, ammoCount);

    public bool CheckAmmo(Weapon weapon, bool altFire, int ammoCount = -1)
    {
        var props = weapon.Definition.Properties.Weapons;
        if (altFire)
        {
            string ammoType2 = props.AmmoType2;
            int ammoUse2 = props.AmmoUse2;
            if (string.IsNullOrEmpty(ammoType2) || ammoUse2 <= 0)
                return true;

            if (ammoCount == -1)
                ammoCount = Amount(ammoType2);

            return ammoCount >= ammoUse2;
        }

        // Infinite if no ammo type (fist, chainsaw)
        string ammoType = props.AmmoType;
        if (ammoType.Length == 0)
            return true;

        if (ammoCount == -1)
            ammoCount = Amount(ammoType);

        return ammoCount >= props.AmmoUse;
    }

    public List<InventoryItem> GetInventoryItems() => ItemList;
    public List<InventoryItem> GetKeys() => Keys;

    private void SortKeys() => Keys.Sort(m_sortKeyCompare);

    private static int CompareKeys(InventoryItem i1, InventoryItem i2)
    {
        if (!i1.Definition.EditorId.HasValue || !i2.Definition.EditorId.HasValue)
            return 1;

        return i1.Definition.EditorId.Value.CompareTo(i2.Definition.EditorId.Value);
    }

    private void RemoveItem(ReadOnlySpan<char> name)
    {
        if (!ItemsBySpan.TryGetValue(name, out InventoryItem? item))
            return;

        ItemsById.Set(item.Definition.Id, null);
        ItemsBySpan.Remove(name);
        ItemList.Remove(item);
    }

    private static Dictionary<int, List<string>> BuildWeaponSlots(Player owner, EntityDefinitionComposer composer)
    {
        var slots = new Dictionary<int, List<string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddToSlot(int slotNum, string weaponName)
        {
            if (string.IsNullOrWhiteSpace(weaponName) || !seen.Add(weaponName))
                return;
            if (!slots.TryGetValue(slotNum, out var list))
            {
                list = [];
                slots[slotNum] = list;
            }
            list.Add(weaponName);
        }

        // Custom mod player classes (e.g. Doom EXP PerkDPlayer) take priority via Player.WeaponSlot,
        // while vanilla DoomPlayer prioritizes GameInfo.WeaponSlots so ID24 Dehacked slot/priority remaps win.
        bool preferPlayerSlots = WorldStatic.World.ArchiveCollection.Definitions.DehackedDefinition == null &&
            !owner.Definition.Name.Equals(Helion.Util.Constants.PlayerClass, StringComparison.OrdinalIgnoreCase);

        if (preferPlayerSlots)
        {
            foreach (var playerSlot in owner.Definition.Properties.Player.WeaponSlot)
            {
                if (!int.TryParse(playerSlot.Slot, out int slotNum))
                    continue;
                foreach (string w in playerSlot.Weapons)
                    AddToSlot(slotNum, w);
            }

            foreach (var kv in WorldStatic.World.ArchiveCollection.Definitions.KeyConf.WeaponSlots)
            {
                foreach (string w in kv.Value)
                    AddToSlot(kv.Key, w);
            }
        }

        // Merge GameInfo default / Dehacked slots only for slots not already overridden by the
        // custom player class's Player.WeaponSlot or KEYCONF setslot declarations.
        foreach (var kv in WorldStatic.World.GameInfo.WeaponSlots)
        {
            if (preferPlayerSlots && slots.ContainsKey(kv.Key))
                continue;
            foreach (string w in kv.Value)
                AddToSlot(kv.Key, w);
        }

        if (!preferPlayerSlots)
        {
            foreach (var playerSlot in owner.Definition.Properties.Player.WeaponSlot)
            {
                if (!int.TryParse(playerSlot.Slot, out int slotNum))
                    continue;
                foreach (string w in playerSlot.Weapons)
                    AddToSlot(slotNum, w);
            }

            foreach (var kv in WorldStatic.World.ArchiveCollection.Definitions.KeyConf.WeaponSlots)
            {
                foreach (string w in kv.Value)
                    AddToSlot(kv.Key, w);
            }
        }

        // Include custom weapons that declare Weapon.SlotNumber directly (e.g. CryoBow)
        foreach (var def in composer.GetEntityDefinitions())
        {
            if (def.IsType(WeaponClassName) && def.Properties.Weapons.SlotNumber > 0)
                AddToSlot(def.Properties.Weapons.SlotNumber, def.Name);
        }

        return slots;
    }

    private void AddItem(EntityDefinition definition, InventoryItem item)
    {
        string key = GetBaseInventoryName(definition);
        ItemsById.Set(definition.Id, item);
        Items[key] = item;
        ItemList.Add(item);
        if (definition.IsType(KeyClassName))
            Keys.Add(item);
    }

    public override bool Equals(object? obj)
    {
        if (obj is not Inventory inventory)
            return false;

        if (inventory.ItemList.Count != ItemList.Count)
            return false;

        if (inventory.Powerups.Count != Powerups.Count)
            return false;

        if (inventory.Keys.Count != Keys.Count)
            return false;

        foreach (var item in ItemList)
        {
            if (inventory.Amount(item.Definition) != Amount(item.Definition))
                return false;
        }

        foreach (var powerup in Powerups)
        {
            var find = inventory.Powerups.FirstOrDefault(x => x.PowerupDefinition == powerup.PowerupDefinition);
            if (find == null)
                return false;

            if (!find.Equals(powerup))
                return false;
        }

        foreach (var key in Keys)
        {
            if (!inventory.Keys.Exists(x => x.Definition == key.Definition))
                return false;
        }

        var weapons = Weapons.GetWeaponsInSelectionOrder();
        var otherWeapons = inventory.Weapons.GetWeaponsInSelectionOrder();

        if (weapons.Count != otherWeapons.Count)
            return false;

        for (int i = 0; i < weapons.Count; i++)
        {
            if (weapons[i].Definition != otherWeapons[i].Definition)
                return false;
        }

        return true;
    }

    public override int GetHashCode()
    {
        return base.GetHashCode();
    }
}
