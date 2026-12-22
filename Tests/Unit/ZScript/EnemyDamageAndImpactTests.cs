using System;
using System.Collections.Generic;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.States;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Physics;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class EnemyDamageAndImpactTests
{
    private static SinglePlayerWorld LoadTestWorld(string testName, string? zscript = null, string? decorate = null)
    {
        return WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            testName,
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                if (!string.IsNullOrEmpty(zscript))
                {
                    archives.Definitions.AddZScriptSource(zscript, "test_damage.zs");
                    archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                }
                if (!string.IsNullOrEmpty(decorate))
                {
                    archives.Definitions.Decorate.AddDecorateDefinitions(new InMemoryTextEntry("DECORATE", decorate));
                }
            });
    }

    [Fact(DisplayName = "CalcRadiusExplosionDamage uses 2D horizontal distance when Z overlaps body and pure vertical gap above head")]
    public void RadiusExplosion_ZOverlapUses2DDistanceAndVerticalGapDoesNotSubtractRadius()
    {
        const string decorate = """
            ACTOR TestBlastDummy
            {
                Health 1000
                Radius 16
                Height 56
                +SOLID
                +SHOOTABLE
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            ACTOR TestExploder
            {
                Radius 4
                Height 4
                +NOBLOCKMAP
                +NOGRAVITY
                States
                {
                Spawn:
                    TNT1 A -1
                    Stop
                }
            }
            """;

        var world = LoadTestWorld(nameof(RadiusExplosion_ZOverlapUses2DDistanceAndVerticalGapDoesNotSubtractRadius), decorate: decorate);
        var dummyDef = world.EntityManager.DefinitionComposer.GetByName("TestBlastDummy")!;
        var explDef = world.EntityManager.DefinitionComposer.GetByName("TestExploder")!;
        var origin = world.Player.Position;

        // 1. Chest-height explosion (Z = +32) adjacent to target edge (dx = 16 -> dist2D = 0):
        //    Previously measured 3D distance to target's feet (~36u), losing 45-100% of splash damage!
        var target = world.EntityManager.Create(dummyDef, new Vec3D(origin.X + 96, origin.Y, origin.Z), 0, 0, 0, default)!;
        var chestSrc = world.EntityManager.Create(explDef, new Vec3D(origin.X + 80, origin.Y, origin.Z + 32), 0, 0, 0, default)!;

        int before = target.Health;
        world.RadiusExplosion(chestSrc, null, radius: 40, maxDamage: 24, hurtSource: false, zdoomFalloff: true);
        (before - target.Health).Should().Be(24, "chest-height explosion at target edge (dist2D=0, Z within [0..56]) must deal full splash damage");

        // 2. XF_CIRCULAR explosion at chest height (dx = 16 -> dist2D = 0, dz = 0): must also deal full splash damage!
        before = target.Health;
        world.RadiusExplosion(chestSrc, null, radius: 50, maxDamage: 30, hurtSource: false, circular: true, zdoomFalloff: true);
        (before - target.Health).Should().Be(30, "XF_CIRCULAR explosion overlapping target height must not measure 3D distance to target feet");

        // 3. Directly overhead explosion 20u above target's head (dx = 0, dy = 0, Z = 56 + 20 = 76):
        //    Pure vertical gap dz = 20 (must NOT subtract horizontal Radius 16 to become 4!).
        var overheadSrc = world.EntityManager.Create(explDef, new Vec3D(target.Position.X, target.Position.Y, target.Position.Z + target.Height + 20), 0, 0, 0, default)!;
        before = target.Health;
        world.RadiusExplosion(overheadSrc, null, radius: 40, maxDamage: 40, hurtSource: false, zdoomFalloff: true);
        (before - target.Health).Should().Be(20, "directly overhead explosion 20u above target head with radius 40 must deal 40*(1 - 20/40) = 20");
    }

    [Fact(DisplayName = "FastProjectile high-speed small-radius steps finely enough for tight A_Explode radii")]
    public void FastProjectile_SmallRadiusHighSpeedDetonatesWithinTightExplodeRadius()
    {
        const string decorate = """
            ACTOR TightBeamTarget
            {
                Health 1000
                Radius 20
                Height 56
                +SOLID
                +SHOOTABLE
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            ACTOR TightFastBeam : FastProjectile
            {
                Radius 2
                Height 2
                Speed 120
                Damage (1)
                States
                {
                Spawn:
                    TNT1 A 10
                    Loop
                Death:
                    TNT1 A 1 A_Explode(12, 8, 0)
                    Stop
                }
            }
            """;

        var world = LoadTestWorld(nameof(FastProjectile_SmallRadiusHighSpeedDetonatesWithinTightExplodeRadius), decorate: decorate);
        var targetDef = world.EntityManager.DefinitionComposer.GetByName("TightBeamTarget")!;
        var origin = world.Player.Position;

        var shooter = world.EntityManager.Create(targetDef, new Vec3D(origin.X + 48, origin.Y, origin.Z), 0, 0, 0, default)!;
        var target = world.EntityManager.Create(targetDef, new Vec3D(origin.X + 200, origin.Y, origin.Z), 0, 0, 0, default)!;
        shooter.SetTarget(target);

        int before = target.Health;
        EntityActionFunctions.SpawnCustomMissile(shooter, "TightFastBeam", 32, 0, 0, 0, 0);
        for (int t = 0; t < 10; t++)
            world.Tick();

        int dealt = before - target.Health;
        dealt.Should().BeGreaterThanOrEqualTo(7, "Speed 120 Radius 2 FastProjectile must step finely enough to deal both direct (1) and A_Explode(12, 8) splash damage (previously 1)");
    }

    [Fact(DisplayName = "DECORATE Damage override clears inherited ZScript DamageFunction")]
    public void DecorateDamageOverride_ClearsInheritedZScriptDamageFunction()
    {
        const string zscript = """
            version "4.10"
            class ZsBaseProj : Actor
            {
                Default
                {
                    Projectile;
                    Radius 8;
                    Height 8;
                    Speed 20;
                    DamageFunction 10;
                }
                States
                {
                Spawn:
                    TNT1 A 10;
                    Loop;
                Death:
                    TNT1 A 1;
                    Stop;
                }
            }
            """;

        const string decorate = """
            ACTOR DecFlatOverrideProj : ZsBaseProj
            {
                Damage 5
            }
            ACTOR DecExprOverrideProj : ZsBaseProj
            {
                Damage (27)
            }
            ACTOR OverrideDummy
            {
                Health 5000
                Radius 20
                Height 56
                +SOLID
                +SHOOTABLE
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            """;

        var world = LoadTestWorld(nameof(DecorateDamageOverride_ClearsInheritedZScriptDamageFunction), zscript: zscript, decorate: decorate);
        var baseDef = world.EntityManager.DefinitionComposer.GetByName("ZsBaseProj")!;
        var flatDef = world.EntityManager.DefinitionComposer.GetByName("DecFlatOverrideProj")!;
        var exprDef = world.EntityManager.DefinitionComposer.GetByName("DecExprOverrideProj")!;
        var dummyDef = world.EntityManager.DefinitionComposer.GetByName("OverrideDummy")!;

        baseDef.ScriptDamageFunction.Should().NotBeNull();
        flatDef.ScriptDamageFunction.Should().BeNull("DECORATE 'Damage 5' must clear inherited ZScript DamageFunction");
        exprDef.ScriptDamageFunction.Should().BeNull("DECORATE 'Damage (27)' must clear inherited ZScript DamageFunction");

        var origin = world.Player.Position;
        var shooterDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        var shooter = world.EntityManager.Create(shooterDef, new Vec3D(origin.X + 48, origin.Y, origin.Z), 0, 0, 0, default)!;
        var target = world.EntityManager.Create(dummyDef, new Vec3D(origin.X + 160, origin.Y, origin.Z), 0, 0, 0, default)!;
        shooter.Flags.SetDormant();
        shooter.SetTarget(target);

        // Fire multiple DecFlatOverrideProj shots: must deal multiples of 5 in [5..40] (not constant 10 from parent DamageFunction)
        HashSet<int> flatRolls = [];
        for (int i = 0; i < 8; i++)
        {
            int before = target.Health;
            EntityActionFunctions.SpawnCustomMissile(shooter, "DecFlatOverrideProj", 28, 0, 0, 0, 0);
            for (int t = 0; t < 10; t++)
                world.Tick();
            int dealt = before - target.Health;
            (dealt % 5).Should().Be(0);
            dealt.Should().BeInRange(5, 40);
            flatRolls.Add(dealt);
        }
        flatRolls.Count.Should().BeGreaterThan(1, "DECORATE 'Damage 5' must roll 5 * random(1,8), not inherited constant DamageFunction 10");

        // Fire DecExprOverrideProj: must deal exact 27 (not parent DamageFunction 10)
        int beforeExpr = target.Health;
        EntityActionFunctions.SpawnCustomMissile(shooter, "DecExprOverrideProj", 28, 0, 0, 0, 0);
        for (int t = 0; t < 10; t++)
            world.Tick();
        (beforeExpr - target.Health).Should().Be(27, "DECORATE 'Damage (27)' must override inherited ZScript DamageFunction");
    }

    [Fact(DisplayName = "Non-ripper SpecialMissileHit MHIT_PASS pierces through victims and MHIT_DESTROY explodes into Death without default damage")]
    public void SpecialMissileHit_NonRipperPassPiercesAndDestroyExplodesWithoutDefaultDamage()
    {
        const string zscript = """
            version "4.10"
            class SmhShooter : Actor
            {
                Default
                {
                    Health 500;
                    Radius 16;
                    Height 56;
                    Species "RailShooter";
                    +SOLID;
                    +SHOOTABLE;
                }
                States
                {
                Spawn:
                    TROO A -1;
                    Stop;
                }
            }
            class SmhTarget : Actor
            {
                Default
                {
                    Health 500;
                    Radius 16;
                    Height 56;
                    Species "RailVictim";
                    +SOLID;
                    +SHOOTABLE;
                }
                States
                {
                Spawn:
                    TROO A -1;
                    Stop;
                }
            }

            class PiercingRail : FastProjectile
            {
                private Actor lastVictim;
                Default
                {
                    Radius 4;
                    Height 4;
                    Speed 40;
                    Damage 0;
                }
                override int SpecialMissileHit(Actor victim)
                {
                    if (victim && victim != target && victim != lastVictim)
                    {
                        lastVictim = victim;
                        victim.DamageMobj(self, target, 17, "Plasma");
                    }
                    return 1; // MHIT_PASS
                }
                States
                {
                Spawn:
                    TNT1 A 20;
                    Loop;
                Death:
                    TNT1 A 1;
                    Stop;
                }
            }

            class ExplodeOnDestroyMeteor : Actor
            {
                Default
                {
                    Projectile;
                    Radius 8;
                    Height 8;
                    Speed 25;
                    Damage (99);
                }
                override int SpecialMissileHit(Actor victim)
                {
                    if (victim && victim != target)
                        victim.DamageMobj(self, target, 7, "Fire");
                    return 0; // MHIT_DESTROY: skip default Damage (99) AND explode into Death (A_Explode)
                }
                States
                {
                Spawn:
                    TNT1 A 20;
                    Loop;
                Death:
                    TNT1 A 1 A_Explode(32, 76, 0, false, 30);
                    Stop;
                }
            }
            """;

        var world = LoadTestWorld(nameof(SpecialMissileHit_NonRipperPassPiercesAndDestroyExplodesWithoutDefaultDamage), zscript: zscript);
        var shooterDef = world.EntityManager.DefinitionComposer.GetByName("SmhShooter")!;
        var tgtDef = world.EntityManager.DefinitionComposer.GetByName("SmhTarget")!;
        var origin = world.Player.Position;

        // 1. MHIT_PASS (1): non-ripper FastProjectile pierces right through victim1 and hits victim2 behind it
        var shooter = world.EntityManager.Create(shooterDef, new Vec3D(origin.X + 32, origin.Y, origin.Z), 0, 0, 0, default)!;
        var victim1 = world.EntityManager.Create(tgtDef, new Vec3D(origin.X + 112, origin.Y, origin.Z), 0, 0, 0, default)!;
        var victim2 = world.EntityManager.Create(tgtDef, new Vec3D(origin.X + 192, origin.Y, origin.Z), 0, 0, 0, default)!;
        shooter.SetTarget(victim1);

        EntityActionFunctions.SpawnCustomMissile(shooter, "PiercingRail", 28, 0, 0, 0, 0);
        for (int t = 0; t < 15; t++)
            world.Tick();

        (500 - victim1.Health).Should().Be(17, "non-ripper MHIT_PASS projectile must damage first victim");
        (500 - victim2.Health).Should().Be(17, "non-ripper MHIT_PASS projectile must pierce first victim and hit second victim behind it");

        // 2. MHIT_DESTROY (0): skips default Damage (99), deals custom 7 from SpecialMissileHit, AND enters Death (A_Explode 32)
        victim1.Health = 500;
        victim2.Health = 500;
        EntityActionFunctions.SpawnCustomMissile(shooter, "ExplodeOnDestroyMeteor", 28, 0, 0, 0, 0);
        for (int t = 0; t < 15; t++)
            world.Tick();

        (500 - victim1.Health).Should().Be(39, "MHIT_DESTROY must skip default Damage(99) and run Death A_Explode(32) on top of SpecialMissileHit's 7 -> 39 total");
    }

    [Fact(DisplayName = "Skullfly impact evaluates DECORATE DamageExpression instead of multiplying by random(1,8)")]
    public void Skullfly_EvaluatesDamageExpressionDirectly()
    {
        const string decorate = """
            ACTOR ExactSkull : LostSoul
            {
                Damage (11)
            }
            ACTOR SkullTarget
            {
                Health 1000
                Radius 20
                Height 56
                +SOLID
                +SHOOTABLE
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            """;

        var world = LoadTestWorld(nameof(Skullfly_EvaluatesDamageExpressionDirectly), decorate: decorate);
        var skullDef = world.EntityManager.DefinitionComposer.GetByName("ExactSkull")!;
        var tgtDef = world.EntityManager.DefinitionComposer.GetByName("SkullTarget")!;
        var origin = world.Player.Position;

        var target = world.EntityManager.Create(tgtDef, new Vec3D(origin.X + 128, origin.Y, origin.Z), 0, 0, 0, default)!;
        for (int trial = 0; trial < 5; trial++)
        {
            var skull = world.EntityManager.Create(skullDef, new Vec3D(origin.X + 64, origin.Y, origin.Z), 0, 0, 0, default)!;
            skull.SetTarget(target);
            int before = target.Health;
            EntityActionFunctions.A_SkullAttack(skull);
            for (int t = 0; t < 8; t++)
                world.Tick();
            (before - target.Health).Should().Be(11, "Skullfly with Damage (11) must deal exact 11, not 11 * random(1,8)");
            world.EntityManager.Destroy(skull);
        }
    }

    [Fact(DisplayName = "A_ComboAttack, A_MeleeAttack, A_MissileAttack, A_CustomMeleeAttack, A_FatAttack, and A_VileAttack match ZDoom semantics")]
    public void ActionFunctions_ComboMeleeMissileFatAndVileAttackBehavior()
    {
        const string zscript = """
            version "4.10"
            class CustomFatBall : Actor
            {
                Default
                {
                    Projectile;
                    Radius 6;
                    Height 8;
                    Speed 20;
                    DamageFunction 19;
                }
                States
                {
                Spawn:
                    TNT1 A 20;
                    Loop;
                Death:
                    TNT1 A 1;
                    Stop;
                }
            }
            class ZsMeleeAttacker : Actor
            {
                Default
                {
                    Monster;
                    Health 500;
                    Radius 20;
                    Height 56;
                }
                States
                {
                Spawn:
                    TROO A -1;
                    Stop;
                TestBite:
                    TROO A 1 A_CustomMeleeAttack(15, "", "", "Eat", true);
                    Goto Spawn;
                TestFat:
                    TROO A 1 A_FatAttack1("CustomFatBall");
                    Goto Spawn;
                }
            }
            """;

        const string decorate = """
            ACTOR EatVulnerableTarget
            {
                Health 1000
                Radius 16
                Height 56
                +SOLID
                +SHOOTABLE
                DamageFactor "Eat", 2.0
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            ACTOR ComboTester
            {
                Monster
                Health 500
                Radius 20
                Height 56
                MeleeDamage 4
                MissileType "CustomFatBall"
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            ACTOR ZeroMeleeTester
            {
                Monster
                Health 500
                Radius 20
                Height 56
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            ACTOR HellionVileTester
            {
                Monster
                Health 500
                Radius 20
                Height 56
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                Zap:
                    TROO A 1 A_VileAttack("vile/stop", 15, 50)
                    Goto Spawn
                }
            }
            """;

        var world = LoadTestWorld(nameof(ActionFunctions_ComboMeleeMissileFatAndVileAttackBehavior), zscript: zscript, decorate: decorate);
        var tgtDef = world.EntityManager.DefinitionComposer.GetByName("EatVulnerableTarget")!;
        var comboDef = world.EntityManager.DefinitionComposer.GetByName("ComboTester")!;
        var zeroMeleeDef = world.EntityManager.DefinitionComposer.GetByName("ZeroMeleeTester")!;
        var zsMeleeDef = world.EntityManager.DefinitionComposer.GetByName("ZsMeleeAttacker")!;
        var vileDef = world.EntityManager.DefinitionComposer.GetByName("HellionVileTester")!;
        var fireDef = world.EntityManager.DefinitionComposer.GetByName("ArchvileFire")!;
        var origin = world.Player.Position;

        // 1. A_ComboAttack at range fires MissileType ("CustomFatBall" -> 19 dmg)
        var target = world.EntityManager.Create(tgtDef, new Vec3D(origin.X + 200, origin.Y, origin.Z), 0, 0, 0, default)!;
        var combo = world.EntityManager.Create(comboDef, new Vec3D(origin.X + 48, origin.Y, origin.Z), 0, 0, 0, default)!;
        combo.SetTarget(target);
        int before = target.Health;
        EntityActionFunctions.Find("A_ComboAttack")!(combo);
        for (int t = 0; t < 15; t++)
            world.Tick();
        (before - target.Health).Should().Be(19, "A_ComboAttack outside melee range must fire Properties.MissileType");

        // 2. A_MeleeAttack with MeleeDamage == 0 deals 0 (no bogus fallback damage)
        var zeroMelee = world.EntityManager.Create(zeroMeleeDef, new Vec3D(origin.X + 168, origin.Y, origin.Z), 0, 0, 0, default)!;
        zeroMelee.SetTarget(target);
        before = target.Health;
        EntityActionFunctions.Find("A_MeleeAttack")!(zeroMelee);
        (before - target.Health).Should().Be(0, "A_MeleeAttack with MeleeDamage=0 must deal 0 damage");

        // 3. ZScript A_CustomMeleeAttack respects damagetype ("Eat" * 2.0 = 30) AND respects Z height (0 when target is 120u above)
        var zsAttacker = world.EntityManager.Create(zsMeleeDef, new Vec3D(origin.X + 168, origin.Y, origin.Z), 0, 0, 0, default)!;
        zsAttacker.SetTarget(target);
        before = target.Health;
        zsAttacker.FrameState.SetFrameIndex(zsAttacker, zsMeleeDef.States.Labels["TestBite"]);
        (before - target.Health).Should().Be(30, "ZScript A_CustomMeleeAttack(15, ..., \"Eat\") must pass damagetype \"Eat\" (2.0x -> 30)");

        target.Position.Z += 120;
        before = target.Health;
        zsAttacker.FrameState.SetFrameIndex(zsAttacker, zsMeleeDef.States.Labels["TestBite"]);
        (before - target.Health).Should().Be(0, "ZScript A_CustomMeleeAttack must check Z height via InMeleeRange and miss target 120u above");
        target.Position.Z = origin.Z;

        // 4. A_FatAttack1("CustomFatBall") honors spawntype argument instead of hardcoding FatShot
        zsAttacker.UnlinkFromWorld();
        zsAttacker.Position = new Vec3D(origin.X + 48, origin.Y, origin.Z);
        world.Link(zsAttacker);
        zsAttacker.FrameState.SetFrameIndex(zsAttacker, zsMeleeDef.States.Labels["TestFat"]);
        int customBallsSpawned = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (e.Definition.Name.Equals("CustomFatBall", StringComparison.OrdinalIgnoreCase))
                customBallsSpawned++;
        customBallsSpawned.Should().Be(2, "A_FatAttack1(\"CustomFatBall\") must spawn 2 CustomFatBall projectiles");

        // 5. Parameterized A_VileAttack("vile/stop", 15, 50) uses ZDoom falloff (15 direct + 50*(1 - (24-16)/70) = 59, not 65)
        var vile = world.EntityManager.Create(vileDef, new Vec3D(origin.X + 48, origin.Y + 64, origin.Z), 0, 0, 0, default)!;
        var vileTarget = world.EntityManager.Create(tgtDef, new Vec3D(origin.X + 192, origin.Y + 64, origin.Z), 0, 0, 0, default)!;
        var fire = world.EntityManager.Create(fireDef, vileTarget.Position, 0, 0, 0, default)!;
        vile.SetTarget(vileTarget);
        vile.SetTracer(fire);
        before = vileTarget.Health;
        vile.FrameState.SetFrameIndex(vile, vileDef.States.Labels["Zap"]);
        (before - vileTarget.Health).Should().Be(59, "A_VileAttack(\"vile/stop\", 15, 50) must apply ZDoom falloff (15 + 44 = 59), not vanilla clamp (65)");
    }

    [Fact(DisplayName = "DamageMobj re-entrancy applies SelfDamageFactor once, preserves Thrust.None, and honors DMG_* flags")]
    public void DamageMobjReentrancy_SelfDamageFactorAppliedOnceAndDmgFlagsHonored()
    {
        const string zscript = """
            version "4.10"
            class ReentryPawn : Actor
            {
                int painEntered;
                Default
                {
                    Health 1000;
                    Radius 16;
                    Height 56;
                    Mass 100;
                    PainChance 255;
                    +SOLID;
                    +SHOOTABLE;
                    DamageFactor "Fire", 0.5;
                }
                override int DamageMobj(Actor inflictor, Actor source, int damage, Name mod, int flags, double angle)
                {
                    return super.DamageMobj(inflictor, source, damage, mod, flags, angle);
                }
                States
                {
                Spawn:
                    TROO A -1;
                    Stop;
                Pain:
                    TROO A 4 { painEntered++; }
                    Goto Spawn;
                }
            }
            class HalfSelfDmgRocket : Actor
            {
                Default
                {
                    Projectile;
                    SelfDamageFactor 0.5;
                    Radius 8;
                    Height 8;
                }
                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }
            class FlagTestCaller : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                void DoNoPainThrustless(Actor victim)
                {
                    victim.DamageMobj(self, self, 20, "Fire", DMG_NO_PAIN | DMG_THRUSTLESS | DMG_NO_FACTOR);
                }
                void DoForced(Actor victim)
                {
                    victim.DamageMobj(self, self, 30, "Fire", DMG_FORCED | DMG_THRUSTLESS);
                }
                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }
            """;

        var world = LoadTestWorld(nameof(DamageMobjReentrancy_SelfDamageFactorAppliedOnceAndDmgFlagsHonored), zscript: zscript);
        var pawnDef = world.EntityManager.DefinitionComposer.GetByName("ReentryPawn")!;
        var rocketDef = world.EntityManager.DefinitionComposer.GetByName("HalfSelfDmgRocket")!;
        var callerDef = world.EntityManager.DefinitionComposer.GetByName("FlagTestCaller")!;
        var origin = world.Player.Position;

        var pawn = world.EntityManager.Create(pawnDef, new Vec3D(origin.X + 96, origin.Y, origin.Z), 0, 0, 0, default)!;
        var rocket = world.EntityManager.Create(rocketDef, new Vec3D(origin.X + 80, origin.Y, origin.Z), 0, 0, 0, default)!;
        rocket.SetOwner(pawn);

        // 1. SelfDamageFactor 0.5 with Thrust.None across DamageMobj -> super.DamageMobj must deal 50 (not 25!) and zero thrust
        int before = pawn.Health;
        world.DamageEntity(pawn, rocket, 100, DamageType.AlwaysApply, Thrust.None);
        (before - pawn.Health).Should().Be(50, "SelfDamageFactor 0.5 must be applied once (50), not twice (25) across DamageMobj re-entrancy");
        pawn.Velocity.Length().Should().Be(0.0, "Thrust.None must be preserved across DamageMobj -> super.DamageMobj re-entrancy");

        // 2. DMG_NO_PAIN | DMG_THRUSTLESS | DMG_NO_FACTOR from ZScript DamageMobj
        var caller = world.EntityManager.Create(callerDef, new Vec3D(origin.X + 64, origin.Y, origin.Z), 0, 0, 0, default)!;
        var rt = world.ZScriptRuntime!;
        var pawnObj = rt.GetOrWrapEntity(pawn);
        var callerObj = rt.GetOrWrapEntity(caller);
        var painField = pawnObj.Class.FindField("painEntered")!;
        int painBefore = pawnObj.GetScriptField(painField).AsInt();

        before = pawn.Health;
        rt.Vm.InvokeMethod(callerObj.Class.FindMethod("DoNoPainThrustless")!, callerObj, [Helion.ZScript.Runtime.ZScriptValue.FromRef(pawnObj)]);
        (before - pawn.Health).Should().Be(20, "DMG_NO_FACTOR must bypass DamageFactor \"Fire\" 0.5 and deal full 20");
        pawn.Velocity.Length().Should().Be(0.0, "DMG_THRUSTLESS must prevent knockback");
        pawnObj.GetScriptField(painField).AsInt().Should().Be(painBefore, "DMG_NO_PAIN must suppress Pain state entry");

        // 3. DMG_FORCED bypasses +INVULNERABLE
        pawn.Flags.SetInvulnerable();
        before = pawn.Health;
        rt.Vm.InvokeMethod(callerObj.Class.FindMethod("DoForced")!, callerObj, [Helion.ZScript.Runtime.ZScriptValue.FromRef(pawnObj)]);
        (before - pawn.Health).Should().Be(30, "DMG_FORCED must damage an invulnerable actor");
    }

    [Fact(DisplayName = "Skill health, FriendlyHealth, Archvile raise, save/load SpawnHealth, DamageFactor clamp, TotalInfighting/NoInfighting, Aggressiveness, and InstantReaction")]
    public void SkillMultipliers_HealthFriendlyRaiseSaveLoadDamageClampAndInfighting()
    {
        const string decorate = """
            ACTOR NoInfightImp : DoomImp
            {
                +NOINFIGHTING
            }
            """;

        var world = LoadTestWorld(nameof(SkillMultipliers_HealthFriendlyRaiseSaveLoadDamageClampAndInfighting), decorate: decorate);
        var origin = world.Player.Position;
        var impDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        var baronDef = world.EntityManager.DefinitionComposer.GetByName("BaronOfHell")!;
        var impBallDef = world.EntityManager.DefinitionComposer.GetByName("DoomImpBall")!;
        var noInfightDef = world.EntityManager.DefinitionComposer.GetByName("NoInfightImp")!;

        // 1. Skill MonsterHealthFactor (1.5x) vs FriendlyHealthFactor (2.0x), InstantReaction, Archvile raise, and save/load SpawnHealth
        world.SkillDefinition.MonsterHealthFactor = 1.5;
        world.SkillDefinition.FriendlyHealthFactor = 2.0;
        world.SkillDefinition.InstantReaction = true;
        world.SkillDefinition.DamageFator = 0.25;

        var hostileImp = world.EntityManager.Create(impDef, new Vec3D(origin.X + 96, origin.Y, origin.Z), 0, 0, 0, default)!;
        hostileImp.Health.Should().Be(90, "DoomImp (60 HP) must spawn at 90 HP under MonsterHealthFactor 1.5");
        hostileImp.GetSpawnHealth().Should().Be(90);
        hostileImp.ReactionTime.Should().Be(0, "InstantReaction skill must initialize monster ReactionTime to 0");

        var friendlyImp = world.EntityManager.Create(impDef, new Vec3D(origin.X + 144, origin.Y, origin.Z), 0, 0, 0, default,
            beforeInit: e => e.Flags.SetFriendly(true))!;
        friendlyImp.Health.Should().Be(120, "friendly DoomImp (60 HP) must use FriendlyHealthFactor 2.0 -> 120 HP");
        friendlyImp.GetSpawnHealth().Should().Be(120);

        // Archvile raise must restore skill-scaled HP (90, not unscaled 60) and InstantReaction (0)
        hostileImp.Kill(null);
        hostileImp.SetRaiseState();
        hostileImp.Health.Should().Be(90, "SetRaiseState must restore MonsterHealthFactor-scaled HP (90)");
        hostileImp.GetSpawnHealth().Should().Be(90);
        hostileImp.ReactionTime.Should().Be(0, "SetRaiseState must honor InstantReaction");

        // Save/load deserialization must restore ScriptSpawnHealthOverride from skill multiplier
        var savedModel = hostileImp.ToEntityModel(new Helion.Models.EntityModel());
        hostileImp.Set(hostileImp.Id, savedModel, hostileImp.Definition, world);
        hostileImp.GetSpawnHealth().Should().Be(90, "loading a saved monster must restore skill-scaled SpawnHealth (90)");

        // 2. Skill DamageFactor applies ONLY to player (with min-1 clamp when DamageFactor > 0), NOT monster infighting
        world.SkillDefinition.GetDamage(2).Should().Be(1, "positive damage under 0.25x DamageFactor must clamp to minimum 1");
        world.SkillDefinition.GetDamage(20).Should().Be(5);
        world.SkillDefinition.DamageFator = 0.0;
        world.SkillDefinition.GetDamage(20).Should().Be(0, "DamageFactor 0.0 must deal 0");
        world.SkillDefinition.DamageFator = 0.25;

        world.Player.Armor = 0;
        world.Player.Health = 100;
        world.DamageEntity(world.Player, hostileImp, 2, DamageType.AlwaysApply);
        (100 - world.Player.Health).Should().Be(1, "player taking 2 dmg at 0.25x skill DamageFactor must take min 1 dmg");

        var baron = world.EntityManager.Create(baronDef, new Vec3D(origin.X + 224, origin.Y, origin.Z), 0, 0, 0, default)!;
        int baronBefore = baron.Health;
        world.DamageEntity(baron, hostileImp, 20, DamageType.AlwaysApply);
        (baronBefore - baron.Health).Should().Be(20, "monster-vs-monster infighting must NOT be scaled by player skill DamageFactor (0.25x)");

        // 3. Skill TotalInfighting allows same-species projectile damage and retaliation (and A_Chase keeps target)
        var impA = world.EntityManager.Create(impDef, new Vec3D(origin.X + 96, origin.Y + 96, origin.Z), 0, 0, 0, default)!;
        var impB = world.EntityManager.Create(impDef, new Vec3D(origin.X + 192, origin.Y + 96, origin.Z), 0, 0, 0, default)!;
        var ball = world.EntityManager.Create(impBallDef, impB.Position, 0, 0, 0, default)!;
        ball.SetOwner(impA);

        world.SkillDefinition.TotalInfighting = false;
        world.SkillDefinition.NoInfighting = false;
        int bBefore = impB.Health;
        world.DamageEntity(impB, ball, 15, DamageType.Normal).Should().BeFalse("normal infighting blocks same-species projectile damage");
        impB.Health.Should().Be(bBefore);

        world.SkillDefinition.TotalInfighting = true;
        world.DamageEntity(impB, ball, 15, DamageType.Normal).Should().BeTrue("SkillDefinition.TotalInfighting must allow same-species projectile damage");
        (bBefore - impB.Health).Should().Be(15);
        impB.Target().Should().BeSameAs(impA, "SkillDefinition.TotalInfighting must allow same-species retaliation");

        // 4. Skill NoInfighting allows crossfire damage between different species but prevents retaliation
        world.SkillDefinition.TotalInfighting = false;
        world.SkillDefinition.NoInfighting = true;
        baron.SetTarget(null);
        baron.Threshold = 0;
        baronBefore = baron.Health;
        world.DamageEntity(baron, ball, 15, DamageType.Normal).Should().BeTrue("NoInfighting must still allow cross-species crossfire damage");
        (baronBefore - baron.Health).Should().Be(15);
        baron.Target().Should().BeNull("SkillDefinition.NoInfighting must prevent monsters from retaliating against other monsters");

        // 5. Actor +NOINFIGHTING flag prevents monster retaliation even under normal skill infighting
        world.SkillDefinition.NoInfighting = false;
        var noInfightImp = world.EntityManager.Create(noInfightDef, new Vec3D(origin.X + 256, origin.Y + 96, origin.Z), 0, 0, 0, default)!;
        var baronBall = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByName("BaronBall")!, noInfightImp.Position, 0, 0, 0, default)!;
        baronBall.SetOwner(baron);
        noInfightImp.SetTarget(null);
        world.DamageEntity(noInfightImp, baronBall, 10, DamageType.Normal).Should().BeTrue();
        noInfightImp.Target().Should().BeNull("+NOINFIGHTING actor must not retaliate against other monsters");

        // 6. Skill MonsterAggressiveness scales CheckMissileRange attack frequency
        var aggroImp = world.EntityManager.Create(impDef, new Vec3D(origin.X + 48, origin.Y - 96, origin.Z), 0, 0, 0, default)!;
        var aggroTarget = world.EntityManager.Create(baronDef, new Vec3D(origin.X + 208, origin.Y - 96, origin.Z), 0, 0, 0, default)!;
        aggroImp.SetTarget(aggroTarget);
        aggroImp.ReactionTime = 0;

        world.SkillDefinition.MonsterAggressiveness = 0.0;
        int attacksNormal = 0;
        for (int i = 0; i < 256; i++)
            if (aggroImp.CheckMissileRange()) attacksNormal++;

        world.SkillDefinition.MonsterAggressiveness = 0.75;
        int attacksAggro = 0;
        for (int i = 0; i < 256; i++)
            if (aggroImp.CheckMissileRange()) attacksAggro++;

        attacksAggro.Should().BeGreaterThan(attacksNormal + 40, "higher SkillDefinition.MonsterAggressiveness must noticeably increase missile attack frequency");
    }

    [Fact(DisplayName = "DECORATE anon ++/--/for/bFlag/A_CheckBlock, KeepSprite/KeepFrame clearing on ZScript actors, and Name->string Property coercion")]
    public void FrozenAndMidAirSprites_DecorateBlocksFlagsCheckBlockKeepSpriteAndNamePropertyCoercion()
    {
        const string zscript = """
            version "4.10"
            class BaseMonsterZS : Actor
            {
                Default
                {
                    Monster;
                    Health 100;
                    Radius 20;
                    Height 56;
                }
                States
                {
                Spawn:
                    TROO A 2;
                    Loop;
                See:
                    TROO BC 2;
                    Loop;
                Possession:
                    TROO H 2;
                    "####" "#" 3;
                    Goto See;
                Death:
                    TROO M -1;
                    Stop;
                }
            }
            class KeepFrameBloodZS : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                States
                {
                Spawn:
                    TNT1 A 0 NoDelay { frame = 5; }
                    TROO "#" -1;
                    Stop;
                }
            }
            class CasingPropZS : Actor
            {
                string casingspritename;
                Property CasingSprite : casingspritename;
                Default
                {
                    +NOBLOCKMAP;
                    +NOGRAVITY;
                    CasingPropZS.CasingSprite 'TROO';
                }
                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    sprite = GetSpriteIndex(casingspritename);
                }
                States
                {
                Spawn:
                    "####" A -1;
                    Stop;
                }
            }
            """;

        const string decorate = """
            ACTOR TestNail
            {
                Projectile
                Radius 2
                Height 2
                VAR INT USER_LIFETIME;
                VAR INT USER_FORSUM;
                States
                {
                Spawn:
                    MISL A 1
                    Loop
                Death:
                    TNT1 A 0 A_SetUserVar("USER_LIFETIME", 3)
                    TNT1 A 0 {
                        for (USER_FORSUM = 0; USER_FORSUM < 4; USER_FORSUM++) { }
                    }
                Hanging:
                    MISL A 2
                    TNT1 A 0 {
                        USER_LIFETIME--;
                        A_JumpIf(USER_LIFETIME <= 0, "Fade");
                        return A_CheckBlock("Hanging", CBF_NOLINES | CBF_NOACTORS, 0, 0, 0, 0);
                    }
                    // If A_CheckBlock did not jump, fall through to Fade anyway; test blocked jump with CBF_ABSOLUTEPOS on floor:
                Fade:
                    MISL A 1 A_FadeOut(0.5, 1)
                    Wait
                }
            }
            ACTOR TestBlockedNail
            {
                Projectile
                Radius 2
                Height 2
                VAR INT USER_LIFETIME;
                States
                {
                Spawn:
                    MISL A 1
                    Loop
                Death:
                    TNT1 A 0 A_SetUserVar("USER_LIFETIME", 3)
                Hanging:
                    MISL A 2
                    TNT1 A 0 {
                        USER_LIFETIME--;
                        A_JumpIf(USER_LIFETIME <= 0, "Fade");
                        return A_CheckBlock("Hanging", CBF_ABSOLUTEPOS, 0, 0, 0, -9999);
                    }
                Drop:
                    TNT1 A 0 A_ChangeFlag("NOGRAVITY", false)
                Fade:
                    MISL A 1 A_FadeOut(0.5, 1)
                    Wait
                }
            }
            ACTOR TestFloaterAfrit
            {
                Monster
                Health 50
                Radius 24
                Height 56
                +FLOAT
                +NOGRAVITY
                +DONTFALL
                States
                {
                Spawn:
                    HEAD A -1
                    Stop
                Death.Plasma:
                    TNT1 A 0 {
                        bFloatBob = false;
                        bFloat = False;
                        bNoGravity = False;
                    }
                    HEAD L -1
                    Stop
                }
            }
            ACTOR TestDecImp : BaseMonsterZS
            {
            }
            """;

        var world = LoadTestWorld(nameof(FrozenAndMidAirSprites_DecorateBlocksFlagsCheckBlockKeepSpriteAndNamePropertyCoercion), decorate: decorate, zscript: zscript);
        var origin = world.Player.Position;

        // 1. DECORATE anonymous USER_LIFETIME-- + for(...) + A_JumpIf short-circuit over return A_CheckBlock
        var blockedNailDef = world.EntityManager.DefinitionComposer.GetByName("TestBlockedNail")!;
        var nail = world.EntityManager.Create(blockedNailDef, new Vec3D(origin.X + 48, origin.Y, origin.Z + 32), 0, 0, 0, default, initSpawn: true)!;
        nail.FrameState.SetState(nail, blockedNailDef, "Death");
        nail.GetUserVar("USER_LIFETIME").Should().Be(3.0);
        // Save/load round-trip preserves ScriptUserVars
        var nailModel = nail.ToEntityModel(new Helion.Models.EntityModel());
        nailModel.ScriptUserVars.Should().ContainKey("USER_LIFETIME");
        nailModel.ScriptUserVars!["USER_LIFETIME"].Should().Be(3.0);
        // After 2 ticks (1st Hanging iteration), USER_LIFETIME decrements 3 -> 2 and CBF_ABSOLUTEPOS at z=-9999 stays in Hanging
        for (int t = 0; t < 2; t++) world.Tick();
        nail.IsDisposed.Should().BeFalse();
        nail.GetUserVar("USER_LIFETIME").Should().Be(2.0);
        // After 10 more ticks, USER_LIFETIME hits 0, A_JumpIf("Fade") wins over return A_CheckBlock, and nail fades out & disposes
        for (int t = 0; t < 12; t++) world.Tick();
        nail.IsDisposed.Should().BeTrue("DECORATE USER_LIFETIME-- + A_JumpIf(\"Fade\") must short-circuit return A_CheckBlock and dispose the nail");

        // Verify DECORATE for-loop ran to completion
        var forNailDef = world.EntityManager.DefinitionComposer.GetByName("TestNail")!;
        var forNail = world.EntityManager.Create(forNailDef, new Vec3D(origin.X + 64, origin.Y, origin.Z + 32), 0, 0, 0, default, initSpawn: true)!;
        forNail.FrameState.SetState(forNail, forNailDef, "Death");
        forNail.GetUserVar("USER_FORSUM").Should().Be(4.0, "DECORATE for-loop with ++ must execute all iterations");

        // 2. DECORATE anonymous bNoGravity = False / bFloat = False on +DONTFALL floater
        var afritDef = world.EntityManager.DefinitionComposer.GetByName("TestFloaterAfrit")!;
        var afrit = world.EntityManager.Create(afritDef, new Vec3D(origin.X + 96, origin.Y, origin.Z + 80), 0, 0, 0, default, initSpawn: true)!;
        afrit.Flags.NoGravity().Should().BeTrue();
        afrit.Flags.Float().Should().BeTrue();
        world.DamageEntity(afrit, world.Player, 200, DamageType.Normal, customDamageType: "Plasma");
        afrit.Flags.NoGravity().Should().BeFalse("bNoGravity = False in DECORATE anonymous block must clear NoGravity even with +DONTFALL");
        afrit.Flags.Float().Should().BeFalse("bFloat = False in DECORATE anonymous block must clear Float");
        for (int t = 0; t < 40; t++) world.Tick();
        afrit.OnGround.Should().BeTrue("dead floater must fall to the floor after bNoGravity = False");
        afrit.Position.Z.Should().BeApproximately(afrit.Sector.Floor.Z, 0.5);

        // 3. ZScript/DECORATE #### / # KeepSprite & KeepFrame must clear on non-keep frames even when ScriptClass != null
        var impDef = world.EntityManager.DefinitionComposer.GetByName("TestDecImp")!;
        var imp = world.EntityManager.Create(impDef, new Vec3D(origin.X + 128, origin.Y, origin.Z), 0, 0, 0, default, initSpawn: true)!;
        imp.FrameState.SetState(imp, impDef, "Possession");
        for (int t = 0; t < 2; t++) world.Tick();
        // Now on "####" "#" 3: ScriptSpriteIndex & ScriptFrame hold TROO / H(7)
        imp.ScriptSpriteIndex.Should().BeGreaterThanOrEqualTo(0);
        imp.ScriptFrame.Should().Be(7);
        // Advance past "####" "#" 3 into See (TROO B/C): overrides MUST clear!
        for (int t = 0; t < 5; t++) world.Tick();
        imp.ScriptSpriteIndex.Should().Be(-1, "leaving a KeepSprite (####) frame on a ZScript-inherited actor must clear ScriptSpriteIndex");
        imp.ScriptFrame.Should().Be(-1, "leaving a KeepFrame (#) frame on a ZScript-inherited actor must clear ScriptFrame");

        // Intentional KeepFrame (e.g. blood spot `TNT1 A 0 { frame = 5; } TROO "#" -1`) must still preserve ScriptFrame = 5
        var bloodDef = world.EntityManager.DefinitionComposer.GetByName("KeepFrameBloodZS")!;
        var blood = world.EntityManager.Create(bloodDef, new Vec3D(origin.X + 144, origin.Y, origin.Z), 0, 0, 0, default, initSpawn: true)!;
        blood.FrameState.Frame.KeepFrame.Should().BeTrue();
        blood.ScriptFrame.Should().Be(5, "KeepFrame (#) must keep frame set by preceding ZScript state action");

        // 4. ZScript Property with Name literal default assigned to string field (e.g. PB_CasingBase.CasingSprite 'CAS3')
        var casingDef = world.EntityManager.DefinitionComposer.GetByName("CasingPropZS")!;
        var casing = world.EntityManager.Create(casingDef, new Vec3D(origin.X + 160, origin.Y, origin.Z), 0, 0, 0, default, initSpawn: true)!;
        casing.ScriptSpriteIndex.Should().BeGreaterThanOrEqualTo(0);
        world.ArchiveCollection.EntityFrameTable.GetSpriteName(casing.ScriptSpriteIndex)
            .Should().Be("TROO", "Name literal property default assigned to a string field must resolve to its string name, not a numeric Name ID");
    }

    [Fact(DisplayName = "A_FadeOut terminates exponential decay, non-finite Entity fields serialize safely, and dropped weapons pick up for ammo in Solo-Net")]
    public void SaveGameSerializationAndDroppedWeaponPickup_HandlesFadeOutNonFiniteAndSoloNetDrops()
    {
        const string zscript = """
            version "4.10"
            class ExpFadeSmokeZS : Actor
            {
                Default
                {
                    Alpha 0.7;
                    Scale 0.25;
                    +NOGRAVITY;
                    +NOBLOCKMAP;
                    +NOINTERACTION;
                }
                override void Tick()
                {
                    Super.Tick();
                    A_FadeOut(alpha * 0.2, FTF_CLAMP | FTF_REMOVE);
                    scale *= 1.02;
                }
                States
                {
                Spawn:
                    TROO A 1;
                    Loop;
                }
            }
            class NoRemoveFadeZS : Actor
            {
                Default
                {
                    Alpha 0.5;
                    +NOGRAVITY;
                    +NOBLOCKMAP;
                }
                States
                {
                Spawn:
                    TROO A 1 NoDelay A_FadeOut(0.5, 0);
                    TROO A -1;
                    Stop;
                }
            }
            class TestDropAmmoZS : Ammo
            {
                Default
                {
                    Inventory.Amount 15;
                    Inventory.MaxAmount 300;
                    Ammo.BackpackAmount 15;
                    Ammo.BackpackMaxAmount 600;
                    +INVENTORY.IGNORESKILL;
                }
            }
            class TestDropMinigunZS : Weapon
            {
                Default
                {
                    Weapon.AmmoType "TestDropAmmoZS";
                    Weapon.AmmoGive 30;
                    Weapon.AmmoUse 1;
                }
                States
                {
                Spawn:
                    MGUN A -1;
                    Stop;
                Ready:
                    CHGG A 1 A_WeaponReady;
                    Loop;
                Select:
                    CHGG A 1 A_Raise;
                    Loop;
                Deselect:
                    CHGG A 1 A_Lower;
                    Loop;
                Fire:
                    CHGG A 4;
                    Goto Ready;
                }
            }
            class TestWeaponDropperZS : Inventory
            {
                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    let dp = Spawn("TestDropMinigunZS", pos);
                    if (dp && dp is "Weapon")
                    {
                        let wp = Weapon(dp);
                        if (wp)
                            wp.AmmoGive1 = 15;
                    }
                }
                States
                {
                Spawn:
                    TNT1 A 1;
                    Stop;
                }
            }
            """;

        const string decorate = """
            ACTOR TestProxyDropMinigun
            {
                +MISSILE
                +NOBLOCKMAP
                States
                {
                Spawn:
                    TNT1 A 1
                Death:
                    TNT1 A 0 A_SpawnItemEx("TestDropMinigunZS", 0, 0, 0, 0, 0, 0, 0, 32)
                    Stop
                }
            }
            """;

        var world = LoadTestWorld(nameof(SaveGameSerializationAndDroppedWeaponPickup_HandlesFadeOutNonFiniteAndSoloNetDrops), decorate: decorate, zscript: zscript);
        var origin = world.Player.Position;

        // 1. Exponential A_FadeOut(alpha * 0.2, FTF_CLAMP | FTF_REMOVE) must terminate instead of stalling at subnormal float ~3e-45
        var smokeDef = world.EntityManager.DefinitionComposer.GetByName("ExpFadeSmokeZS")!;
        var smoke = world.EntityManager.Create(smokeDef, origin + new Vec3D(32, 0, 0), 0, 0, 0, default, initSpawn: true)!;
        for (int t = 0; t < 120 && !smoke.IsDisposed; t++)
            world.Tick();
        smoke.IsDisposed.Should().BeTrue("exponential A_FadeOut with FTF_REMOVE must destroy the actor before subnormal underflow");

        // 2. A_FadeOut(0.5, 0) without FTF_REMOVE must clamp to 0 without destroying the actor
        var noRemDef = world.EntityManager.DefinitionComposer.GetByName("NoRemoveFadeZS")!;
        var noRem = world.EntityManager.Create(noRemDef, origin + new Vec3D(48, 0, 0), 0, 0, 0, default, initSpawn: true)!;
        for (int t = 0; t < 4; t++)
            world.Tick();
        noRem.IsDisposed.Should().BeFalse("A_FadeOut without FTF_REMOVE (flags=0) must not destroy the actor");
        noRem.Alpha.Should().Be(0f);

        // 3. Non-finite floating-point values on an entity must sanitize and never crash SaveGame.SerializeWorldModel
        noRem.Scale = new Vec2D(double.PositiveInfinity, double.NaN);
        noRem.Velocity = new Vec3D(double.NegativeInfinity, double.PositiveInfinity, double.NaN);
        noRem.SetUserVar("bad_var", double.PositiveInfinity);
        var worldModel = world.ToWorldModel();
        byte[] jsonBytes = Helion.World.Save.SaveGame.SerializeWorldModel(worldModel);
        jsonBytes.Length.Should().BeGreaterThan(0);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize(jsonBytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
        roundTripped.Should().NotBeNull();
        var serializedNoRem = System.Linq.Enumerable.First(roundTripped!.Entities, e => e.Id == noRem.Id);
        double.IsFinite(serializedNoRem.VelocityX).Should().BeTrue();
        double.IsFinite(serializedNoRem.ScaleX ?? 1.0).Should().BeTrue();
        double.IsFinite(serializedNoRem.ScriptUserVars!["bad_var"]).Should().BeTrue();

        // 4. Dropped weapons in Cooperative / Solo-Net must have Flags.Dropped(), honor AmmoGive1, and pick up for ammo when already owned
        var minigunDef = world.EntityManager.DefinitionComposer.GetByName("TestDropMinigunZS")!;
        minigunDef.IsMapPlaceable = true; // Simulate DoomEdNums-assigned weapon like PB_Minigun (23045)
        world.Player.GiveWeapon(minigunDef, giveDefaultAmmo: false, autoSwitch: false);
        world.Player.Inventory.Remove("TestDropAmmoZS", 999);
        world.Player.Inventory.Amount("TestDropAmmoZS").Should().Be(0);

        // 4a. ZScript Actor.Spawn + wp.AmmoGive1 = 15 (PB_MonsterDropBase pattern)
        var dropperDef = world.EntityManager.DefinitionComposer.GetByName("TestWeaponDropperZS")!;
        world.EntityManager.Create(dropperDef, origin + new Vec3D(64, 0, 0), 0, 0, 0, default, initSpawn: false);
        Helion.World.Entities.Entity? zscriptDroppedGun = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition == minigunDef)
                zscriptDroppedGun = e;
        zscriptDroppedGun.Should().NotBeNull();
        zscriptDroppedGun!.Flags.Dropped().Should().BeTrue("ZScript Actor.Spawn on an Inventory weapon must set bDropped = true");
        zscriptDroppedGun.ScriptWeaponAmmoGive1.Should().Be(15, "ZScript wp.AmmoGive1 = 15 must persist on the spawned weapon entity");
        world.PerformItemPickup(world.Player, zscriptDroppedGun);
        zscriptDroppedGun.IsDisposed.Should().BeTrue();
        world.Player.Inventory.Amount("TestDropAmmoZS").Should().Be(15);

        // 4b. DECORATE A_SpawnItemEx from a dropped proxy (DropedMinigun pattern)
        var proxyDef = world.EntityManager.DefinitionComposer.GetByName("TestProxyDropMinigun")!;
        var proxy = world.EntityManager.Create(proxyDef, origin + new Vec3D(80, 0, 0), 0, 0, 0, default, initSpawn: false, beforeInit: e => e.Flags.SetDropped())!;
        for (int t = 0; t < 4; t++)
            world.Tick();
        Helion.World.Entities.Entity? proxyDroppedGun = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition == minigunDef)
                proxyDroppedGun = e;
        proxyDroppedGun.Should().NotBeNull();
        proxyDroppedGun!.Flags.Dropped().Should().BeTrue("DECORATE A_SpawnItemEx from a dropped proxy must propagate bDropped = true");
        world.PerformItemPickup(world.Player, proxyDroppedGun);
        proxyDroppedGun.IsDisposed.Should().BeTrue();
        world.Player.Inventory.Amount("TestDropAmmoZS").Should().Be(45);
    }

    [Fact(DisplayName = "Re-entrant A_Explode corpse gib waves get per-callback VM instruction budgets, infinite loops still abort, and custom stat buckets compact interior dead entries")]
    public void ReentrantExplosionGibWave_DoesNotExhaustInstructionLimitAndCompactsCustomStatBuckets()
    {
        const string zscript = """
            version "4.10"
            const TEST_GORE_STAT = 110;
            class TestGoreGibZS : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                override void BeginPlay()
                {
                    ChangeStatNum(TEST_GORE_STAT);
                    ThinkerIterator it = ThinkerIterator.Create("Actor", TEST_GORE_STAT);
                    Actor mo;
                    int count = 0;
                    while (mo = Actor(it.Next()))
                        count++;
                    while (count > 200)
                    {
                        it.Reinit();
                        if (mo = Actor(it.Next()))
                        {
                            mo.Destroy();
                            count--;
                        }
                    }
                    Super.BeginPlay();
                }
                States
                {
                Spawn:
                    TROO A -1;
                    Stop;
                }
            }
            class TestExplodingCorpseZS : Actor
            {
                Default
                {
                    Health 10;
                    Radius 20;
                    Height 16;
                    +SHOOTABLE;
                    +CORPSE;
                    -SOLID;
                }
                States
                {
                Spawn:
                    TROO M -1;
                    Stop;
                Death:
                    TNT1 A 0 {
                        for (int i = 0; i < 8; i++)
                            A_SpawnItemEx("TestGoreGibZS", 0, 0, 4, 0, 0, 0, 0, 32);
                    }
                    TROO N -1;
                    Stop;
                }
            }
            class TestStompBlastZS : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                States
                {
                Spawn:
                    TNT1 A 0 NoDelay { A_Explode(500, 256, 0); }
                    Stop;
                }
            }
            class TestOuterRunawaySpawnerZS : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                void RunForever()
                {
                    while (true)
                        Spawn("TestGoreGibZS", pos);
                }
                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }
            class TestBadInnerLoopGibZS : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                override void BeginPlay()
                {
                    while (true) { }
                }
                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }
            class TestPoisonCorpseZS : Actor
            {
                Default { Health 10; Radius 20; Height 16; +SHOOTABLE; +CORPSE; -SOLID; }
                States
                {
                Spawn:
                    TROO M -1;
                    Stop;
                Death:
                    TNT1 A 0 { A_SpawnItemEx("TestBadInnerLoopGibZS", 0, 0, 4, 0, 0, 0, 0, 32); }
                    TROO N -1;
                    Stop;
                }
            }
            """;

        var world = LoadTestWorld(nameof(ReentrantExplosionGibWave_DoesNotExhaustInstructionLimitAndCompactsCustomStatBuckets), zscript: zscript);
        var rt = world.ZScriptRuntime!;
        var origin = world.Player.Position;

        // Pre-populate custom stat bucket with 200 live gibs (oldest stays alive for interior compaction check)
        var gibDef = world.EntityManager.DefinitionComposer.GetByName("TestGoreGibZS")!;
        var oldest = world.EntityManager.Create(gibDef, origin + new Vec3D(200, 0, 0), 0, 0, 0, default, initSpawn: false)!;
        var transientGibs = new List<Helion.World.Entities.Entity>();
        for (int i = 0; i < 199; i++)
            transientGibs.Add(world.EntityManager.Create(gibDef, origin + new Vec3D(200, 0, 0), 0, 0, 0, default, initSpawn: false)!);

        // Destroy 180 interior gibs while keeping oldest alive, then trigger compaction via next spawn
        for (int i = 0; i < 180; i++)
            world.EntityManager.Destroy(transientGibs[i]);
        world.EntityManager.Create(gibDef, origin + new Vec3D(200, 0, 0), 0, 0, 0, default, initSpawn: false);
        var statBucket = rt.GetCustomStatBucket(110)!;
        statBucket.Items.Count.Should().BeLessThan(60, "ZScriptCustomStatBucket must compact interior dead tombstones even while oldest entry stays alive");
        oldest.IsDisposed.Should().BeFalse();

        // Refill to 200 live gibs and tighten VM instruction limit to 50,000 so flat accumulation across
        // 20 corpses * 8 gibs * 200 iterations (~400,000+ instructions) would guaranteed abort without scoping
        for (int i = 0; i < 185; i++)
            world.EntityManager.Create(gibDef, origin + new Vec3D(200, 0, 0), 0, 0, 0, default, initSpawn: false);

        var memTarget = new NLog.Targets.MemoryTarget("reentrant_vm_diag") { Layout = "${level}|${message}" };
        var rule = new NLog.Config.LoggingRule("*", NLog.LogLevel.Error, memTarget);
        NLog.LogManager.Configuration ??= new NLog.Config.LoggingConfiguration();
        NLog.LogManager.Configuration.AddTarget(memTarget);
        NLog.LogManager.Configuration.LoggingRules.Add(rule);
        NLog.LogManager.ReconfigExistingLoggers();

        int prevLimit = rt.Vm.InstructionLimit;
        rt.Vm.InstructionLimit = 50_000;
        try
        {
            var corpseDef = world.EntityManager.DefinitionComposer.GetByName("TestExplodingCorpseZS")!;
            for (int i = 0; i < 20; i++)
                world.EntityManager.Create(corpseDef, origin + new Vec3D(64 + (i % 5) * 4, (i / 5) * 4, 0), 0, 0, 0, default, initSpawn: false);

            var blastDef = world.EntityManager.DefinitionComposer.GetByName("TestStompBlastZS")!;
            world.EntityManager.Create(blastDef, origin + new Vec3D(64, 0, 8), 0, 0, 0, default, initSpawn: false);

            memTarget.Logs.Should().BeEmpty("A_Explode gibbing 20 corpses (160 QueueGore scans) must not exceed per-callback VM instruction budget");

            // One inner callback hitting the watchdog must NOT poison subsequent healthy corpses in the same A_Explode
            var poisonDef = world.EntityManager.DefinitionComposer.GetByName("TestPoisonCorpseZS")!;
            var poisonCorpse = world.EntityManager.Create(poisonDef, origin + new Vec3D(64, 0, 0), 0, 0, 0, default, initSpawn: false)!;
            var healthyCorpse = world.EntityManager.Create(corpseDef, origin + new Vec3D(68, 0, 0), 0, 0, 0, default, initSpawn: false)!;
            world.EntityManager.Create(blastDef, origin + new Vec3D(66, 0, 8), 0, 0, 0, default, initSpawn: false);
            poisonCorpse.IsDead().Should().BeTrue();
            healthyCorpse.IsDead().Should().BeTrue();
            memTarget.Logs.Count.Should().Be(1, "only the single infinite-loop gib must abort; subsequent healthy corpses in A_Explode must succeed");

            // An infinite outer loop calling Spawn must still abort cleanly
            var runawayDef = world.EntityManager.DefinitionComposer.GetByName("TestOuterRunawaySpawnerZS")!;
            var runaway = world.EntityManager.Create(runawayDef, origin + new Vec3D(96, 0, 0), 0, 0, 0, default, initSpawn: false)!;
            var runMethod = runaway.ScriptInstance!.Class.FindMethod("RunForever")!;
            Action act = () => rt.Vm.InvokeMethod(runMethod, runaway.ScriptInstance, ReadOnlySpan<Helion.ZScript.Runtime.ZScriptValue>.Empty);
            act.Should().Throw<Helion.ZScript.Runtime.ZScriptVmAbortException>()
                .WithMessage("*exceeded instruction limit*");
        }
        finally
        {
            rt.Vm.InstructionLimit = prevLimit;
            NLog.LogManager.Configuration?.LoggingRules.Remove(rule);
            NLog.LogManager.Configuration?.RemoveTarget("reentrant_vm_diag");
            NLog.LogManager.ReconfigExistingLoggers();
        }
    }

    private sealed class InMemoryTextEntry(string path, string content)
        : Helion.Resources.Archives.Entries.Entry(new Helion.Resources.Archives.Entries.EntryPath(path), Helion.Resources.ResourceNamespace.Global, 0)
    {
        private readonly byte[] m_bytes = System.Text.Encoding.UTF8.GetBytes(content);
        public override Helion.Resources.Archives.Archive Parent => null!;
        public override byte[] ReadData() => m_bytes;
        public override byte[] ReadDataAsync() => m_bytes;
        public override System.IO.Stream GetStream() => new System.IO.MemoryStream(m_bytes, writable: false);
        public override void ExtractToFile(string path) => System.IO.File.WriteAllBytes(path, m_bytes);
    }
}
