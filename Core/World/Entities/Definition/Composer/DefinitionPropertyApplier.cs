using System.Collections.Generic;
using Helion.Resources.Definitions.Decorate.Properties;
using Helion.Resources.Definitions.Decorate.Properties.Enums;

namespace Helion.World.Entities.Definition.Composer;

public static class DefinitionPropertyApplier
{
    public static void Apply(EntityDefinition definition, ActorProperties properties)
    {
        if (definition.IsType(EntityDefinitionType.Inventory))
            definition.Flags.SetSpecial();

        if (properties.ProjectilePassHeight != null)
            definition.Properties.ProjectilePassHeight = properties.ProjectilePassHeight.Value;

        if (properties.Alpha != null)
            definition.Properties.Alpha = properties.Alpha.Value;

        if (properties.Scale != null)
        {
            definition.Properties.Scale = properties.Scale.Value;
            definition.Properties.ScaleX = null;
            definition.Properties.ScaleY = null;
        }
        if (properties.XScale != null)
            definition.Properties.ScaleX = properties.XScale.Value;
        if (properties.YScale != null)
            definition.Properties.ScaleY = properties.YScale.Value;

        if (properties.BounceType != null)
            definition.ApplyBounceType(properties.BounceType.Value);
        if (properties.BounceFactor != null)
            definition.Properties.BounceFactor = properties.BounceFactor.Value;
        if (properties.WallBounceFactor != null)
            definition.Properties.WallBounceFactor = properties.WallBounceFactor.Value;
        if (properties.BounceCount != null)
            definition.Properties.BounceCount = properties.BounceCount.Value;
        if (properties.BounceSound != null)
            definition.Properties.BounceSound = properties.BounceSound;
        if (properties.WallBounceSound != null)
            definition.Properties.WallBounceSound = properties.WallBounceSound;

        if (properties.Damage.Value != null)
        {
            definition.Properties.Damage.Value = properties.Damage.Value.Value;
            definition.Properties.Damage.Exact = properties.Damage.Exact ?? false;
        }

        if (properties.DamageType != null)
            definition.Properties.DamageType = properties.DamageType;

        if (properties.DamageFactor != null)
        {
            if (string.IsNullOrEmpty(properties.DamageFactor.Value.Type))
            {
                definition.Properties.DamageFactor = properties.DamageFactor.Value.Value;
            }
            else
            {
                definition.Properties.DamageFactors ??= new(System.StringComparer.OrdinalIgnoreCase);
                definition.Properties.DamageFactors[properties.DamageFactor.Value.Type] = properties.DamageFactor.Value.Value;
            }
        }

        if (properties.DamageFactors != null)
        {
            definition.Properties.DamageFactors ??= new(System.StringComparer.OrdinalIgnoreCase);
            foreach (var kv in properties.DamageFactors)
                definition.Properties.DamageFactors[kv.Key] = kv.Value;
        }

        if (properties.ExplosionDamage != null)
            definition.Properties.ExplosionDamage = properties.ExplosionDamage.Value;
        if (properties.ExplosionRadius != null)
            definition.Properties.ExplosionRadius = properties.ExplosionRadius.Value;

        if (properties.Health != null)
            definition.Properties.Health = properties.Health.Value;

        if (properties.Height != null)
            definition.Properties.Height = properties.Height.Value;

        if (properties.Inventory.Amount != null)
            definition.Properties.Inventory.Amount = properties.Inventory.Amount.Value;

        if (properties.Inventory.MaxAmount != null)
            definition.Properties.Inventory.MaxAmount = properties.Inventory.MaxAmount.Value;

        if (properties.Inventory.PickupSound != null)
            definition.Properties.Inventory.PickupSound = properties.Inventory.PickupSound;

        if (properties.Inventory.PickupMessage != null)
            definition.Properties.Inventory.PickupMessage = properties.Inventory.PickupMessage;

        if (properties.Inventory.Icon != null)
            definition.Properties.Inventory.Icon = properties.Inventory.Icon;

        if (properties.Armor.SaveAmount.HasValue)
            definition.Properties.Armor.SaveAmount = properties.Armor.SaveAmount.Value;

        if (properties.Armor.MaxSaveAmount.HasValue)
            definition.Properties.Armor.MaxSaveAmount = properties.Armor.MaxSaveAmount.Value;

        if (properties.Armor.SavePercent.HasValue)
            definition.Properties.Armor.SavePercent = properties.Armor.SavePercent.Value;

        if (properties.MaxStepHeight != null)
            definition.Properties.MaxStepHeight = properties.MaxStepHeight.Value;

        if (properties.PainChance != null)
        {
            if (string.IsNullOrEmpty(properties.PainChance.Value.Type))
            {
                definition.Properties.PainChance = (int)properties.PainChance.Value.Value;
            }
            else
            {
                definition.Properties.PainChances ??= new(System.StringComparer.OrdinalIgnoreCase);
                definition.Properties.PainChances[properties.PainChance.Value.Type] = (int)properties.PainChance.Value.Value;
            }
        }

        if (properties.PainChances != null)
        {
            definition.Properties.PainChances ??= new(System.StringComparer.OrdinalIgnoreCase);
            foreach (var kv in properties.PainChances)
                definition.Properties.PainChances[kv.Key] = kv.Value;
        }

        if (properties.ProjectileKickBack != null)
            definition.Properties.ProjectileKickBack = properties.ProjectileKickBack.Value;

        if (properties.Radius != null)
            definition.Properties.Radius = properties.Radius.Value;

        if (properties.Speed != null)
        {
            definition.Properties.MonsterMovementSpeed = properties.Speed.Value;
            definition.Properties.MissileMovementSpeed = properties.Speed.Value;
        }

        if (properties.FastSpeed != null)
            definition.Properties.FastSpeed = properties.FastSpeed.Value;

        if (properties.Mass != null)
            definition.Properties.Mass = properties.Mass.Value;

        if (properties.MeleeRange != null)
            definition.Properties.MeleeRange = properties.MeleeRange.Value;

        if (properties.MeleeDamage != null)
            definition.Properties.MeleeDamage = properties.MeleeDamage.Value;

        if (properties.MeleeThreshold.HasValue)
            definition.Properties.MeleeThreshold = properties.MeleeThreshold.Value;

        if (properties.MaxTargetRange.HasValue)
            definition.Properties.MaxTargetRange = properties.MaxTargetRange.Value;

        if (properties.MinMissileChance.HasValue)
            definition.Properties.MinMissileChance = properties.MinMissileChance.Value;

        if (properties.ReactionTime.HasValue)
            definition.Properties.ReactionTime = properties.ReactionTime.Value;

        if (properties.Threshold.HasValue)
            definition.Properties.Threshold = properties.Threshold.Value;

        if (properties.DefThreshold.HasValue)
            definition.Properties.DefThreshold = properties.DefThreshold.Value;

        if (properties.DeathSound != null)
            definition.Properties.DeathSound = properties.DeathSound;

        if (properties.PainSound != null)
            definition.Properties.PainSound = properties.PainSound;

        if (properties.SeeSound != null)
            definition.Properties.SeeSound = properties.SeeSound;

        if (properties.AttackSound != null)
            definition.Properties.AttackSound = properties.AttackSound;

        if (properties.MeleeSound != null)
            definition.Properties.MeleeSound = properties.MeleeSound;

        if (properties.ActiveSound != null)
            definition.Properties.ActiveSound = properties.ActiveSound;

        if (properties.HitObituary != null)
            definition.Properties.HitObituary = properties.HitObituary;
        if (properties.Obituary != null)
            definition.Properties.Obituary = properties.Obituary;
        if (properties.Tag != null)
            definition.Properties.Tag = properties.Tag;
        if (properties.Gravity != null)
            definition.Properties.Gravity = properties.Gravity.Value;
        if (properties.Species != null)
            definition.Properties.Species = properties.Species;

        if (properties.HealthProperty.LowMessage != null && properties.HealthProperty.LowMessageHealth.HasValue)
        {
            definition.Properties.HealthProperty = new Properties.Components.HealthProperty()
            {
                LowMessage = properties.HealthProperty.LowMessage,
                LowMessageHealth = properties.HealthProperty.LowMessageHealth.Value
            };
        }

        if (properties.DropItem.ClassName != null)
        {
            if (properties.DropItem.ClassName.Equals("none", System.StringComparison.OrdinalIgnoreCase))
            {
                definition.Properties.DropItem = null;
            }
            else
            {
                byte probability = properties.DropItem.Probability ?? Properties.Components.DropItemProperty.DefaultProbability;
                int amount = properties.DropItem.Amount ?? Properties.Components.DropItemProperty.DefaultAmount;
                definition.Properties.DropItem = new Properties.Components.DropItemProperty(properties.DropItem.ClassName,
                    probability, amount);
            }
        }

        if (properties.DropItems is { Count: > 0 })
        {
            var dropList = new List<Properties.Components.DropItemProperty>(properties.DropItems.Count);
            foreach (var item in properties.DropItems)
            {
                if (string.IsNullOrEmpty(item.ClassName) || item.ClassName.Equals("none", System.StringComparison.OrdinalIgnoreCase))
                    continue;
                byte probability = item.Probability ?? Properties.Components.DropItemProperty.DefaultProbability;
                int amount = item.Amount ?? Properties.Components.DropItemProperty.DefaultAmount;
                dropList.Add(new Properties.Components.DropItemProperty(item.ClassName, probability, amount));
            }
            definition.Properties.DropItems = dropList.Count > 0 ? dropList : null;
        }

        if (properties.Weapons.AmmoType != null)
        {
            definition.Properties.Weapons.AmmoType = properties.Weapons.AmmoType;
            if (properties.Weapons.AmmoType1 == null)
                definition.Properties.Weapons.AmmoType1 = properties.Weapons.AmmoType;
        }
        if (properties.Weapons.AmmoType1 != null)
        {
            definition.Properties.Weapons.AmmoType1 = properties.Weapons.AmmoType1;
            if (properties.Weapons.AmmoType == null)
                definition.Properties.Weapons.AmmoType = properties.Weapons.AmmoType1;
        }
        if (properties.Weapons.AmmoType2 != null)
            definition.Properties.Weapons.AmmoType2 = properties.Weapons.AmmoType2;

        if (properties.Weapons.AmmoUse.HasValue)
            definition.Properties.Weapons.AmmoUse = properties.Weapons.AmmoUse.Value;
        if (properties.Weapons.AmmoUse1.HasValue)
        {
            definition.Properties.Weapons.AmmoUse1 = properties.Weapons.AmmoUse1.Value;
            if (!properties.Weapons.AmmoUse.HasValue)
                definition.Properties.Weapons.AmmoUse = properties.Weapons.AmmoUse1.Value;
        }
        if (properties.Weapons.AmmoUse2.HasValue)
            definition.Properties.Weapons.AmmoUse2 = properties.Weapons.AmmoUse2.Value;

        if (properties.Weapons.AmmoGive.HasValue)
            definition.Properties.Weapons.AmmoGive = properties.Weapons.AmmoGive.Value;
        if (properties.Weapons.AmmoGive1.HasValue)
        {
            definition.Properties.Weapons.AmmoGive1 = properties.Weapons.AmmoGive1.Value;
            if (!properties.Weapons.AmmoGive.HasValue)
                definition.Properties.Weapons.AmmoGive = properties.Weapons.AmmoGive1.Value;
        }
        if (properties.Weapons.AmmoGive2.HasValue)
            definition.Properties.Weapons.AmmoGive2 = properties.Weapons.AmmoGive2.Value;

        if (properties.Weapons.SelectionOrder.HasValue)
            definition.Properties.Weapons.SelectionOrder = properties.Weapons.SelectionOrder.Value;
        if (properties.Weapons.SlotNumber.HasValue)
            definition.Properties.Weapons.SlotNumber = properties.Weapons.SlotNumber.Value;
        if (properties.Weapons.SlotPriority.HasValue)
            definition.Properties.Weapons.SlotPriority = properties.Weapons.SlotPriority.Value;
        if (properties.Weapons.ReadySound != null)
            definition.Properties.Weapons.ReadySound = properties.Weapons.ReadySound;
        if (properties.Weapons.UpSound != null)
            definition.Properties.Weapons.UpSound = properties.Weapons.UpSound;
        if (properties.Weapons.KickBack != null)
            definition.Properties.Weapons.KickBack = properties.Weapons.KickBack.Value;
        if (properties.Weapons.Crosshair.HasValue)
            definition.Properties.Weapons.Crosshair = properties.Weapons.Crosshair.Value;

        if (properties.Ammo.BackpackAmount.HasValue)
            definition.Properties.Ammo.BackpackAmount = properties.Ammo.BackpackAmount.Value;
        if (properties.Ammo.BackpackMaxAmount.HasValue)
            definition.Properties.Ammo.BackpackMaxAmount = properties.Ammo.BackpackMaxAmount.Value;
        if (properties.Ammo.DropAmount.HasValue)
            definition.Properties.Ammo.DropAmount = properties.Ammo.DropAmount.Value;

        if (properties.Powerup.Color != null)
        {
            definition.Properties.Powerup.Color = new Properties.Components.PowerupColor(properties.Powerup.Color.Color);
            if (properties.Powerup.Color.Alpha.HasValue)
                definition.Properties.Powerup.Color.Alpha = properties.Powerup.Color.Alpha.Value;
            definition.Properties.Powerup.Colormap = null;
        }
        if (properties.Powerup.Colormap != null)
        {
            definition.Properties.Powerup.Colormap = new Properties.Components.PowerupColorMap(properties.Powerup.Colormap.Destination);
            if (properties.Powerup.Colormap.Source.HasValue)
                definition.Properties.Powerup.Colormap.Source = properties.Powerup.Colormap.Source.Value;
            definition.Properties.Powerup.Color = null;
        }
        if (properties.Powerup.Duration.HasValue)
            definition.Properties.Powerup.Duration = properties.Powerup.Duration.Value;
        if (properties.Powerup.Mode.HasValue)
            definition.Properties.Powerup.Mode = properties.Powerup.Mode.Value;
        if (properties.Powerup.Strength.HasValue)
            definition.Properties.Powerup.Strength = properties.Powerup.Strength.Value;
        if (properties.Powerup.Type != null)
            definition.Properties.Powerup.Type = properties.Powerup.Type;

        if (properties.Player.DisplayName != null)
            definition.Properties.Player.DisplayName = properties.Player.DisplayName;
        if (properties.Player.CrouchSprite != null)
            definition.Properties.Player.CrouchSprite = properties.Player.CrouchSprite;
        if (properties.Player.Face != null)
            definition.Properties.Player.Face = properties.Player.Face;
        if (properties.Player.SoundClass != null)
            definition.Properties.Player.SoundClass = properties.Player.SoundClass;
        if (properties.Player.RunHealth.HasValue)
            definition.Properties.Player.RunHealth = properties.Player.RunHealth.Value;
        if (properties.Player.MaxHealth.HasValue)
            definition.Properties.Player.MaxHealth = properties.Player.MaxHealth.Value;
        if (properties.Player.JumpZ.HasValue)
            definition.Properties.Player.JumpZ = properties.Player.JumpZ.Value;
        if (properties.Player.ViewHeight.HasValue)
            definition.Properties.Player.ViewHeight = properties.Player.ViewHeight.Value;
        if (properties.Player.AttackZOffset.HasValue)
            definition.Properties.Player.AttackZOffset = properties.Player.AttackZOffset.Value;
        if (properties.Player.MorphWeapon != null)
            definition.Properties.Player.MorphWeapon = properties.Player.MorphWeapon;
        if (properties.Player.MugShotMaxHealth.HasValue)
            definition.Properties.Player.MugShotMaxHealth = properties.Player.MugShotMaxHealth.Value;
        if (properties.Player.ForwardMove != null)
            definition.Properties.Player.ForwardMove = new Properties.Components.PlayerMoveProperty(properties.Player.ForwardMove.Walk, properties.Player.ForwardMove.Run);
        if (properties.Player.SideMove != null)
            definition.Properties.Player.SideMove = new Properties.Components.PlayerMoveProperty(properties.Player.SideMove.Walk, properties.Player.SideMove.Run);

        if (properties.MorphProjectile.Duration.HasValue)
            definition.Properties.MorphProjectile.DurationTicks = properties.MorphProjectile.Duration.Value;
        if (properties.MorphProjectile.MonsterClass != null)
            definition.Properties.MorphProjectile.MonsterClass = properties.MorphProjectile.MonsterClass;
        if (properties.MorphProjectile.MorphStyle.HasValue)
            definition.Properties.MorphProjectile.MorphStyle = properties.MorphProjectile.MorphStyle.Value;
        if (properties.MorphProjectile.MorphFlash != null)
            definition.Properties.MorphProjectile.MorphFlash = properties.MorphProjectile.MorphFlash;
        if (properties.MorphProjectile.PlayerClass != null)
            definition.Properties.MorphProjectile.PlayerClass = properties.MorphProjectile.PlayerClass;
        if (properties.MorphProjectile.UnmorphFlash != null)
            definition.Properties.MorphProjectile.UnmorphFlash = properties.MorphProjectile.UnmorphFlash;

        if (properties.Player.StartItem != null)
        {
            // ZDoom DECORATE semantics: declaring Player.StartItem on a subclass replaces inherited start items.
            definition.Properties.Player.StartItem.Clear();
            foreach (var startItem in properties.Player.StartItem)
                definition.Properties.Player.StartItem.Add(new Properties.Components.PlayerStartItem(startItem.Name, startItem.Amount ?? 0));
        }

        if (properties.WeaponSlot != null)
        {
            foreach (var kv in properties.WeaponSlot)
            {
                string slotStr = kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture);
                int existingIdx = definition.Properties.Player.WeaponSlot.FindIndex(
                    s => s.Slot.Equals(slotStr, System.StringComparison.OrdinalIgnoreCase));
                var slotEntry = new Properties.Components.PlayerWeaponSlot(slotStr, new List<string>(kv.Value));
                if (existingIdx >= 0)
                    definition.Properties.Player.WeaponSlot[existingIdx] = slotEntry;
                else
                    definition.Properties.Player.WeaponSlot.Add(slotEntry);
            }
        }

