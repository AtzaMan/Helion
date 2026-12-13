using Helion.Resources;
using Helion.Resources.Definitions.Id24;
using Helion.Resources.Definitions.StatusBar;
using Helion.Resources.Definitions.StatusBar.Enums;
using Helion.Util.Container;
using Helion.Util.Extensions;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using System;
using System.Collections.Generic;

namespace Helion.World.StatusBar;

public class StatusBarConditionResolver(LookupArray<EntityDefinition> id24PickupTypeLookup, 
    LookupArray<EntityDefinition> id24WeaponPickupTypeLookup, LookupArray<EntityDefinition> id24AmmoTypeLookup)
{
    readonly LookupArray<EntityDefinition> Id24PickupTypeLookup = id24PickupTypeLookup;
    readonly LookupArray<EntityDefinition> Id24WeaponPickupTypeLookup = id24WeaponPickupTypeLookup;
    readonly LookupArray<EntityDefinition> Id24AmmoTypeLookup = id24AmmoTypeLookup;

    public bool ShouldEvaluate = true;
    public bool SeparateSlot2AmmoRowActive;
    public int SeparateExtraAmmoSlotMask;
    private Weapons? m_cachedSlot2WeaponsRef;
    private List<EntityDefinition>? m_cachedSlot2CustomAmmoDefs;
    private Weapons? m_lastSlot2WeaponsRef;
    private EntityDefinition? m_lastSlot2CustomAmmoDef;
    private Weapons? m_lastExtraSlotWeaponsRef;
    private readonly EntityDefinition?[] m_lastExtraSlotAmmoDefs = new EntityDefinition?[10];

    public bool Evaluate(StatusBarContext context, StatusBarBaseDef statusBarDef)
    {
        if (statusBarDef.Conditions == null || statusBarDef.Conditions.Length == 0)
        {
            statusBarDef.LastEvaluatedConditionValue = true;
            statusBarDef.HasEvaluatedCondition = true;
            return true;
        }

        if (!ShouldEvaluate && statusBarDef.HasEvaluatedCondition)
            return statusBarDef.LastEvaluatedConditionValue;

        for (int i = 0; i < statusBarDef.Conditions.Length; i++)
        {
            ref var condition = ref statusBarDef.Conditions[i];
            if (!CheckSingle(context, ref condition))
            {
                statusBarDef.LastEvaluatedConditionValue = false;
                statusBarDef.HasEvaluatedCondition = true;
                return false;
            }
        }

        statusBarDef.LastEvaluatedConditionValue = true;
        statusBarDef.HasEvaluatedCondition = true;
        return true;
    }

    private bool CheckSingle(StatusBarContext context, ref StatusBarConditionDef c)
    {
        var world = context.World;
        var player = context.Player;
        var gameConf = context.World.ArchiveCollection.Definitions.GameConfDefinition;

        return c.Condition switch
        {
            StatusBarConditionType.WeaponOwned => CheckWeaponOwned(player, c.Param),
            StatusBarConditionType.WeaponSelected => CheckWeaponSelected(player, c.Param),
            StatusBarConditionType.WeaponNotSelected => !CheckWeaponSelected(player, c.Param),
            
            StatusBarConditionType.WeaponUsesAmmo => CheckWeaponUsesAmmo(c.Param),
            StatusBarConditionType.SelectedWeaponUsesAmmo => CheckSelectedWeaponUsesAmmo(player),
            StatusBarConditionType.AmmoMatch => CheckAmmoMatch(player, c.Param),
            
            StatusBarConditionType.SlotOwned => CheckSlotOwned(player, c.Param),
            StatusBarConditionType.SlotNotOwned => !CheckSlotOwned(player, c.Param),
            StatusBarConditionType.SlotSelected => CheckSlotSelected(player, c.Param),
            StatusBarConditionType.SlotNotSelected => !CheckSlotSelected(player, c.Param),
            
            StatusBarConditionType.ItemOwned => CheckItemOwned(player, c.Param),
            StatusBarConditionType.ItemNotOwned => !CheckItemOwned(player, c.Param),
            
            StatusBarConditionType.GameVersionGe => CheckGameVersion(gameConf, c.Param, greaterEqual: true),
            StatusBarConditionType.GameVersionLt => CheckGameVersion(gameConf, c.Param, greaterEqual: false),
            
            StatusBarConditionType.SessionTypeEq => CheckSessionType(world, c.Param, equals: true),
            StatusBarConditionType.SessionTypeNeq => CheckSessionType(world, c.Param, equals: false),
            
            StatusBarConditionType.GameModeEq => CheckGameMode(gameConf, c.Param, equals: true),
            StatusBarConditionType.GameModeNeq => CheckGameMode(gameConf, c.Param, equals: false),
            
            StatusBarConditionType.HudModeEq => CheckHudMode(context, c.Param),
            
            // v1.1 Extensions
            StatusBarConditionType.AutomapModeEq => CheckAutomap(context, c.Param),
            StatusBarConditionType.WidgetEnabled => CheckWidgetEnabled(world, player, c.Param, c.ParamString),
            StatusBarConditionType.WidgetDisabled => !CheckWidgetEnabled(world, player, c.Param, c.ParamString),
            StatusBarConditionType.WeaponNotOwned => !CheckWeaponOwned(player, c.Param),
            
            StatusBarConditionType.HealthGe => player.Health >= c.Param,
            StatusBarConditionType.HealthLt => player.Health < c.Param,
            StatusBarConditionType.HealthPercentGe => CheckHealthPercent(player, c.Param, greaterEqual: true),
            StatusBarConditionType.HealthPercentLt => CheckHealthPercent(player, c.Param, greaterEqual: false),
            
            StatusBarConditionType.ArmorGe => player.Armor >= c.Param,
            StatusBarConditionType.ArmorLt => player.Armor < c.Param,
            StatusBarConditionType.ArmorPercentGe => CheckArmorPercent(player, c.Param, greaterEqual: true),
            StatusBarConditionType.ArmorPercentLt => CheckArmorPercent(player, c.Param, greaterEqual: false),

            StatusBarConditionType.SelectedAmmoGe => CheckSelectedAmmo(player, c.Param, greaterEqual: true),
            StatusBarConditionType.SelectedAmmoLt => CheckSelectedAmmo(player, c.Param, greaterEqual: false),
            StatusBarConditionType.SelectedAmmoPercentGe => CheckSelectedAmmoPercent(player, context.HasBackPack, c.Param, greaterEqual: true),
            StatusBarConditionType.SelectedAmmoPercentLt => CheckSelectedAmmoPercent(player, context.HasBackPack, c.Param, greaterEqual: false),

            StatusBarConditionType.AmmoGe => CheckAmmoAmount(player, c.Param2, c.Param, greaterEqual: true),
            StatusBarConditionType.AmmoLt => CheckAmmoAmount(player, c.Param2, c.Param, greaterEqual: false),
            StatusBarConditionType.AmmoPercentGe => CheckAmmoPercent(player, context.HasBackPack, c.Param2, c.Param, greaterEqual: true),
            StatusBarConditionType.AmmoPercentLt => CheckAmmoPercent(player, context.HasBackPack, c.Param2, c.Param, greaterEqual: false),

            StatusBarConditionType.WidescreenModeEq => CheckWidescreen(context, c.Param),
            
            StatusBarConditionType.EpisodeEq => CheckEpisode(world, c.Param),
            StatusBarConditionType.LevelGe => CheckLevel(world, c.Param, greaterEqual: true),
            StatusBarConditionType.LevelLt => CheckLevel(world, c.Param, greaterEqual: false),

            // v1.2 Extensions
            StatusBarConditionType.PatchEmpty => CheckPatchEmpty(context, c.ParamString, true),
            StatusBarConditionType.PatchNotEmpty => CheckPatchEmpty(context, c.ParamString, false),
            StatusBarConditionType.KillsLt => world.LevelStats.KillCount < c.Param,
            StatusBarConditionType.KillsGe => world.LevelStats.KillCount >= c.Param,
            StatusBarConditionType.ItemsLt => world.LevelStats.ItemCount < c.Param,
            StatusBarConditionType.ItemsGe => world.LevelStats.ItemCount >= c.Param,
            StatusBarConditionType.SecretsLt => world.LevelStats.SecretCount < c.Param,
            StatusBarConditionType.SecretsGe => world.LevelStats.SecretCount >= c.Param,
            StatusBarConditionType.KillsPercentLt => CheckStatPercent(world.LevelStats.KillCount, world.LevelStats.TotalMonsters, c.Param, false),
            StatusBarConditionType.KillsPercentGe => CheckStatPercent(world.LevelStats.KillCount, world.LevelStats.TotalMonsters, c.Param, true),
            StatusBarConditionType.ItemsPercentLt => CheckStatPercent(world.LevelStats.ItemCount, world.LevelStats.TotalItems, c.Param, false),
            StatusBarConditionType.ItemsPercentGe => CheckStatPercent(world.LevelStats.ItemCount, world.LevelStats.TotalItems, c.Param, true),
            StatusBarConditionType.SecretsPercentLt => CheckStatPercent(world.LevelStats.SecretCount, world.LevelStats.TotalSecrets, c.Param, false),
            StatusBarConditionType.SecretsPercentGe => CheckStatPercent(world.LevelStats.SecretCount, world.LevelStats.TotalSecrets, c.Param, true),
            StatusBarConditionType.PowerupDurationLt => CheckPowerupDuration(player, MapSbarPowerup(c.Param2), c.Param, false),
            StatusBarConditionType.PowerupDurationGe => CheckPowerupDuration(player, MapSbarPowerup(c.Param2), c.Param, true),
            StatusBarConditionType.PowerupDurationPercentLt => CheckPowerupPercent(player, MapSbarPowerup(c.Param2), c.Param, false),
            StatusBarConditionType.PowerupDurationPercentGe => CheckPowerupPercent(player, MapSbarPowerup(c.Param2), c.Param, true),

            _ => false
        };
    }
    
    private bool CheckWeaponOwned(Player player, int param)
    {
        if (!Id24WeaponPickupTypeLookup.TryGetValue(param, out var def))
            return false;
        return player.Inventory.Weapons.OwnsWeapon(def);
    }

    private bool CheckWeaponSelected(Player player, int param)
    {
        if (player.Weapon == null || !Id24WeaponPickupTypeLookup.TryGetValue(param, out var def))
            return false;
        return player.Weapon.Definition == def;
    }

    private bool CheckWeaponUsesAmmo(int param)
    {
        if (!Id24WeaponPickupTypeLookup.TryGetValue(param, out var def))
            return false;

        return WeaponUsesAmmo(def);
    }

    private static bool CheckSelectedWeaponUsesAmmo(Player player)
    {
        if (player.Weapon == null)
            return false;

        return WeaponUsesAmmo(player.Weapon.Definition);
    }

    private static bool WeaponUsesAmmo(EntityDefinition def)
    {
        ref var w = ref def.Properties.Weapons;
        return w.AmmoType.Length > 0 || w.AmmoType2.Length > 0;
    }

    /// <summary>
    /// Returns true when the weapon uses a distinct secondary magazine/clip ammo pool
    /// (AmmoType2 != AmmoType1) with state-driven consumption (AmmoUse == 0 and AmmoUse2 == 0),
    /// matching reloadable ZDoom/DECORATE weapons (e.g., Brutal Doom Pistol, SMG, Rifle, Shotgun, Plasma).
    /// </summary>
    public static bool HasSecondaryClipAmmo(Weapon? weapon)
    {
        if (weapon?.AmmoDefinition == null || weapon.AmmoDefinition2 == null)
            return false;

        var a1 = Inventory.GetBaseInventoryDefinition(weapon.AmmoDefinition) ?? weapon.AmmoDefinition;
        var a2 = Inventory.GetBaseInventoryDefinition(weapon.AmmoDefinition2) ?? weapon.AmmoDefinition2;
        if (ReferenceEquals(a1, a2))
            return false;

        ref var w = ref weapon.Definition.Properties.Weapons;
        return w.AmmoUse == 0 && w.AmmoUse2 == 0;
    }

    /// <summary>
    /// Returns the ammo definition for the primary "selected weapon ammo" indicator:
    /// the live clip/magazine pool for reloadable clip weapons, otherwise the primary ammo pool.
    /// </summary>
    public static EntityDefinition? GetSelectedAmmoDefinition(Player player)
    {
        var weapon = player.Weapon;
        if (weapon == null)
            return null;

        if (HasSecondaryClipAmmo(weapon))
            return weapon.AmmoDefinition2;

        return weapon.AmmoDefinition ?? weapon.Definition.Properties.Weapons.AmmoTypeDef ?? weapon.AmmoDefinition2;
    }

    private bool IsStandardId24Ammo(EntityDefinition def)
    {
        var canonical = Inventory.GetBaseInventoryDefinition(def) ?? def;
        for (int i = 0; i < 4; i++)
        {
            if (Id24AmmoTypeLookup.TryGetValue(i, out var std) && std != null)
            {
                var stdCanonical = Inventory.GetBaseInventoryDefinition(std) ?? std;
                if (ReferenceEquals(canonical, stdCanonical))
                    return true;
            }
        }
        return false;
    }

    private static int MapWeaponSlotToId24AmmoBucket(int slot) => slot switch
    {
        2 or 4 => 0,      // Bullets (2+4)
        3 => 1,           // Shells (3)
        5 or 8 => 3,      // Rockets (5)
        6 or 7 or 9 => 2, // Cells (6+7)
        _ => -1
    };

    private static int GetCustomAmmoId24Bucket(Player player, Weapon weapon, EntityDefinition weaponAmmoDef)
    {
        int slot = ResolveEffectiveWeaponSlot(player, weapon, weaponAmmoDef);
        return MapWeaponSlotToId24AmmoBucket(slot);
    }

    private static int ResolveEffectiveWeaponSlot(Player player, Weapon weapon, EntityDefinition weaponAmmoDef)
    {
        int slot = player.Inventory.Weapons.GetWeaponSlot(weapon.Definition).Slot;
        if (slot >= 0)
            return slot;

        // Dual-wield/alternate weapons not directly listed in KEYCONF setslot inherit their shared ammo's weapon slot.
        var targetCanonical = Inventory.GetBaseInventoryDefinition(weaponAmmoDef) ?? weaponAmmoDef;
        var ownedWeapons = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < ownedWeapons.Count; i++)
        {
            var other = ownedWeapons[i];
            if (other.AmmoDefinition == null)
                continue;
            var otherCanonical = Inventory.GetBaseInventoryDefinition(other.AmmoDefinition) ?? other.AmmoDefinition;
            if (!ReferenceEquals(otherCanonical, targetCanonical))
                continue;
            slot = player.Inventory.Weapons.GetWeaponSlot(other.Definition).Slot;
            if (slot >= 0)
                return slot;
        }

        return -1;
    }

    private List<EntityDefinition> GetSlot2CustomAmmoDefs(IWorld world, Player player)
    {
        var weapons = player.Inventory.Weapons;
        if (ReferenceEquals(m_cachedSlot2WeaponsRef, weapons) && m_cachedSlot2CustomAmmoDefs != null)
            return m_cachedSlot2CustomAmmoDefs;

        var candidates = new List<(int SubSlot, EntityDefinition AmmoDef)>();
        var composer = world.EntityManager.DefinitionComposer;
        var names = weapons.GetWeaponDefinitionNames();
        for (int i = 0; i < names.Count; i++)
        {
            var def = composer.GetByName(names[i]);
            if (def == null)
                continue;
            var slotInfo = weapons.GetWeaponSlot(def);
            if (slotInfo.Slot != 2)
                continue;
            var ammoDef = def.Properties.Weapons.AmmoTypeDef;
            if (ammoDef == null || IsStandardId24Ammo(ammoDef))
                continue;
            var canonical = Inventory.GetBaseInventoryDefinition(ammoDef) ?? ammoDef;
            int existingIndex = -1;
            for (int j = 0; j < candidates.Count; j++)
            {
                var existingCanonical = Inventory.GetBaseInventoryDefinition(candidates[j].AmmoDef) ?? candidates[j].AmmoDef;
                if (ReferenceEquals(existingCanonical, canonical))
                {
                    existingIndex = j;
                    break;
                }
            }
            if (existingIndex < 0)
                candidates.Add((slotInfo.SubSlot, ammoDef));
            else if (slotInfo.SubSlot < candidates[existingIndex].SubSlot)
                candidates[existingIndex] = (slotInfo.SubSlot, ammoDef);
        }

        candidates.Sort((a, b) => a.SubSlot.CompareTo(b.SubSlot));
        var list = new List<EntityDefinition>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
            list.Add(candidates[i].AmmoDef);

        m_cachedSlot2WeaponsRef = weapons;
        m_cachedSlot2CustomAmmoDefs = list;
        return list;
    }

    private static bool PlayerHasRelevantSlot2Ammo(Player player, EntityDefinition ammoDef)
    {
        if (player.Inventory.Amount(ammoDef) > 0)
            return true;

        var targetCanonical = Inventory.GetBaseInventoryDefinition(ammoDef) ?? ammoDef;
        var ownedWeapons = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < ownedWeapons.Count; i++)
        {
            var owned = ownedWeapons[i];
            if (player.Inventory.Weapons.GetWeaponSlot(owned.Definition).Slot != 2)
                continue;
            var ownedAmmoDef = owned.AmmoDefinition ?? owned.Definition.Properties.Weapons.AmmoTypeDef;
            if (ownedAmmoDef == null)
                continue;
            var ownedCanonical = Inventory.GetBaseInventoryDefinition(ownedAmmoDef) ?? ownedAmmoDef;
            if (ReferenceEquals(ownedCanonical, targetCanonical))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the distinct reserve ammo definition for Slot 2 when Slot 2 weapons use a different
    /// bullet pool than standard ID24 Bullets / Slot 4 (e.g., Brutal Doom Clip1 for Pistol/SMG or
    /// Mauser9mm for MP40 vs Clip2 for Rifle/Minigun). Returns null for Vanilla Doom, Doom EXP,
    /// and mods where Slot 2 and Slot 4 share the same bullet ammo pool.
    /// </summary>
    public EntityDefinition? ResolveSeparateSlot2AmmoDef(IWorld world, Player player)
    {
        var weapons = player.Inventory.Weapons;
        var weapon = player.Weapon;
        if (weapon != null)
        {
            var weaponAmmoDef = weapon.AmmoDefinition ?? weapon.Definition.Properties.Weapons.AmmoTypeDef;
            if (weaponAmmoDef != null && !IsStandardId24Ammo(weaponAmmoDef) &&
                ResolveEffectiveWeaponSlot(player, weapon, weaponAmmoDef) == 2)
            {
                m_lastSlot2WeaponsRef = weapons;
                m_lastSlot2CustomAmmoDef = weaponAmmoDef;
                return weaponAmmoDef;
            }
        }

        if (m_lastSlot2CustomAmmoDef != null &&
            ReferenceEquals(m_lastSlot2WeaponsRef, weapons) &&
            PlayerHasRelevantSlot2Ammo(player, m_lastSlot2CustomAmmoDef))
        {
            return m_lastSlot2CustomAmmoDef;
        }

        EntityDefinition? bestOwnedAmmo = null;
        int bestSubSlot = int.MaxValue;
        var ownedWeapons = weapons.GetOwnedWeapons();
        for (int i = 0; i < ownedWeapons.Count; i++)
        {
            var owned = ownedWeapons[i];
            var slotInfo = weapons.GetWeaponSlot(owned.Definition);
            if (slotInfo.Slot != 2)
                continue;
            var ownedAmmoDef = owned.AmmoDefinition ?? owned.Definition.Properties.Weapons.AmmoTypeDef;
            if (ownedAmmoDef != null && !IsStandardId24Ammo(ownedAmmoDef) && slotInfo.SubSlot < bestSubSlot)
            {
                bestSubSlot = slotInfo.SubSlot;
                bestOwnedAmmo = ownedAmmoDef;
            }
        }

        if (bestOwnedAmmo != null)
            return bestOwnedAmmo;

        var slot2Defs = GetSlot2CustomAmmoDefs(world, player);
        for (int i = 0; i < slot2Defs.Count; i++)
        {
            if (player.Inventory.Amount(slot2Defs[i]) > 0)
                return slot2Defs[i];
        }

        return null;
    }

    public static bool IsWeaponUsingAmmoDef(Player player, EntityDefinition? ammoDef)
    {
        if (ammoDef == null || player.Weapon == null)
            return false;
        var weaponAmmoDef = player.Weapon.AmmoDefinition ?? player.Weapon.Definition.Properties.Weapons.AmmoTypeDef;
        if (weaponAmmoDef == null)
            return false;
        var a = Inventory.GetBaseInventoryDefinition(ammoDef) ?? ammoDef;
        var b = Inventory.GetBaseInventoryDefinition(weaponAmmoDef) ?? weaponAmmoDef;
        return ReferenceEquals(a, b);
    }

    private static bool PlayerOwnsWeaponInSlotWithAmmo(Player player, int slot, EntityDefinition ammoDef)
    {
        var targetCanonical = Inventory.GetBaseInventoryDefinition(ammoDef) ?? ammoDef;
        var weapons = player.Inventory.Weapons;
        var ownedWeapons = weapons.GetOwnedWeapons();
        for (int i = 0; i < ownedWeapons.Count; i++)
        {
            var owned = ownedWeapons[i];
            var ownedAmmoDef = owned.AmmoDefinition ?? owned.Definition.Properties.Weapons.AmmoTypeDef;
            if (ownedAmmoDef == null)
                continue;
            if (ResolveEffectiveWeaponSlot(player, owned, ownedAmmoDef) != slot)
                continue;
            var ownedCanonical = Inventory.GetBaseInventoryDefinition(ownedAmmoDef) ?? ownedAmmoDef;
            if (ReferenceEquals(ownedCanonical, targetCanonical))
                return true;
        }

        return false;
    }

    private EntityDefinition? ResolveOwnedCustomAmmoForSlot(Player player, int slot)
    {
        var weapons = player.Inventory.Weapons;
        var weapon = player.Weapon;
        if (weapon != null)
        {
            var weaponAmmoDef = weapon.AmmoDefinition ?? weapon.Definition.Properties.Weapons.AmmoTypeDef;
            if (weaponAmmoDef != null && !IsStandardId24Ammo(weaponAmmoDef) &&
                ResolveEffectiveWeaponSlot(player, weapon, weaponAmmoDef) == slot)
            {
                m_lastExtraSlotAmmoDefs[slot] = weaponAmmoDef;
                return weaponAmmoDef;
            }
        }

        var cached = m_lastExtraSlotAmmoDefs[slot];
        if (cached != null && PlayerOwnsWeaponInSlotWithAmmo(player, slot, cached))
            return cached;

        EntityDefinition? bestOwnedAmmo = null;
        int bestSubSlot = int.MinValue;
        var ownedWeapons = weapons.GetOwnedWeapons();
        for (int i = 0; i < ownedWeapons.Count; i++)
        {
            var owned = ownedWeapons[i];
            var ownedAmmoDef = owned.AmmoDefinition ?? owned.Definition.Properties.Weapons.AmmoTypeDef;
            if (ownedAmmoDef == null || IsStandardId24Ammo(ownedAmmoDef))
                continue;

            var slotInfo = weapons.GetWeaponSlot(owned.Definition);
            int effectiveSlot = slotInfo.Slot >= 0 ? slotInfo.Slot : ResolveEffectiveWeaponSlot(player, owned, ownedAmmoDef);
            if (effectiveSlot != slot)
                continue;

            int subSlot = slotInfo.Slot >= 0 ? slotInfo.SubSlot : -1;
            if (subSlot > bestSubSlot)
            {
                bestSubSlot = subSlot;
                bestOwnedAmmo = ownedAmmoDef;
            }
        }

        return bestOwnedAmmo;
    }

    /// <summary>
    /// Populates dedicated custom reserve ammo rows for owned higher weapon slots (Slots 8 and 9,
    /// e.g., Brutal Doom's HellishMissileLauncher MiniHellRocketAmmo in Slot 8 and FlameCannon Gas /
    /// HandGrenades GrenadeAmmo in Slot 9, or ID24 Incinerator Fuel) that do not fit into the four
    /// standard ID24 ammo rows. Deduplicates shared ammo pools across slots.
    /// </summary>
    public void ResolveExtraSlotAmmoRows(Player player, List<(int Slot, EntityDefinition AmmoDef)> rows)
    {
        rows.Clear();
        var weapons = player.Inventory.Weapons;
        if (!ReferenceEquals(m_lastExtraSlotWeaponsRef, weapons))
        {
            Array.Clear(m_lastExtraSlotAmmoDefs);
            m_lastExtraSlotWeaponsRef = weapons;
        }

        for (int slot = 8; slot <= 9; slot++)
        {
            var ammoDef = ResolveOwnedCustomAmmoForSlot(player, slot);
            if (ammoDef == null)
                continue;

            var canonical = Inventory.GetBaseInventoryDefinition(ammoDef) ?? ammoDef;
            bool duplicate = false;
            for (int i = 0; i < rows.Count; i++)
            {
                var existingCanonical = Inventory.GetBaseInventoryDefinition(rows[i].AmmoDef) ?? rows[i].AmmoDef;
                if (ReferenceEquals(existingCanonical, canonical))
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
                rows.Add((slot, ammoDef));
        }
    }

    /// <summary>
    /// Resolves the ammo definition represented by an ID24 ammo slot (0=Bullets, 1=Shells, 2=Cells, 3=Rockets).
    /// When the active weapon uses a custom reserve ammo class (e.g., Brutal Doom's Clip1 for Pistol/SMG or
    /// Mauser9mm for MP40), maps it into that weapon's slot row unless a dedicated custom row is already shown.
    /// </summary>
    public EntityDefinition? ResolveAmmoDefForId24Type(Player player, int id24AmmoIndex)
    {
        var weapon = player.Weapon;
        var weaponAmmoDef = weapon?.AmmoDefinition ?? weapon?.Definition.Properties.Weapons.AmmoTypeDef;
        if (weapon != null && weaponAmmoDef != null && !IsStandardId24Ammo(weaponAmmoDef))
        {
            int effectiveSlot = ResolveEffectiveWeaponSlot(player, weapon, weaponAmmoDef);
            bool hasDedicatedRow = (SeparateSlot2AmmoRowActive && id24AmmoIndex == 0 && effectiveSlot == 2) ||
                (effectiveSlot >= 0 && effectiveSlot < 31 && (SeparateExtraAmmoSlotMask & (1 << effectiveSlot)) != 0);
            if (!hasDedicatedRow && MapWeaponSlotToId24AmmoBucket(effectiveSlot) == id24AmmoIndex)
                return weaponAmmoDef;
        }

        return Id24AmmoTypeLookup.TryGetValue(id24AmmoIndex, out var stdDef) ? stdDef : null;
    }

    private bool CheckAmmoMatch(Player player, int param)
    {
        var weapon = player.Weapon;
        if (weapon == null)
            return false;
        var ammoDefFromParam = ResolveAmmoDefForId24Type(player, param);
        if (ammoDefFromParam == null)
            return false;
        var weaponAmmoDef = weapon.AmmoDefinition ?? weapon.Definition.Properties.Weapons.AmmoTypeDef;
        if (weaponAmmoDef == null)
            return false;

        var a = Inventory.GetBaseInventoryDefinition(ammoDefFromParam) ?? ammoDefFromParam;
        var b = Inventory.GetBaseInventoryDefinition(weaponAmmoDef) ?? weaponAmmoDef;
        return ReferenceEquals(a, b);
    }

    private static bool CheckSlotOwned(Player player, int slot)
    {
        return player.Inventory.Weapons.HasWeaponSlot(slot);
    }

    private static bool CheckSlotSelected(Player player, int slot)
    {
        if (player.Weapon == null)
            return false;

        return player.Inventory.Weapons.GetWeaponSlot(player.Weapon.Definition).Slot == slot;
    }

    private bool CheckItemOwned(Player player, int param)
    {
        PowerupType? pType = param switch
        {
            16 => PowerupType.ComputerAreaMap,
            17 => PowerupType.LightAmp,
            18 => PowerupType.Strength,
            19 => PowerupType.Invisibility,
            20 => PowerupType.IronFeet,
            21 => PowerupType.Invulnerable,
            _ => null
        };

        if (pType.HasValue)
            return player.Inventory.IsPowerupActive(pType.Value);

        if (!Id24PickupTypeLookup.TryGetValue(param, out var def))
            return false;

        if (player.Inventory.HasItem(def))
            return true;
        if (player.ArmorDefinition != null && player.ArmorDefinition.IsType(def.Name))
            return true;
        if (player.Weapon != null && player.Weapon.Definition == def)
            return true;

        return false;
    }

    private static bool CheckGameVersion(GameConfDefinition? gameConf, int param, bool greaterEqual)
    {
        int currentIndex = GameConfConstants.ValidExecutables.Length - 1; 
        if (gameConf?.Data?.Executable != null)
        {
            currentIndex = Array.IndexOf(GameConfConstants.ValidExecutables, gameConf.Data.Executable);
            if (currentIndex == -1)
                return false;
        }
        return greaterEqual ? currentIndex >= param : currentIndex < param;
    }

    private static bool CheckSessionType(IWorld world, int param, bool equals)
    {
        int currentType = 0; // Single Player
        if (world.WorldType == WorldType.Deathmatch)
            currentType = 2;
        else if (world.WorldType == WorldType.Cooperative)
            currentType = 1;
        return equals ? (currentType == param) : (currentType != param);
    }

    private static bool CheckGameMode(GameConfDefinition? gameConf, int param, bool equals)
    {
        if (gameConf?.Data?.Mode == null)
            return false;
        int currentIndex = Array.IndexOf(GameConfConstants.ValidModes, gameConf.Data.Mode);
        if (currentIndex == -1)
            return false;
        return equals ? (currentIndex == param) : (currentIndex != param);
    }

    private static bool CheckHudMode(StatusBarContext context, int param)
    {
        int mode = context.IsCompact ? 1 : 0;
        return mode == param;
    }
    
    private static bool CheckAutomap(StatusBarContext context, int param)
    {
        bool visible = context.AutomapVisible;
        if ((param & 0x01) != 0 && visible)
            return true;
        if ((param & 0x04) != 0 && !visible)
            return true;
        if ((param & 0x02) != 0 && visible)
            return true; 
        return false;
    }

    private static bool CheckHealthPercent(Player player, int param, bool greaterEqual)
    {
        int percent = (int)(player.Health / 100.0f * 100);
        return greaterEqual ? percent >= param : percent < param;
    }

    private static bool CheckArmorPercent(Player player, int param, bool greaterEqual)
    {
        var max = 100;
        if (player.ArmorProperties != null)
            max = player.ArmorProperties.Armor.SaveAmount;

        var percent = (int)(player.Armor / (float)max * 100);
        return greaterEqual ? percent >= param : percent < param;
    }

    private static bool CheckSelectedAmmo(Player player, int param, bool greaterEqual)
    {
        var ammoDef = GetSelectedAmmoDefinition(player);
        if (ammoDef == null)
            return false;

        int amount = player.Inventory.Amount(ammoDef);
        return greaterEqual ? amount >= param : amount < param;
    }

    private static bool CheckSelectedAmmoPercent(Player player, bool hasBackPack, int param, bool greaterEqual)
    {
        var ammoDef = GetSelectedAmmoDefinition(player);
        if (ammoDef == null)
            return false;

        int amount = player.Inventory.Amount(ammoDef);
        int max = GetMaxAmount(player, ammoDef, hasBackPack);
        if (max == 0)
            return false;

        int percent = (int)(amount / (float)max * 100);
        return greaterEqual ? percent >= param : percent < param;
    }

    private bool CheckAmmoAmount(Player player, int ammoTypeIndex, int val, bool greaterEqual)
    {
        var def = ResolveAmmoDefForId24Type(player, ammoTypeIndex);
        if (def == null)
            return false;

        int amount = player.Inventory.Amount(def);
        return greaterEqual ? amount >= val : amount < val;
    }

    private bool CheckAmmoPercent(Player player, bool hasBackPack, int ammoTypeIndex, int val, bool greaterEqual)
    {
        var def = ResolveAmmoDefForId24Type(player, ammoTypeIndex);
        if (def == null)
            return false;

        int amount = player.Inventory.Amount(def);
        int max = GetMaxAmount(player, def, hasBackPack);
        if (max == 0)
            return false;

        int percent = (int)((amount / (float)max) * 100);
        return greaterEqual ? percent >= val : percent < val;
    }

    private static bool CheckWidescreen(StatusBarContext context, int param)
    {
        return (param == 1) == context.Widescreen;
    }

    private static bool CheckEpisode(IWorld world, int param)
    {
        var mapName = world.MapInfo.MapName;
        if (mapName.Length >= 2 && char.ToUpperInvariant(mapName[0]) == 'E' && char.IsDigit(mapName[1]))
        {
            if (int.TryParse(mapName.AsSpan(1, 1), out int ep))
            {
                return ep == param;
            }
        }
        return param == 1;
    }

    private static bool CheckLevel(IWorld world, int param, bool greaterEqual)
    {
        return greaterEqual ? world.MapInfo.LevelNumber >= param : world.MapInfo.LevelNumber < param;
    }
    
    private static bool CheckWidgetEnabled(IWorld world, Player player, int param, string? paramString)
    {
        if (!string.IsNullOrEmpty(paramString))
        {
            var config = world.Config.Hud;
            if (paramString.EqualsIgnoreCase("stat_totals") || paramString.EqualsIgnoreCase("time"))
                return config.ShowStats.Value;
            else if (paramString.EqualsIgnoreCase("coordinates"))
                return player.Cheats.IsCheatActive(Cheats.CheatType.ShowPosition);
            else if (paramString.EqualsIgnoreCase("fps_counter"))
                return config.ShowFPS.Value;

            return true;
        }

        var cfg = world.Config.Hud;
        return param switch
        {
            0 => cfg.ShowStats.Value,
            1 => cfg.ShowStats.Value,
            2 => player.Cheats.IsCheatActive(Cheats.CheatType.ShowPosition),
            3 => cfg.ShowFPS.Value,
            _ => true 
        };
    }

    private static bool CheckPatchEmpty(StatusBarContext context, string? patch, bool empty)
    {
        if (string.IsNullOrEmpty(patch))
            return empty;
        var hasImage = context.World.ArchiveCollection.ImageRetriever.Get(patch, ResourceNamespace.Global) != null;
        return empty ? !hasImage : hasImage;
    }

    private static bool CheckStatPercent(int current, int total, int target, bool ge)
    {
        if (total <= 0)
            return ge ? 100 >= target : 100 < target;

        int pct = (current * 100) / total;
        return ge ? pct >= target : pct < target;
    }

    private static bool CheckPowerupDuration(Player player, PowerupType type, int seconds, bool ge)
    {
        if (type == PowerupType.None)
            return false;

        if (type == PowerupType.Strength || type == PowerupType.ComputerAreaMap)
        {
            int val = player.Inventory.IsPowerupActive(type) ? 1 : 0;
            return ge ? val >= seconds : val < seconds;
        }

        var p = player.Inventory.GetPowerup(type);
        int currentTicks = p?.Ticks ?? 0;
        int targetTicks = seconds * 35;
        return ge ? currentTicks >= targetTicks : currentTicks < targetTicks;
    }

    private static bool CheckPowerupPercent(Player player, PowerupType type, int targetPct, bool ge)
    {
        if (type == PowerupType.None)
            return false;

        if (type == PowerupType.Strength || type == PowerupType.ComputerAreaMap)
        {
            int binaryPct = player.Inventory.IsPowerupActive(type) ? 100 : 0;
            return ge ? binaryPct >= targetPct : binaryPct < targetPct;
        }

        var p = player.Inventory.GetPowerup(type);
        if (p == null)
            return ge ? 0 >= targetPct : 0 < targetPct;

        int maxTicks = PowerupBase.ComputeDurationTics(p.PowerupDefinition, p.GiverDefinition);
        if (maxTicks <= 0)
        {
            maxTicks = type switch
            {
                PowerupType.Invulnerable => 1050,
                PowerupType.Invisibility => 2100,
                PowerupType.IronFeet => 2100,
                PowerupType.LightAmp => 4200,
                _ => 1050
            };
        }

        int durationPct = Math.Clamp((int)((p.Ticks * 100L) / maxTicks), 0, 100);
        return ge ? durationPct >= targetPct : durationPct < targetPct;
    }

    private static int GetMaxAmount(Player player, EntityDefinition def, bool hasBackPack)
    {
        if (def.IsType(Inventory.AmmoClassName))
            return player.GetAmmoCapacity(def);

        var baseDef = Inventory.GetBaseInventoryDefinition(def);
        if (baseDef != null)
            def = baseDef;

        int max = def.Properties.Inventory.MaxAmount;
        if (hasBackPack && def.IsAmmo && def.Properties.Ammo.BackpackMaxAmount > max)
            max = def.Properties.Ammo.BackpackMaxAmount;
        return max;
    }
    
    private static PowerupType MapSbarPowerup(int sbarIndex)
    {
        return sbarIndex switch
        {
            0 => PowerupType.Invulnerable,
            1 => PowerupType.Strength,
            2 => PowerupType.Invisibility,
            3 => PowerupType.IronFeet,
            4 => PowerupType.ComputerAreaMap,
            5 => PowerupType.LightAmp,
            _ => PowerupType.None
        };
    }
}