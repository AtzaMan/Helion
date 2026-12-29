using Helion.Resources.Definitions.Decorate.Flags;
using Helion.Resources.Definitions.Decorate.Properties;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.World.Entities.Definition.Flags;
using Helion.ZScript.Runtime;

namespace Helion.World.Entities.Definition.Composer;

public static class DefinitionFlagApplier
{
    public static void Apply(EntityDefinition definition, ActorFlags flags, ActorFlagProperty flagProperties)
    {
        if (flagProperties.ClearFlags ?? false)
        {
            definition.Flags.ClearAll();
            definition.ZDoomFlags = ZDoomEntityFlags.None;
            definition.RenderFlags = 0;
        }
        if (flagProperties.DefaultAlpha == true)
            definition.Properties.Alpha = 0.25;

        if (flags.Monster ?? false)
        {
            definition.Flags.SetCanPass();
            definition.Flags.SetCountKill();
            definition.Flags.SetIsMonster();
            definition.Flags.SetShootable();
            definition.Flags.SetSolid();
        }

        if (flags.Projectile ?? false)
        {
            definition.Flags.SetDropoff();
            definition.Flags.SetMissile();
            definition.Flags.SetNoBlockmap();
            definition.Flags.SetNoGravity();
            definition.Flags.SetNoTeleport();
        }
               
        if (flags.ActLikeBridge != null)
            definition.Flags.SetActLikeBridge(flags.ActLikeBridge.Value);

        if (flags.Ambush != null)
            definition.Flags.SetAmbush(flags.Ambush.Value);
        
        if (flags.Boss != null)
            definition.Flags.SetBoss(flags.Boss.Value);
        if (flags.BossDeath.HasValue)
            definition.BossDeath = flags.BossDeath.Value;
               
        if (flags.Corpse != null)
            definition.Flags.SetCorpse(flags.Corpse.Value);
        if (flags.CountItem != null)
            definition.Flags.SetCountItem(flags.CountItem.Value);
        if (flags.CountKill != null)
            definition.Flags.SetCountKill(flags.CountKill.Value);
        if (flags.CountSecret != null)
            definition.Flags.SetCountSecret(flags.CountSecret.Value);
        if (flags.Dormant != null)
            definition.Flags.SetDormant(flags.Dormant.Value);
        if (flags.DoHarmSpecies != null)
            definition.Flags.SetDoHarmSpecies(flags.DoHarmSpecies.Value);
        if (flags.DontFall != null)
            definition.Flags.SetDontFall(flags.DontFall.Value);
        if (flags.DontGib != null)
            definition.Flags.SetDontGib(flags.DontGib.Value);
        if (flags.Dropoff != null)
            definition.Flags.SetDropoff(flags.Dropoff.Value);
        if (flags.Dropped != null)
            definition.Flags.SetDropped(flags.Dropped.Value);
        if (flags.Float != null)
            definition.Flags.SetFloat(flags.Float.Value);
        if (flags.ForceRadiusDmg != null)
            definition.Flags.SetForceRadiusDmg(flags.ForceRadiusDmg.Value);
        if (flags.Friendly != null)
            definition.Flags.SetFriendly(flags.Friendly.Value);
        if (flags.FullVolDeath != null)
            definition.Flags.SetFullVolDeath(flags.FullVolDeath.Value);
        if (flags.Inventory.AlwaysPickup != null)
            definition.Flags.SetInventoryAlwaysPickup(flags.Inventory.AlwaysPickup.Value);
        if (flags.Inventory.IgnoreSkill != null)
            definition.Flags.SetInventoryIgnoreSkill(flags.Inventory.IgnoreSkill.Value);
        if (flags.UseKillScripts != null)
            definition.Flags.SetUseKillScripts(flags.UseKillScripts.Value);
        if (flags.NoKillScripts != null)
            definition.Flags.SetNoKillScripts(flags.NoKillScripts.Value);
        if (flags.Invulnerable != null)
            definition.Flags.SetInvulnerable(flags.Invulnerable.Value);
        if (flags.IsMonster != null)
            definition.Flags.SetIsMonster(flags.IsMonster.Value);
        if (flags.JustHit != null)
            definition.Flags.SetJustHit(flags.JustHit.Value);
        if (flags.MbfBouncer != null)
            definition.Flags.SetMbfBouncer(flags.MbfBouncer.Value);
        if (flags.Missile != null)
            definition.Flags.SetMissile(flags.Missile.Value);
        if (flags.MissileEvenMore != null)
            definition.Flags.SetMissileEvenMore(flags.MissileEvenMore.Value);
        if (flags.MissileMore != null)
            definition.Flags.SetMissileMore(flags.MissileMore.Value);
        if (flags.NoBlockmap != null)
            definition.Flags.SetNoBlockmap(flags.NoBlockmap.Value);
        if (flags.NoBlood != null)
            definition.Flags.SetNoBlood(flags.NoBlood.Value);
        if (flags.NoClip != null)
            definition.Flags.SetNoClip(flags.NoClip.Value);
        if (flags.NoFriction != null)
            definition.Flags.SetNoFriction(flags.NoFriction.Value);
        if (flags.NoGravity != null)
            definition.Flags.SetNoGravity(flags.NoGravity.Value);
        if (flags.NoRadiusDmg != null)
        {
            definition.Flags.SetNoRadiusDmg(flags.NoRadiusDmg.Value);
            definition.ExplicitAllowRadiusDmg = !flags.NoRadiusDmg.Value;
        }
        if (flags.NoSector != null)
            definition.Flags.SetNoSector(flags.NoSector.Value);
        if (flags.NoTarget != null)
            definition.Flags.SetNoTarget(flags.NoTarget.Value);
        if (flags.NotDMatch != null)
            definition.Flags.SetNotDMatch(flags.NotDMatch.Value);
        if (flags.NoTeleport != null)
            definition.Flags.SetNoTeleport(flags.NoTeleport.Value);
        if (flags.NoVerticalMeleeRange != null)
            definition.Flags.SetNoVerticalMeleeRange(flags.NoVerticalMeleeRange.Value);
        if (flags.OldRadiusDmg != null)
            definition.Flags.SetOldRadiusDmg(flags.OldRadiusDmg.Value);
        if (flags.Pickup != null)
            definition.Flags.SetPickup(flags.Pickup.Value);
        if (flags.QuickToRetaliate != null)
            definition.Flags.SetQuickToRetaliate(flags.QuickToRetaliate.Value);
        if (flags.Randomize != null)
            definition.Flags.SetRandomizeProjectile(flags.Randomize.Value);
        if (flags.Ripper != null)
            definition.Flags.SetRipper(flags.Ripper.Value);
        if (flags.Shootable != null)
            definition.Flags.SetShootable(flags.Shootable.Value);
        if (flags.Skullfly != null)
            definition.Flags.SetSkullfly(flags.Skullfly.Value);
        if (flags.SlidesOnWalls != null)
            definition.Flags.SetSlidesOnWalls(flags.SlidesOnWalls.Value);
        if (flags.Solid != null)
            definition.Flags.SetSolid(flags.Solid.Value);
        if (flags.SpawnCeiling != null)
            definition.Flags.SetSpawnCeiling(flags.SpawnCeiling.Value);
        if (flags.Special != null)
            definition.Flags.SetSpecial(flags.Special.Value);
        if (flags.StepMissile != null)
            definition.Flags.SetStepMissile(flags.StepMissile.Value);
        if (flags.Teleport != null)
            definition.Flags.SetTeleport(flags.Teleport.Value);
        if (flags.Touchy != null)
            definition.Flags.SetTouchy(flags.Touchy.Value);
        if (flags.Weapon.MeleeWeapon != null)
            definition.Flags.SetWeaponMeleeWeapon(flags.Weapon.MeleeWeapon.Value);
        if (flags.Weapon.NoAlert != null)
            definition.Flags.SetWeaponNoAlert(flags.Weapon.NoAlert.Value);
        if (flags.Weapon.NoAutofire != null)
            definition.Flags.SetWeaponNoAutofire(flags.Weapon.NoAutofire.Value);
        if (flags.Weapon.NoAutoSwitchTo != null)
            definition.Flags.SetWeaponNoAutoSwitch(flags.Weapon.NoAutoSwitchTo.Value);
        if (flags.Weapon.WimpyWeapon != null)
            definition.Flags.SetWeaponWimpyWeapon(flags.Weapon.WimpyWeapon.Value);
        if (flags.ThruActors != null)
            definition.Flags.SetThruActors(flags.ThruActors.Value);
        if (flags.DoomBounce == true)
            definition.ApplyBounceType(DecorateBounceType.Doom);
        else if (flags.DoomBounce == false && definition.Properties.BounceType == DecorateBounceType.Doom)
            definition.ApplyBounceType(DecorateBounceType.None);
        if (flags.HereticBounce == true)
            definition.ApplyBounceType(DecorateBounceType.Heretic);
        else if (flags.HereticBounce == false && definition.Properties.BounceType == DecorateBounceType.Heretic)
            definition.ApplyBounceType(DecorateBounceType.None);
        if (flags.HexenBounce == true)
            definition.ApplyBounceType(DecorateBounceType.Hexen);
        else if (flags.HexenBounce == false && definition.Properties.BounceType == DecorateBounceType.Hexen)
            definition.ApplyBounceType(DecorateBounceType.None);
        if (flags.WindThrust != null)
            definition.Flags.SetWindThrust(flags.WindThrust.Value);
        if (flags.Invisible != null)
            definition.Flags.SetInvisible(flags.Invisible.Value);
        if (flags.JustAttacked != null)
            definition.Flags.SetJustAttacked(flags.JustAttacked.Value);
        if (flags.Bright != null)
            definition.Flags.SetBright(flags.Bright.Value);
        if (flags.IsTeleportSpot != null)
            definition.Flags.SetIsTeleportSpot(flags.IsTeleportSpot.Value);
        if (flags.E1M8Boss != null)
            definition.Flags.SetE1M8Boss(flags.E1M8Boss.Value);
        if (flags.E2M8Boss != null)
            definition.Flags.SetE2M8Boss(flags.E2M8Boss.Value);
        if (flags.E3M8Boss != null)
            definition.Flags.SetE3M8Boss(flags.E3M8Boss.Value);
        if (flags.E4M6Boss != null)
            definition.Flags.SetE4M6Boss(flags.E4M6Boss.Value);
        if (flags.E4M8Boss != null)
            definition.Flags.SetE4M8Boss(flags.E4M8Boss.Value);
        if (flags.FullVolSee != null)
            definition.Flags.SetFullVolSee(flags.FullVolSee.Value);
        if (flags.Map07Boss1 != null)
            definition.Flags.SetMap07Boss1(flags.Map07Boss1.Value);
        if (flags.Map07Boss2 != null)
            definition.Flags.SetMap07Boss2(flags.Map07Boss2.Value);
        if (flags.CanPass != null)
            definition.Flags.SetCanPass(flags.CanPass.Value);
        if (flags.Shadow != null)
            definition.Flags.SetShadow(flags.Shadow.Value);
        if (flags.DehExplosion == true)
            definition.Properties.RenderStyle = RenderStyle.ColorAddExplosion;
        else if (flags.DehExplosion == false && definition.Properties.RenderStyle == RenderStyle.ColorAddExplosion)
            definition.Properties.RenderStyle = RenderStyle.Normal;
        if (flags.Stealth != null)
            definition.Flags.SetStealth(flags.Stealth.Value);
        if (flags.DontMirrorCorpse != null)
            definition.Flags.SetDontMirrorCorpse(flags.DontMirrorCorpse.Value);
        if (flags.UseSpecial != null)
            definition.Flags.SetUseSpecial(flags.UseSpecial.Value);

        if (flags.NonShootable == true)
            definition.Flags.SetShootable(false);
        if (flags.NoInteraction == true)
        {
            definition.Flags.SetNoClip(true);
            definition.Flags.SetNoBlockmap(true);
            definition.Flags.SetNoGravity(true);
            definition.Flags.SetSolid(false);
            ApplyZDoomFlag(definition, true, ZDoomEntityFlags.NoInteraction);
        }
        else if (flags.NoInteraction == false)
        {
            ApplyZDoomFlag(definition, false, ZDoomEntityFlags.NoInteraction);
        }

        ApplyZDoomFlag(definition, flags.HitTracer, ZDoomEntityFlags.HitTracer);
        ApplyZDoomFlag(definition, flags.HitMaster, ZDoomEntityFlags.HitMaster);
        ApplyZDoomFlag(definition, flags.HitTarget, ZDoomEntityFlags.HitTarget);
        ApplyZDoomFlag(definition, flags.NoDamageThrust, ZDoomEntityFlags.NoDamageThrust);
        ApplyZDoomFlag(definition, flags.DontThrust, ZDoomEntityFlags.DontThrust);
        ApplyZDoomFlag(definition, flags.NoTimeFreeze, ZDoomEntityFlags.NoTimeFreeze);
        if (flags.DontCorpse.HasValue)
            definition.DontCorpse = flags.DontCorpse.Value;
        if (flags.NoExplodeFloor.HasValue)
            definition.NoExplodeFloor = flags.NoExplodeFloor.Value;
        if (flags.CeilingHugger.HasValue)
            definition.CeilingHugger = flags.CeilingHugger.Value;
        if (flags.FloorHugger.HasValue)
            definition.FloorHugger = flags.FloorHugger.Value;
        ApplyZDoomFlag(definition, flags.FloorClip, ZDoomEntityFlags.FloorClip);
        ApplyZDoomFlag(definition, flags.DontHarmClass, ZDoomEntityFlags.DontHarmClass);
        ApplyZDoomFlag(definition, flags.NoIceDeath, ZDoomEntityFlags.NoIceDeath);
        ApplyZDoomFlag(definition, flags.DontRip, ZDoomEntityFlags.DontRip);
        ApplyZDoomFlag(definition, flags.ThruGhost, ZDoomEntityFlags.ThruGhost);
        ApplyZDoomFlag(definition, flags.BloodSplatter, ZDoomEntityFlags.BloodSplatter);
        ApplyZDoomFlag(definition, flags.CannotPush, ZDoomEntityFlags.CannotPush);
        ApplyZDoomFlag(definition, flags.MoveWithSector, ZDoomEntityFlags.MoveWithSector);
        ApplyZDoomFlag(definition, flags.NoBlockMonst, ZDoomEntityFlags.NoBlockMonst);
        ApplyZDoomFlag(definition, flags.NotOnAutomap, ZDoomEntityFlags.NoAutomap);
        ApplyZDoomFlag(definition, flags.IceDamage, ZDoomEntityFlags.IceDamage);
        ApplyZDoomFlag(definition, flags.NoPain, ZDoomEntityFlags.NoPain);
        ApplyZDoomFlag(definition, flags.AllowThruFlags, ZDoomEntityFlags.AllowThruFlags);
        ApplyZDoomFlag(definition, flags.NoDamage, ZDoomEntityFlags.NoDamage);
        ApplyZDoomFlag(definition, flags.Frightened, ZDoomEntityFlags.Frightened);
        ApplyZDoomFlag(definition, flags.SeekerMissile, ZDoomEntityFlags.SeekerMissile);
        ApplyZDoomFlag(definition, flags.PuffOnActors, ZDoomEntityFlags.PuffOnActors);
        ApplyZDoomFlag(definition, flags.PuffGetsOwner, ZDoomEntityFlags.PuffGetsOwner);
        ApplyZDoomFlag(definition, flags.ThruSpecies, ZDoomEntityFlags.ThruSpecies);
        ApplyZDoomFlag(definition, flags.MThruSpecies, ZDoomEntityFlags.MThruSpecies);
        ApplyZDoomFlag(definition, flags.Painless, ZDoomEntityFlags.Painless);
        ApplyZDoomFlag(definition, flags.ForcePain, ZDoomEntityFlags.ForcePain);
        ApplyZDoomFlag(definition, flags.ForceRadiusDmg, ZDoomEntityFlags.ForceRadiusDmg);
        ApplyZDoomFlag(definition, flags.CausePain, ZDoomEntityFlags.CausePain);
        ApplyZDoomFlag(definition, flags.DontSplash, ZDoomEntityFlags.DontSplash);
        if (flags.NoDecal.HasValue)
            definition.Properties.NoDecal = flags.NoDecal.Value;
        ApplyZDoomFlag(definition, flags.NotAutoaimed, ZDoomEntityFlags.NotAutoaimed);
        ApplyZDoomFlag(definition, flags.AlwaysPuff, ZDoomEntityFlags.AlwaysPuff);
        ApplyZDoomFlag(definition, flags.NoExtremeDeath, ZDoomEntityFlags.NoExtremeDeath);
        ApplyZDoomFlag(definition, flags.ExtremeDeath, ZDoomEntityFlags.ExtremeDeath);
        ApplyZDoomFlag(definition, flags.FoilInvul, ZDoomEntityFlags.FoilInvul);
        ApplyZDoomFlag(definition, flags.FoilBuddha, ZDoomEntityFlags.FoilBuddha);
        ApplyZDoomFlag(definition, flags.Inventory.Undroppable, ZDoomEntityFlags.InventoryUndroppable);
        ApplyZDoomFlag(definition, flags.Inventory.Untossable, ZDoomEntityFlags.InventoryUntossable);
        ApplyZDoomFlag(definition, flags.Inventory.AutoActivate, ZDoomEntityFlags.InventoryAutoActivate);
        ApplyZDoomFlag(definition, flags.Inventory.PersistentPower, ZDoomEntityFlags.InventoryPersistentPower);
        ApplyZDoomFlag(definition, flags.Inventory.Quiet, ZDoomEntityFlags.InventoryQuiet);
        if (flags.Inventory.NoScreenBlink.HasValue)
            definition.InventoryNoScreenBlink = flags.Inventory.NoScreenBlink.Value;
        ApplyZDoomFlag(definition, flags.LowGravity, ZDoomEntityFlags.LowGravity);
        if (flags.LowGravity == true)
            definition.Properties.Gravity = 0.125;
        ApplyZDoomFlag(definition, flags.QuarterGravity, ZDoomEntityFlags.QuarterGravity);
        if (flags.QuarterGravity == true)
            definition.Properties.Gravity = 0.25;
        ApplyZDoomFlag(definition, flags.FloatBob, ZDoomEntityFlags.FloatBob);
        ApplyZDoomFlag(definition, flags.DontHarmSpecies ?? flags.DontHurtSpecies, ZDoomEntityFlags.DontHarmSpecies);
        ApplyZDoomFlag(definition, flags.BloodlessImpact, ZDoomEntityFlags.BloodlessImpact);
        ApplyZDoomFlag(definition, flags.SkyExplode, ZDoomEntityFlags.SkyExplode);
        ApplyZDoomFlag(definition, flags.Reflective, ZDoomEntityFlags.Reflective);
        ApplyZDoomFlag(definition, flags.MirrorReflect, ZDoomEntityFlags.MirrorReflect);
        ApplyZDoomFlag(definition, flags.AimReflect, ZDoomEntityFlags.AimReflect);
        ApplyZDoomFlag(definition, flags.Ghost, ZDoomEntityFlags.Ghost);
        ApplyZDoomFlag(definition, flags.LookAllAround, ZDoomEntityFlags.LookAllAround);
        ApplyZDoomFlag(definition, flags.NoInfighting, ZDoomEntityFlags.NoInfighting);
        ApplyZDoomFlag(definition, flags.NoDropoff, ZDoomEntityFlags.NoDropoff);
        ApplyZDoomFlag(definition, flags.Weapon.NoAutoaim, ZDoomEntityFlags.WeaponNoAutoaim);
        ApplyZDoomFlag(definition, flags.Weapon.AmmoOptional, ZDoomEntityFlags.WeaponAmmoOptional);
        ApplyZDoomFlag(definition, flags.Weapon.AltAmmoOptional, ZDoomEntityFlags.WeaponAltAmmoOptional);
        ApplyZDoomFlag(definition, flags.Weapon.DontBob, ZDoomEntityFlags.WeaponDontBob);
        ApplyZDoomFlag(definition, flags.BounceOnFloors, ZDoomEntityFlags.BounceOnFloors);
        ApplyZDoomFlag(definition, flags.BounceOnWalls, ZDoomEntityFlags.BounceOnWalls);
        if (flags.BounceOnCeilings.HasValue)
            definition.BounceOnCeilings = flags.BounceOnCeilings.Value;
        if (flags.UseBounceState.HasValue)
            definition.UseBounceState = flags.UseBounceState.Value;
        ApplyZDoomFlag(definition, flags.BounceOnActors, ZDoomEntityFlags.BounceOnActors);
        if (flags.AllowBounceOnActors.HasValue && !flags.BounceOnActors.HasValue)
            ApplyZDoomFlag(definition, flags.AllowBounceOnActors, ZDoomEntityFlags.BounceOnActors);
        if (flags.BounceAutoOff.HasValue)
            definition.Properties.BounceAutoOff = flags.BounceAutoOff.Value;
        else if (flags.BounceAutoOffFloorOnly.HasValue)
            definition.Properties.BounceAutoOff = flags.BounceAutoOffFloorOnly.Value;

        if ((flags.BounceOnFloors == true || flags.BounceOnWalls == true || flags.BounceOnCeilings == true ||
             flags.BounceOnActors == true || flags.AllowBounceOnActors == true) &&
            definition.Properties.BounceType == DecorateBounceType.None)
        {
            definition.Properties.BounceType = DecorateBounceType.Doom;
        }

        ApplyRenderFlag(definition, flags.FlatSprite, ZScriptRenderFlags.FlatSprite);
        ApplyRenderFlag(definition, flags.WallSprite, ZScriptRenderFlags.WallSprite);
        ApplyRenderFlag(definition, flags.RollSprite, ZScriptRenderFlags.RollSprite);
        ApplyRenderFlag(definition, flags.RollCenter, ZScriptRenderFlags.RollCenter);
        ApplyRenderFlag(definition, flags.ForceXYBillboard, ZScriptRenderFlags.ForceXyBillboard);
        ApplyRenderFlag(definition, flags.ForceYBillboard, ZScriptRenderFlags.ForceYBillboard);
        ApplyRenderFlag(definition, flags.InterpolateAngles, ZScriptRenderFlags.InterpolateAngles);
        ApplyRenderFlag(definition, flags.SpriteFlip, ZScriptRenderFlags.XFlip);
    }

    private static void ApplyRenderFlag(EntityDefinition definition, bool? value, ZScriptRenderFlags flag)
    {
        if (!value.HasValue)
            return;
        if (value.Value)
            definition.RenderFlags |= (int)flag;
        else
            definition.RenderFlags &= ~(int)flag;
    }

    private static void ApplyZDoomFlag(EntityDefinition definition, bool? value, ZDoomEntityFlags flag)
    {
        if (!value.HasValue)
            return;
        if (value.Value)
            definition.ZDoomFlags |= flag;
        else
            definition.ZDoomFlags &= ~flag;
    }
}