        if (properties.RenderStyle.HasValue)
            definition.Properties.RenderStyle = properties.RenderStyle.Value;
        if (properties.Activation.HasValue)
            definition.Properties.Activation = properties.Activation.Value;

        if (properties.BloodType != null)
            definition.Properties.BloodType = properties.BloodType;
        if (properties.BloodColor.HasValue)
        {
            var bc = properties.BloodColor.Value;
            definition.Properties.BloodColor = $"{bc.R:X2} {bc.G:X2} {bc.B:X2}";
        }
        if (properties.RipSound != null)
            definition.Properties.RipSound = properties.RipSound;
        if (properties.SelfDamageFactor.HasValue)
            definition.Properties.SelfDamageFactor = properties.SelfDamageFactor.Value;
        if (properties.GibHealth.HasValue)
            definition.Properties.GibHealth = properties.GibHealth.Value;
        if (properties.DeathHeight.HasValue)
            definition.Properties.DeathHeight = properties.DeathHeight.Value;
        if (properties.FloatSpeed.HasValue)
            definition.Properties.FloatSpeed = (int)properties.FloatSpeed.Value;
        if (properties.Friction.HasValue)
            definition.Properties.Friction = properties.Friction.Value;
        if (properties.Args.HasValue)
            definition.Properties.Args = properties.Args.Value;
        if (properties.MissileType != null)
            definition.Properties.MissileType = properties.MissileType;
        if (properties.MissileHeight.HasValue)
            definition.Properties.MissileHeight = properties.MissileHeight.Value;
        if (properties.StencilColor.HasValue)
            definition.Properties.StencilColor = properties.StencilColor.Value;
        if (properties.VSpeed.HasValue)
            definition.Properties.VSpeed = properties.VSpeed.Value;
        if (properties.FloatBobStrength.HasValue)
            definition.Properties.FloatBobStrength = properties.FloatBobStrength.Value;
        if (properties.FloatBobPhase.HasValue)
            definition.Properties.FloatBobPhase = (int)properties.FloatBobPhase.Value;
        if (properties.MaxDropOffHeight.HasValue)
            definition.Properties.MaxDropOffHeight = properties.MaxDropOffHeight.Value;
        if (properties.PainThreshold.HasValue)
            definition.Properties.PainThreshold = properties.PainThreshold.Value;
        if (properties.PainType != null)
            definition.Properties.PainType = properties.PainType;
        if (properties.DeathType != null)
            definition.Properties.DeathType = properties.DeathType;
        if (properties.Decal != null)
            definition.Properties.Decal = properties.Decal;
        if (properties.CrushPainSound != null)
            definition.Properties.CrushPainSound = properties.CrushPainSound;
        if (properties.HowlSound != null)
            definition.Properties.HowlSound = properties.HowlSound;
        if (properties.Translation != null)
            definition.Properties.Translation = new List<string>(properties.Translation);
        if (properties.SpawnId.HasValue)
            definition.Properties.SpawnId = properties.SpawnId.Value;
        if (properties.SpriteAngle.HasValue)
            definition.Properties.SpriteAngle = properties.SpriteAngle.Value;
        if (properties.SpriteRotation.HasValue)
            definition.Properties.SpriteRotation = properties.SpriteRotation.Value;
        if (properties.Weapons.DefaultKickBack == true)
            definition.Properties.Weapons.DefaultKickBack = true;
        if (properties.Player.ViewHeight.HasValue)
            definition.Properties.Player.ViewHeight = properties.Player.ViewHeight.Value;
        if (properties.Player.JumpZ.HasValue)
            definition.Properties.Player.JumpZ = properties.Player.JumpZ.Value;
        if (properties.Player.MaxHealth.HasValue)
            definition.Properties.Player.MaxHealth = properties.Player.MaxHealth.Value;
        if (properties.Player.UseRange.HasValue)
            definition.Properties.Player.UseRange = properties.Player.UseRange.Value;

        if (properties.AutoBloodPaletteColor.HasValue)
            definition.Properties.AutoBloodPaletteColor = properties.AutoBloodPaletteColor;
    }
}
