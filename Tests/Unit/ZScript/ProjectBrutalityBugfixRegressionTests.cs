using System;
using System.IO;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Geometry.Vectors;
using Helion.Layer.Worlds;
using Helion.Maps.Shared;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Util;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Physics;
using Helion.ZScript.Runtime;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class ProjectBrutalityBugfixRegressionTests
{
    private const string EngineRegressionZScript = """
        version "4.14"

        class RegSmokeTicker : Actor
        {
            int tickedSteps;
            bool sawNullNext;

            Default
            {
                +NOINTERACTION
                +NOBLOCKMAP
                +NOGRAVITY
            }

            override void Tick()
            {
                if (IsFrozen())
                    return;

                tickedSteps++;
                if (tics != -1)
                {
                    tics--;
                    if (tics <= 0)
                    {
                        if (CurState != null && CurState.NextState == null)
                            sawNullNext = true;
                        if (!SetState(CurState.NextState))
                            return;
                    }
                }
            }

            States
            {
            Spawn:
                BAL1 A 2;
                BAL1 B 2;
                BAL1 C 2;
                Stop;
            }
        }

        class RegActorBouncer : Actor
        {
            int actorBounceHits;
            int planeBounceHits;
            int wallBounceHits;

            Default
            {
                Radius 4;
                Height 4;
                Speed 12;
                Gravity 0.8;
                BounceType "Doom";
                BounceFactor 0.5;
                WallBounceFactor 0.5;
                BounceCount 8;
                +MISSILE
                -NOGRAVITY
                +BOUNCEONACTORS
                +ALLOWBOUNCEONACTORS
                +NOTELEPORT
            }

            override int SpecialBounceHit(Actor bounceMobj, Line bounceLine, SecPlane bouncePlane)
            {
                if (bounceMobj != null)
                    actorBounceHits++;
                else if (bounceLine != null)
                    wallBounceHits++;
                else
                    planeBounceHits++;
                return -1;
            }

            States
            {
            Spawn:
                BAL1 A 1;
                Loop;
            Death:
                BAL1 B -1;
                Stop;
            }
        }

        class RegSolidDummy : Actor
        {
            Default
            {
                Radius 20;
                Height 56;
                Health 1000;
                +SOLID
                +SHOOTABLE
                +ISMONSTER
            }
            States
            {
            Spawn:
                POSS A -1;
                Stop;
            }
        }

        class RegNoPainAndDeadGuardActor : Actor
        {
            int dieCount;

            Default
            {
                Radius 20;
                Height 56;
                Health 30;
                +SOLID
                +SHOOTABLE
                +ISMONSTER
                +NOPAIN
            }

            override void Die(Actor source, Actor inflictor, int dmgflags, Name MeansOfDeath)
            {
                dieCount++;
                Super.Die(source, inflictor, dmgflags, MeansOfDeath);
            }

            void ToggleNoPain(bool val)
            {
                bNOPAIN = val;
            }

            States
            {
            Spawn:
                POSS A -1;
                Stop;
            Death:
                POSS H 5;
                POSS I 5;
                POSS J -1;
                Stop;
            }
        }

        class RegKillerToken : Inventory
        {
            Default
            {
                Inventory.MaxAmount 10;
            }
        }

        class RegInfightVictim : Actor
        {
            Default
            {
                Radius 20;
                Height 56;
                Health 20;
                +SOLID
                +SHOOTABLE
                +ISMONSTER
            }

            States
            {
            Spawn:
                POSS A -1;
                Stop;
            Death:
                POSS H 2 A_GiveToTarget("RegKillerToken", 1);
                POSS I -1;
                Stop;
            }
        }

        class RegActionSpecialActor : Actor
        {
            Default
            {
                Radius 20;
                Height 56;
                Health 50;
                +SOLID
                +SHOOTABLE
                +ISMONSTER
            }

            void DoRollThrust()
            {
                bNODROPOFF = true;
                ThrustThing(angle * 256 / 360 + 192, 13, 0, 0);
                ThrustThingZ(0, 20, 0, 0);
                Thing_ChangeTID(0, 777);
            }

            void DoHealAndDamage()
            {
                Health = 20;
                HealThing(15, 50);
                DamageThing(5);
            }

            States
            {
            Spawn:
                POSS A -1;
                Stop;
            }
        }

        class RegVisibilityProbe : Actor
        {
            int visibleNarrow;
            int visibleAllAround;
            int visibleMinMax;
            int losDefault;
            int losCloseNoJump;
            int losCloseNoFov;
            int losDeadNoJump;

            Default
            {
                Radius 20;
                Height 56;
                Health 100;
                +SOLID
                +SHOOTABLE
                +ISMONSTER
            }

            void ProbeVisibility(Actor viewer)
            {
                LookExParams narrow;
                narrow.FOV = 2;
                visibleNarrow = viewer.IsVisible(self, false, narrow) ? 1 : 0;
                visibleAllAround = viewer.IsVisible(self, true, narrow) ? 1 : 0;

                LookExParams ranged;
                ranged.FOV = 180;
                ranged.minDist = 80;
                ranged.maxDist = 200;
                visibleMinMax = viewer.IsVisible(self, false, ranged) ? 1 : 0;
            }

            void ProbeTargetLOS(double fov, double distMax, double distClose)
            {
                losDefault = CheckIfInTargetLOS(fov, 0, distMax, distClose) ? 1 : 0;
                losCloseNoJump = CheckIfInTargetLOS(fov, JLOSF_CLOSENOJUMP, distMax, distClose) ? 1 : 0;
                losCloseNoFov = CheckIfInTargetLOS(fov, JLOSF_CLOSENOFOV, distMax, distClose) ? 1 : 0;
                losDeadNoJump = CheckIfInTargetLOS(fov, JLOSF_DEADNOJUMP, distMax, distClose) ? 1 : 0;
            }

            States
            {
            Spawn:
                POSS A -1;
                Stop;
            }
        }

        class RegFlashOverlayWeapon : Weapon
        {
            States
            {
            Ready:
                PISG A 1 A_WeaponReady(WRF_NOSWITCH);
                Loop;
            Deselect:
                PISG A 1 A_Lower;
                Loop;
            Select:
                PISG A 1 A_Raise;
                Loop;
            Fire:
                PISG B 1 { A_Overlay(-5, "DelayedFlash"); A_GunFlash; }
                PISG C 3;
                Goto Ready;
            DelayedFlash:
                PISF A 1 Bright;
                PISF A 1 Bright A_GunFlash;
                Stop;
            Flash:
                PISF A 1 Bright;
                Stop;
            }
        }

        class RegPlayerLinkProbe : Actor
        {
            int hasPlayerLink;

            void CheckHasPlayer(Actor other)
            {
                hasPlayerLink = other != null && other.player != null ? 1 : 0;
            }

            States
            {
            Spawn:
                TNT1 A -1;
                Stop;
            }
        }

        class RegVectorSwizzleActor : Actor
        {
            Vector3 storedVec;
            double outLocalX, outLocalY, outLocalZ, outLocalW;
            double outStoredX, outStoredY, outStoredZ;

            double PolluteFloatRegs(double p)
            {
                double a = (-p * 2.0) + 230.0;
                double b = a + 17.5;
                double c = b - 3.25;
                double d = c + 9.0;
                return a + b + c + d;
            }

            void ZeroOwnerVelXY(Actor target)
            {
                PolluteFloatRegs(-13.43327);
                target.vel.xy *= 0;
            }

            void SetSelfVelSwizzles()
            {
                PolluteFloatRegs(-25.0);
                vel.xy = (3.5, -4.5);
                vel.xz += (1.5, 2.0);
            }

            void MutateLocalAndStoredVectors()
            {
                PolluteFloatRegs(-40.0);
                Vector4 v = (1.0, 2.0, 3.0, 99.0);
                v.xy = v.yx; // alias-safe swap -> (2, 1, 3, 99)
                v.xyz *= 2.0; // -> (4, 2, 6, 99) preserving w!
                outLocalX = v.x;
                outLocalY = v.y;
                outLocalZ = v.z;
                outLocalW = v.w;

                storedVec.xy = (7.0, 8.0); // initially SharedZero; must write back!
                storedVec.z = -5.0;
                outStoredX = storedVec.x;
                outStoredY = storedVec.y;
                outStoredZ = storedVec.z;
            }

            States
            {
            Spawn:
                TNT1 A -1;
                Stop;
            }
        }

        class RegSelfClearOverlayWeapon : Weapon
        {
            int enteredExec;
            int clobberedByFallthrough;
            int siblingTicks;
            int deferredExecTriggered;
            int deferredClobbered;
            int execOverlayId;

            action void TriggerExecAndClearSelf()
            {
                invoker.enteredExec++;
                A_Overlay(PSP_WEAPON, "ExecState");
                A_ClearOverlays(-998, -997);
            }

            action void TriggerDeferredSelfClear()
            {
                invoker.deferredExecTriggered++;
                A_Overlay(PSP_WEAPON, "ExecState");
                A_ClearOverlays(-995, -995);
            }

            States
            {
            Select:
                PISG A 1 A_Raise(999);
                Loop;
            Deselect:
                PISG A 1 A_Lower(999);
                Loop;
            Ready:
                TNT1 A 0 {
                    A_Overlay(-777, "TriggerOverlay");
                    A_Overlay(-776, "SiblingOverlay");
                }
            ReadyLoop:
                PISG A 1 A_WeaponReady;
                Loop;
            Fire:
                PISG B 1;
                Goto ReadyLoop;
            TriggerOverlay:
                TNT1 A 1 {
                    if (player.cmd.buttons & BT_USER2)
                        A_Overlay(-998, "QuickAction");
                    if (player.cmd.buttons & BT_USER3)
                        A_Overlay(-995, "DeferredAction");
                }
                Loop;
            SiblingOverlay:
                TNT1 A 1 {
                    invoker.siblingTicks++;
                }
                Loop;
            QuickAction:
                TNT1 A 0 A_ClearOverlays(-7, 65);
                TNT1 AAA 0 TriggerExecAndClearSelf();
                TNT1 A 0 {
                    invoker.clobberedByFallthrough++;
                    A_Overlay(PSP_WEAPON, "ClobberState");
                }
                PISG C 5;
                Stop;
            DeferredAction:
                TNT1 A 1;
                TNT1 A 0 TriggerDeferredSelfClear();
                TNT1 A 0 {
                    invoker.deferredClobbered++;
                    A_Overlay(PSP_WEAPON, "ClobberState");
                }
                PISG D 5;
                Stop;
            ExecState:
                TNT1 A 0 {
                    invoker.execOverlayId = OverlayID();
                }
                PISG E 6;
                Goto ReadyLoop;
            ClobberState:
                PISG F 6;
                Goto ReadyLoop;
            }
        }
        """;

    private static SinglePlayerWorld LoadEngineTestWorld(string testName)
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            testName,
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(EngineRegressionZScript, "reg_bugfixes.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.EntityDefinitionComposer.LoadModDefinitions();
                archives.Definitions.FinalizeZScriptAfterDecorate(archives.EntityDefinitionComposer);
            });
        world.ZScriptRuntime!.Program.HasErrors.Should().BeFalse(string.Join("\n", world.ZScriptRuntime.Program.Diagnostics));
        return world;
    }

    private static ZScriptValue CallMethod(ZScriptWorldRuntime rt, Entity entity, string methodName, params ZScriptValue[] args)
    {
        var obj = rt.GetOrWrapEntity(entity);
        var method = obj.Class.FindMethod(methodName);
        method.Should().NotBeNull($"method {methodName} must exist on {obj.Class.Name}");
        return rt.Vm.InvokeMethod(method!, obj, args);
    }

    private static ZScriptValue ReadField(ZScriptObject obj, string fieldName)
    {
        var field = obj.Class.FindField(fieldName);
        field.Should().NotBeNull($"field {fieldName} must exist on {obj.Class.Name}");
        return obj.GetScriptField(field!);
    }

    [Fact(DisplayName = "State.NextState returns null on Stop frame and SetState(null) destroys non-player actors")]
    public void StateNextStateAndSetStateNullDestroyActor()
    {
        using var world = LoadEngineTestWorld(nameof(StateNextStateAndSetStateNullDestroyActor));
        var smoke = world.EntityManager.Create("RegSmokeTicker", new Vec3D(0, 0, 32))!;
        var obj = world.ZScriptRuntime!.GetOrWrapEntity(smoke);

        for (int i = 0; i < 15 && !smoke.IsDisposed; i++)
            world.Tick();

        smoke.IsDisposed.Should().BeTrue("SetState(CurState.NextState) on a Stop frame must pass null and destroy the actor");
        ReadField(obj, "sawNullNext").AsBool().Should().BeTrue("CurState.NextState must return null on a Stop frame");
        ReadField(obj, "tickedSteps").AsInt().Should().BeLessThanOrEqualTo(8, "smoke actor must terminate right after its 3x2-tic sequence");
    }

    [Fact(DisplayName = "+BOUNCEONACTORS missiles bounce off actors without freezing midair and invoke SpecialBounceHit")]
    public void BounceOnActorsAndSpecialBounceHit()
    {
        using var world = LoadEngineTestWorld(nameof(BounceOnActorsAndSpecialBounceHit));
        var origin = world.Player.Position;
        var dummy = world.EntityManager.Create("RegSolidDummy", origin + new Vec3D(64, 0, 0))!;
        var casing = world.EntityManager.Create("RegActorBouncer", origin + new Vec3D(24, 0, 40))!;
        casing.Velocity = new Vec3D(12, 0, 2);
        var obj = world.ZScriptRuntime!.GetOrWrapEntity(casing);

        for (int i = 0; i < 90; i++)
            world.Tick();

        casing.IsDisposed.Should().BeFalse();
        ReadField(obj, "actorBounceHits").AsInt().Should().BeGreaterThan(0, "casing hitting solid actor must invoke SpecialBounceHit with bounceMobj != null");
        ReadField(obj, "planeBounceHits").AsInt().Should().BeGreaterThan(0, "casing bouncing on floor must invoke SpecialBounceHit for floor bounce");
        casing.OnGround.Should().BeTrue("bounced casing must fall under gravity and settle on the floor rather than floating midair");
        casing.Position.Z.Should().BeApproximately(casing.HighestFloorZ, 1.0);
        world.EntityManager.Destroy(dummy);
    }

    [Fact(DisplayName = "Entity.Damage ignores already-dead actors (Health <= 0) and ZScript bNOPAIN syncs ZDoomEntityFlags.NoPain")]
    public void DamageAlreadyDeadGuardAndNoPainFlagSync()
    {
        using var world = LoadEngineTestWorld(nameof(DamageAlreadyDeadGuardAndNoPainFlagSync));
        var rt = world.ZScriptRuntime!;
        var actor = world.EntityManager.Create("RegNoPainAndDeadGuardActor", new Vec3D(96, 0, 0))!;
        var obj = rt.GetOrWrapEntity(actor);

        // Verify bNOPAIN syncs with ZDoomEntityFlags.NoPain
        (actor.ZDoomFlags & ZDoomEntityFlags.NoPain).Should().NotBe(0);
        CallMethod(rt, actor, "ToggleNoPain", ZScriptValue.FromBool(false));
        (actor.ZDoomFlags & ZDoomEntityFlags.NoPain).Should().Be(0, "setting bNOPAIN = false must clear ZDoomEntityFlags.NoPain");
        actor.ScriptNoPain.Should().BeFalse();

        CallMethod(rt, actor, "ToggleNoPain", ZScriptValue.FromBool(true));
        (actor.ZDoomFlags & ZDoomEntityFlags.NoPain).Should().NotBe(0, "setting bNOPAIN = true must set ZDoomEntityFlags.NoPain");
        actor.ScriptNoPain.Should().BeTrue();

        // Kill actor once, then apply secondary hits while already dead (Health <= 0)
        world.DamageEntity(actor, world.Player, 50, DamageType.Normal, Thrust.None).Should().BeTrue();
        actor.IsDead().Should().BeTrue();
        ReadField(obj, "dieCount").AsInt().Should().Be(1);

        // Advance partway through Death animation
        for (int i = 0; i < 6; i++)
            world.Tick();
        int midDeathFrame = actor.FrameState.FrameIndex;

        // Post-mortem damage must return false and NEVER re-enter Die / restart Death state
        world.DamageEntity(actor, world.Player, 25, DamageType.Normal, Thrust.None).Should().BeFalse();
        world.DamageEntity(actor, world.Player, 100, DamageType.AlwaysApply, Thrust.None).Should().BeFalse();
        ReadField(obj, "dieCount").AsInt().Should().Be(1, "already-dead actors must not re-enter Die()");
        actor.FrameState.FrameIndex.Should().Be(midDeathFrame, "already-dead actors must not restart Death state");
    }

    [Fact(DisplayName = "Killing a monster sets its Target to the actual killer before Death states run (infighting credit)")]
    public void KillSetsTargetToActualKillerForInfighting()
    {
        using var world = LoadEngineTestWorld(nameof(KillSetsTargetToActualKillerForInfighting));
        var victim = world.EntityManager.Create("RegInfightVictim", new Vec3D(64, 0, 0))!;
        var killerMonster = world.EntityManager.Create("RegSolidDummy", new Vec3D(128, 0, 0))!;

        // Victim is locked onto Player with high Threshold, but gets killed by killerMonster
        victim.SetTarget(world.Player);
        victim.Threshold = 100;

        world.DamageEntity(victim, killerMonster, 50, DamageType.Normal, Thrust.None).Should().BeTrue();
        for (int i = 0; i < 5; i++)
            world.Tick();

        victim.Target().Should().BeSameAs(killerMonster, "AActor::Die must set Target to actual killer before entering Death states");
        ZScriptWorldRuntime.CountScriptInventory(killerMonster, "RegKillerToken").Should().Be(1,
            "A_GiveToTarget in victim's Death state must credit killerMonster, not the previous target (Player)");
        ZScriptWorldRuntime.CountScriptInventory(world.Player, "RegKillerToken").Should().Be(0);
    }

    [Fact(DisplayName = "ZScript Actor action specials (ThrustThing, ThrustThingZ, Thing_ChangeTID, HealThing, DamageThing) and bNODROPOFF execute properly")]
    public void ZScriptActionSpecialsThrustThingAndNoDropoff()
    {
        using var world = LoadEngineTestWorld(nameof(ZScriptActionSpecialsThrustThingAndNoDropoff));
        var rt = world.ZScriptRuntime!;
        var actor = world.EntityManager.Create("RegActionSpecialActor", new Vec3D(64, 0, 0))!;
        actor.AngleRadians = 0.0; // Facing East (+X)

        // ThrustThing(0 + 192, 13) thrusts South (-Y, 270 deg) at speed 13; ThrustThingZ(0, 20) sets Vel.Z = 5; Thing_ChangeTID sets TID = 777
        CallMethod(rt, actor, "DoRollThrust");

        (actor.ZDoomFlags & ZDoomEntityFlags.NoDropoff).Should().NotBe(0, "bNODROPOFF = true must set ZDoomEntityFlags.NoDropoff");
        actor.Velocity.X.Should().BeApproximately(0.0, 1e-4);
        actor.Velocity.Y.Should().BeApproximately(-13.0, 1e-4, "ThrustThing(192, 13) must thrust sideways along -Y");
        actor.Velocity.Z.Should().BeApproximately(5.0, 1e-4, "ThrustThingZ(0, 20, 0, 0) must set Vel.Z = 20 / 4 = 5");
        actor.ThingId.Should().Be(777, "Thing_ChangeTID(0, 777) must update actor TID");

        // HealThing(15, 50) + DamageThing(5) from Health=20 -> 20 + 15 - 5 = 30
        CallMethod(rt, actor, "DoHealAndDamage");
        actor.Health.Should().Be(30);
    }

    [Fact(DisplayName = "Actor.IsVisible(LookExParams) and CheckIfInTargetLOS honor FOV, minDist, maxDist, dist_close, and JLOSF flags")]
    public void ActorIsVisibleAndJumpIfInTargetLOSRespectFovAndCloseDist()
    {
        using var world = LoadEngineTestWorld(nameof(ActorIsVisibleAndJumpIfInTargetLOSRespectFovAndCloseDist));
        var rt = world.ZScriptRuntime!;
        var viewer = world.Player;
        var basePos = viewer.Position;
        viewer.AngleRadians = 0.0; // Facing East (+X)

        var probe = world.EntityManager.Create("RegVisibilityProbe", basePos + new Vec3D(120, 0, 0))!;
        var obj = rt.GetOrWrapEntity(probe);
        probe.SetTarget(viewer);

        // 1. Viewer aimed directly at probe (0 deg off) at distance 120 (within [80, 200])
        CallMethod(rt, probe, "ProbeVisibility", ZScriptValue.FromRef(rt.GetOrWrapEntity(viewer)));
        ReadField(obj, "visibleNarrow").AsInt().Should().Be(1, "probe dead-ahead must pass FOV=2 visibility check");
        ReadField(obj, "visibleAllAround").AsInt().Should().Be(1);
        ReadField(obj, "visibleMinMax").AsInt().Should().Be(1, "distance 120 is within [80, 200]");

        // 2. Viewer turned 20 deg away -> fails FOV=2, passes allaround=true
        viewer.AngleRadians = 20.0 * Math.PI / 180.0;
        CallMethod(rt, probe, "ProbeVisibility", ZScriptValue.FromRef(rt.GetOrWrapEntity(viewer)));
        ReadField(obj, "visibleNarrow").AsInt().Should().Be(0, "probe 20 deg off crosshair must fail FOV=2 check");
        ReadField(obj, "visibleAllAround").AsInt().Should().Be(1, "allaround=true must bypass FOV");

        // 3. Probe too close (dist=40 < minDist=80) -> fails ranged minDist check
        viewer.AngleRadians = 0.0;
        probe.Position = basePos + new Vec3D(40, 0, 0);
        CallMethod(rt, probe, "ProbeVisibility", ZScriptValue.FromRef(rt.GetOrWrapEntity(viewer)));
        ReadField(obj, "visibleMinMax").AsInt().Should().Be(0, "distance 40 < minDist 80 must fail");

        // 4. CheckIfInTargetLOS: target facing away (180 deg), probe at dist=50 with dist_max=130, dist_close=60
        viewer.AngleRadians = Math.PI; // Facing West (-X), away from probe at +X
        probe.Position = basePos + new Vec3D(50, 0, 0);
        CallMethod(rt, probe, "ProbeTargetLOS",
            ZScriptValue.FromFloat(90.0), ZScriptValue.FromFloat(130.0), ZScriptValue.FromFloat(60.0));
        ReadField(obj, "losDefault").AsInt().Should().Be(0, "target looking 180 deg away must fail 90-deg FOV check");
        ReadField(obj, "losCloseNoFov").AsInt().Should().Be(1, "JLOSF_CLOSENOFOV must ignore FOV within dist_close=60");

        // 5. Target facing probe directly at dist=50 (< dist_close=60): JLOSF_CLOSENOJUMP blocks jump
        viewer.AngleRadians = 0.0;
        CallMethod(rt, probe, "ProbeTargetLOS",
            ZScriptValue.FromFloat(90.0), ZScriptValue.FromFloat(130.0), ZScriptValue.FromFloat(60.0));
        ReadField(obj, "losDefault").AsInt().Should().Be(1);
        ReadField(obj, "losCloseNoJump").AsInt().Should().Be(0, "JLOSF_CLOSENOJUMP must suppress jump when dist < dist_close");

        // 6. Probe moved to dist=100 (between dist_close=60 and dist_max=130): JLOSF_CLOSENOJUMP now succeeds
        probe.Position = basePos + new Vec3D(100, 0, 0);
        CallMethod(rt, probe, "ProbeTargetLOS",
            ZScriptValue.FromFloat(90.0), ZScriptValue.FromFloat(130.0), ZScriptValue.FromFloat(60.0));
        ReadField(obj, "losCloseNoJump").AsInt().Should().Be(1, "JLOSF_CLOSENOJUMP must allow jump when dist >= dist_close and <= dist_max");

        // 7. Dead target + JLOSF_DEADNOJUMP -> returns false
        viewer.Health = 0;
        CallMethod(rt, probe, "ProbeTargetLOS",
            ZScriptValue.FromFloat(90.0), ZScriptValue.FromFloat(130.0), ZScriptValue.FromFloat(60.0));
        ReadField(obj, "losDeadNoJump").AsInt().Should().Be(0, "JLOSF_DEADNOJUMP must suppress jump when target is dead");
    }

    [Fact(DisplayName = "Project Brutality 0.4.1 regression: Z_TiltMe decay, smoke lifetime, casing bounce, Javelin respawn cap, infighting credit, sideways roll, and scientist FOV")]
    public void ProjectBrutalityEndToEndBugfixRegressions()
    {
        const string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        const string pbPath = @"E:\source\repos\Helion\Wads\Project_Brutality-0.4.1.zip";
        if (!File.Exists(doom2Path) || !File.Exists(pbPath))
            return;

        var archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pbPath);
        var map = SharedModTestCache.GetOrBuildMap(archives, "MAP01");
        var config = WorldAllocator.CreateConfig();
        config.SlowTick.Enabled.Set(false);
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Hard)!;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
            new Profiler(), mapDef, skillDef, map, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(true);
        WorldStatic.SlowTickEnabled = false;

        var rt = world.ZScriptRuntime!;
        var plr = world.Player;
        plr.Position = new Vec3D(-96, 784, 56);
        plr.AngleRadians = Math.PI * 0.5;
        var openPos = new Vec3D(-96, 940, 56);

        // Clear stock map monsters for isolated deterministic checks
        for (var e = world.EntityManager.Head; e != null;)
        {
            var nxt = e.Next;
            if (!e.IsPlayer)
                world.EntityManager.Destroy(e);
            e = nxt;
        }
        world.Tick();

        // 1. Bug 1: Z_TiltMe is present and decays weapon-fire camera roll back to 0 even with tilt CVars OFF
        ZScriptWorldRuntime.CountScriptInventory(plr, "Z_TiltMe").Should().BeGreaterThan(0,
            "Z_TiltMe handler must be attached on PlayerEntered");
        // Let PB's start-of-game helmet equip animation finish first
        for (int i = 0; i < 160; i++)
            world.Tick();
        rt.SetOrCreateCVar("sv_strafetilt", Helion.Resources.Definitions.ZDoom.CVarInfoType.Bool, "false");
        rt.SetOrCreateCVar("sv_movetilt", Helion.Resources.Definitions.ZDoom.CVarInfoType.Bool, "false");
        rt.SetOrCreateCVar("sv_turntilt", Helion.Resources.Definitions.ZDoom.CVarInfoType.Bool, "false");
        plr.RollRadians = 0.08;
        for (int i = 0; i < 25; i++)
            world.Tick();
        Math.Abs(plr.RollRadians).Should().BeLessThan(1e-3, "Z_TiltMe must decay weapon-fire camera roll back to 0");

        // 2. Bug 2: Smoke/VFX actors (PB_GunFireSmoke_Var4 & PB_GunFireSmoke_FastCloud via Stop, PB_GunFireSmoke via A_FadeOut) terminate cleanly
        // Note: EntityManager pools/recycles destroyed Entity objects, so check IsDisposed || Id != originalId.
        var smoke1 = world.EntityManager.Create("PB_GunFireSmoke_Var4", openPos)!;
        int smoke1Id = smoke1.Id;
        var smoke2 = world.EntityManager.Create("PB_GunFireSmoke_FastCloud", openPos + new Vec3D(32, 0, 24))!;
        int smoke2Id = smoke2.Id;
        var smoke3 = world.EntityManager.Create("PB_GunFireSmoke", openPos + new Vec3D(-32, 0, 16))!;
        int smoke3Id = smoke3.Id;
        for (int i = 0; i < 180; i++)
            world.Tick();
        (smoke1.IsDisposed || smoke1.Id != smoke1Id).Should().BeTrue("PB_GunFireSmoke_Var4 (PB_LightActor with Stop) must finish its animation and destroy itself");
        (smoke2.IsDisposed || smoke2.Id != smoke2Id).Should().BeTrue("PB_GunFireSmoke_FastCloud (PB_LightActor with Stop) must finish its animation and destroy itself");
        (smoke3.IsDisposed || smoke3.Id != smoke3Id).Should().BeTrue("PB_GunFireSmoke must fade out via A_FadeOut and destroy itself");

        // 3. Bug 3: PB_EmptyBrass bounces off an adjacent monster and lands on the floor instead of freezing midair
        var imp = world.EntityManager.Create("PB_Imp1", openPos + new Vec3D(32, 0, 0))!;
        var brass = world.EntityManager.Create("PB_EmptyBrass", openPos + new Vec3D(0, 0, 32))!;
        brass.Velocity = new Vec3D(10, 0, 2);
        for (int i = 0; i < 120; i++)
            world.Tick();
        brass.IsDisposed.Should().BeFalse();
        brass.OnGround.Should().BeTrue("PB_EmptyBrass colliding with an actor must bounce and settle on the floor");
        brass.Position.Z.Should().BeApproximately(brass.HighestFloorZ, 1.5);
        world.EntityManager.Destroy(imp);
        world.EntityManager.Destroy(brass);

        // 4. Bug 5: Solo-Net respawn in Nailgun Javelin mode preserves capacity (6) and NEVER inflates to StartItem 120
        var ngDef = world.EntityManager.DefinitionComposer.GetByName("PB_Nailgun")!;
        var ngAmmoDef = world.EntityManager.DefinitionComposer.GetByName("PB_NailgunAmmo")!;
        var javModeDef = world.EntityManager.DefinitionComposer.GetByName("JavelinMode")!;
        plr.GiveWeapon(ngDef, giveDefaultAmmo: false, autoSwitch: false);
        plr.Inventory.SetOrAddExact(javModeDef, 1);
        plr.SetAmmoCapacity(ngAmmoDef, 6);
        plr.Inventory.SetOrAddExact(ngAmmoDef, 4);
        plr.GetAmmoCapacity(ngAmmoDef).Should().Be(6);

        world.DamageEntity(plr, plr, 10000, DamageType.AlwaysApply, Thrust.None);
        for (int i = 0; i < 10; i++)
            world.Tick();
        world.RespawnPlayer(plr);
        var respawned = world.Player;
        respawned.GetAmmoCapacity(ngAmmoDef).Should().Be(6, "Javelin ammo capacity (6) must survive Solo-Net respawn");
        respawned.Inventory.Amount("PB_NailgunAmmo").Should().Be(4,
            "Solo-Net respawn must not overwrite 4 Javelins with Player.StartItem 120");
        ZScriptWorldRuntime.CountScriptInventory(respawned, "Z_TiltMe").Should().BeGreaterThan(0,
            "Z_TiltMe must also survive Solo-Net respawn");

        // Verify Z_TiltMe still decays camera roll after Solo-Net respawn
        respawned.RollRadians = -0.08;
        for (int i = 0; i < 40; i++)
            world.Tick();
        Math.Abs(respawned.RollRadians).Should().BeLessThan(1e-3);

        // Also test 0-javelin Solo-Net respawn (must remain <= 6, never jump to 120)
        respawned.Inventory.SetOrAddExact(ngAmmoDef, 0);
        world.DamageEntity(respawned, respawned, 10000, DamageType.AlwaysApply, Thrust.None);
        for (int i = 0; i < 10; i++)
            world.Tick();
        world.RespawnPlayer(respawned);
        respawned = world.Player;
        respawned.Inventory.Amount("PB_NailgunAmmo").Should().BeLessThanOrEqualTo(6,
            "Solo-Net respawn with 0 Javelins must clamp StartItem default ammo to active capacity (6)");

        // Reposition respawned player back to test arena
        respawned.Position = new Vec3D(-96, 784, 56);
        respawned.AngleRadians = Math.PI * 0.5;

        // 5. Bug 7: Monster infighting updates victim's Target to killer before Death state runs,
        // crediting PB_Demon with PB's actual "ZombiemanFatality" token via Death.Eat -> A_GiveToTarget
        var zmVictim = world.EntityManager.Create("PB_ZombieMan", openPos)!;
        int zmVictimId = zmVictim.Id;
        var demonKiller = world.EntityManager.Create("PB_Demon", openPos + new Vec3D(40, 0, 0))!;
        zmVictim.SetTarget(respawned);
        zmVictim.Threshold = 100;
        world.DamageEntity(zmVictim, demonKiller, 500, DamageType.Normal, Thrust.None, customDamageType: "Eat");
        (zmVictim.IsDisposed || zmVictim.Id != zmVictimId).Should().BeTrue("Death.Eat should complete and remove victim");
        ZScriptWorldRuntime.CountScriptInventory(demonKiller, "ZombiemanFatality").Should().BeGreaterThan(0,
            "infighting Death.Eat must retarget victim to PB_Demon before Death.Eat runs A_GiveToTarget('ZombiemanFatality', 1)");
        respawned.Inventory.Amount("ZombiemanFatality").Should().Be(0,
            "previous target (Player) must NOT receive the monster-infighting fatality token");
        world.EntityManager.Destroy(demonKiller);

        // 6. Bug 8: PB_ZombieMan RollLNow actually thrusts the zombie sideways (not spinning in place)
        var roller = world.EntityManager.Create("PB_ZombieMan", openPos)!;
        roller.SetTarget(respawned);
        Vec2D rollStartXY = roller.Position.XY;
        roller.FrameState.SetState(roller, roller.Definition, "RollLNow", warn: false).Should().BeTrue();
        double maxHorizSpeed = 0.0;
        for (int i = 0; i < 20; i++)
        {
            world.Tick();
            double speed = Math.Sqrt(roller.Velocity.X * roller.Velocity.X + roller.Velocity.Y * roller.Velocity.Y);
            if (speed > maxHorizSpeed)
                maxHorizSpeed = speed;
        }
        double rollDisplacement = rollStartXY.Distance(roller.Position.XY);
        maxHorizSpeed.Should().BeGreaterThan(8.0, "RollLNow ThrustThing must impart sideways velocity (~13)");
        rollDisplacement.Should().BeGreaterThan(30.0, "rolling humanoid must move sideways across the floor instead of rotating in place");
        world.EntityManager.Destroy(roller);

        // 7. Bug 9: PB_ZombieScientist does NOT spam Roll/Dive when player is facing 180 deg away
        respawned.AngleRadians = -Math.PI * 0.5; // Facing South, away from scientist to the North
        var scientist = world.EntityManager.Create("PB_ZombieScientist", openPos + new Vec3D(0, 140, 0))!;
        scientist.SetTarget(respawned);
        scientist.FrameState.SetState(scientist, scientist.Definition, "See", warn: false);
        bool enteredDive = false;
        for (int i = 0; i < 100; i++)
        {
            world.Tick();
            if (scientist.FrameState.Frame.Sprite.Equals("LJD0", StringComparison.OrdinalIgnoreCase))
            {
                enteredDive = true;
                break;
            }
        }
        enteredDive.Should().BeFalse("PB_ZombieScientist must not trigger FOV=2 dodge dives while player is facing 180 deg away");
        world.EntityManager.Destroy(scientist);

        // 8. Dead player corpses after Solo-Net respawn must complete their Death sequence into PLAY N -1
        //    even when killed mid-fire with active weapon/flash overlays (e.g. PB_Shotgun, PB_LMG, PB_Pistol).
        var killerImp = world.EntityManager.Create("PB_Imp1", openPos + new Vec3D(0, 120, 0))!;
        killerImp.Flags.SetDormant();
        foreach (string wepName in new[] { "PB_Shotgun", "PB_LMG", "PB_Pistol" })
        {
            var wepDef = world.EntityManager.DefinitionComposer.GetByName(wepName)!;
            var victim = world.Player;
            victim.Position = new Vec3D(-96, 784, 56);
            victim.GiveWeapon(wepDef, giveDefaultAmmo: true, autoSwitch: true);
            for (int t = 0; t < 45; t++)
                world.Tick();

            victim.TickCommand.Add(TickCommands.Attack);
            world.Tick();

            world.DamageEntity(victim, killerImp, 200, DamageType.Normal, Thrust.None, options: DamageEntityOptions.Forced);
            for (int t = 0; t < 5; t++)
                world.Tick();
            world.RespawnPlayer(victim);
            for (int t = 0; t < 80; t++)
                world.Tick();

            victim.FrameState.Frame.Sprite.Should().Be("PLAY",
                $"dead player killed while firing {wepName} must stay in Death animation");
            victim.FrameState.Frame.Frame.Should().Be('N' - 'A',
                $"dead player killed while firing {wepName} must settle laying down on PLAY N, not stand up in PLAY A");
            victim.FrameState.CurrentTick.Should().Be(-1);
        }
        world.EntityManager.Destroy(killerImp);

        // 9. Finisher (Z / +User2) enters Execution_* cleanly without QuickMelee fallthrough clobbering it,
        //    never launches player vertically via owner.vel.xy *= 0, and cleans up ExecutionToken / bNODAMAGE.
        //    Also verifies PB_Afrit has +NOTARGET (intentional PB 0.4.1 design matching Arch-Vile).
        {
            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            var dmr = p.Inventory.Weapons.GetWeapon("PB_DMR");
            if (dmr != null && !ReferenceEquals(p.Weapon, dmr))
                p.ChangeWeapon(dmr);
            for (int t = 0; t < 160; t++)
            {
                p.TickCommand.Clear();
                world.Tick();
            }

            var fists = p.Inventory.Weapons.GetWeapon("PB_Fists");
            fists.Should().NotBeNull();

            (string Monster, bool UseFists)[] finisherCases =
            [
                ("PB_Zombieman", false),
                ("PB_Imp1", false),
                ("PB_Demon", false),
                ("PB_Cacodemon", false),
                ("PB_Afrit", false),
                ("PB_Demon", true),
            ];

            foreach (var (monsterName, useFists) in finisherCases)
            {
                if (useFists && !ReferenceEquals(p.Weapon, fists))
                {
                    p.ChangeWeapon(fists!);
                    for (int t = 0; t < 100; t++)
                    {
                        p.TickCommand.Clear();
                        world.Tick();
                    }
                }

                p.Velocity = Vec3D.Zero;
                p.AngleRadians = 0;
                p.PitchRadians = 0;
                world.PhysicsManager.SetOriginFast(p, new Vec3D(-64, 832, p.Sector.Floor.Z), false);
                for (int t = 0; t < 10; t++)
                {
                    p.TickCommand.Clear();
                    world.Tick();
                }

                double startFloorZ = p.Position.Z;
                // Clear any corpses/gibs/hitboxes left near the test lane by previous executions so LOS is unobstructed
                var clearList = new System.Collections.Generic.List<Entity>();
                for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                {
                    if (!ent.IsPlayer && ent.Position.XY.Distance(new Vec2D(-32, 832)) < 120.0)
                        clearList.Add(ent);
                }
                foreach (var ent in clearList)
                    world.EntityManager.Destroy(ent);

                var monsterDef = world.EntityManager.DefinitionComposer.GetByName(monsterName)!;
                var targetMonster = world.EntityManager.Create(monsterDef, new Vec3D(0, 832, startFloorZ), 0, Math.PI, 0, default);
                targetMonster.Health = 10;

                bool sawExecutionToken = false;
                double maxZ = startFloorZ;
                double maxAbsVelZ = 0;
                for (int t = 1; t <= 120; t++)
                {
                    p.TickCommand.Clear();
                    if (t == 1)
                        p.TickCommand.Add(TickCommands.User2);
                    world.Tick();

                    if (p.Inventory.Amount("ExecutionToken") > 0)
                        sawExecutionToken = true;
                    if (p.Position.Z > maxZ)
                        maxZ = p.Position.Z;
                    if (Math.Abs(p.Velocity.Z) > maxAbsVelZ)
                        maxAbsVelZ = Math.Abs(p.Velocity.Z);
                }

                sawExecutionToken.Should().BeTrue($"User2 finisher on {monsterName} (fists={useFists}) must start execution (wep={p.AnimationWeapon?.Definition.Name} sprite={p.AnimationWeapon?.FrameState.Frame.Sprite} cantDo={p.Inventory.Amount("CantDoAction")} dead={targetMonster.IsDead()} hp={targetMonster.Health} mPos={targetMonster.Position} pPos={p.Position})");
                maxZ.Should().BeApproximately(startFloorZ, 0.01,
                    $"finisher on {monsterName} must not launch player toward the ceiling");
                maxAbsVelZ.Should().BeApproximately(0.0, 0.01,
                    $"owner.vel.xy *= 0 during {monsterName} finisher must not corrupt player Velocity.Z");
                p.Inventory.Amount("ExecutionToken").Should().Be(0,
                    $"finisher on {monsterName} must complete PB_UnsetPlayerExecutionProperties and clear ExecutionToken");
                p.ScriptNoDamage.Should().BeFalse(
                    $"finisher on {monsterName} must clear bNODAMAGE after finishing");
                var activeWep = p.AnimationWeapon ?? p.Weapon;
                (activeWep?.Overlays?.ContainsKey(-998) ?? false).Should().BeFalse(
                    $"QuickMelee overlay -998 must stay cleared after {monsterName} finisher");

                if (!targetMonster.IsDisposed)
                    world.EntityManager.Destroy(targetMonster);
            }

            // PB_Afrit explicitly declares +NOTARGET in PB 0.4.1 (like Doom II's Arch-Vile):
            // other monsters do not retaliate against it, while PB_Afrit can retaliate against non-FlyingBalls attackers.
            var afrit = world.EntityManager.Create("PB_Afrit", openPos + new Vec3D(0, 96, 0))!;
            var afritImp = world.EntityManager.Create("PB_Imp1", openPos + new Vec3D(0, 180, 0))!;
            afrit.Flags.NoTarget().Should().BeTrue("PB_Afrit sets +NOTARGET in PB 0.4.1");
            world.DamageEntity(afritImp, afrit, 5, DamageType.Normal, Thrust.None);
            afritImp.Target().Should().NotBeSameAs(afrit, "monsters hit by a +NOTARGET actor must not retaliate against it");
            world.DamageEntity(afrit, afritImp, 5, DamageType.Normal, Thrust.None);
            afrit.Target().Should().BeSameAs(afritImp, "PB_Afrit can still retaliate against non-FlyingBalls monsters");
            world.EntityManager.Destroy(afrit);
            world.EntityManager.Destroy(afritImp);
        }
    }

    [Fact(DisplayName = "Dead player weapon overlays calling A_GunFlash and WRF_NOSWITCH do not pull corpse out of Death, and respawn unlinks corpse.player")]
    public void DeadPlayerOverlayGunFlashDoesNotStandUpCorpse()
    {
        using var world = LoadEngineTestWorld(nameof(DeadPlayerOverlayGunFlashDoesNotStandUpCorpse));
        var rt = world.ZScriptRuntime!;
        var oldPlayer = world.Player;
        var wepDef = world.EntityManager.DefinitionComposer.GetByName("RegFlashOverlayWeapon")!;
        oldPlayer.GiveWeapon(wepDef, giveDefaultAmmo: true, autoSwitch: true);
        for (int t = 0; t < 40; t++)
            world.Tick();

        // Fire weapon to spawn overlay -5 (DelayedFlash, which calls A_GunFlash on the next tick)
        oldPlayer.TickCommand.Add(TickCommands.Attack);
        world.Tick();

        // Kill player while DelayedFlash overlay is still alive
        world.DamageEntity(oldPlayer, null, 200, DamageType.Normal, Thrust.None, options: DamageEntityOptions.Forced);
        oldPlayer.IsDead().Should().BeTrue();

        // Attempt to fire while dead and tick through DelayedFlash's A_GunFlash call + WRF_NOSWITCH
        oldPlayer.FireWeapon().Should().BeFalse();
        oldPlayer.SetFireState();
        for (int t = 0; t < 5; t++)
        {
            oldPlayer.TickCommand.Add(TickCommands.Attack);
            world.Tick();
        }

        // Before respawn, dying player still has .player link and has NOT jumped back to Spawn/Missile
        var probe = world.EntityManager.Create("RegPlayerLinkProbe", oldPlayer.Position)!;
        var probeObj = rt.GetOrWrapEntity(probe);
        CallMethod(rt, probe, "CheckHasPlayer", ZScriptValue.FromRef(rt.GetOrWrapEntity(oldPlayer)));
        ReadField(probeObj, "hasPlayerLink").AsInt().Should().Be(1);

        // Respawn in Solo-Net and verify replaced corpse unlinks .player and finishes Death cleanly on PLAY N -1
        var newPlayer = world.RespawnPlayer(oldPlayer)!;
        newPlayer.Should().NotBeSameAs(oldPlayer);

        CallMethod(rt, probe, "CheckHasPlayer", ZScriptValue.FromRef(rt.GetOrWrapEntity(oldPlayer)));
        ReadField(probeObj, "hasPlayerLink").AsInt().Should().Be(0,
            "replaced dead player corpse must have actor.player == null after respawn (matching GZDoom P_SpawnPlayer)");
        CallMethod(rt, probe, "CheckHasPlayer", ZScriptValue.FromRef(rt.GetOrWrapEntity(newPlayer)));
        ReadField(probeObj, "hasPlayerLink").AsInt().Should().Be(1);

        for (int t = 0; t < 120; t++)
            world.Tick();

        oldPlayer.FrameState.Frame.Sprite.Should().Be("PLAY");
        oldPlayer.FrameState.Frame.Frame.Should().Be('N' - 'A',
            "dead player corpse must complete Death into PLAY N -1 instead of standing back up into PLAY A");
        oldPlayer.FrameState.CurrentTick.Should().Be(-1);
    }

    [Fact(DisplayName = "ZScript multi-component vector swizzle assignments preserve untouched components and avoid cross-bank register corruption")]
    public void ZScriptVectorSwizzleAssignmentsPreserveOtherComponents()
    {
        using var world = LoadEngineTestWorld(nameof(ZScriptVectorSwizzleAssignmentsPreserveOtherComponents));
        var rt = world.ZScriptRuntime!;
        var actor = world.EntityManager.Create("RegVectorSwizzleActor", world.Player.Position + new Vec3D(64, 0, 0))!;
        var actorObj = rt.GetOrWrapEntity(actor);

        // 1. owner.vel.xy *= 0 must zero X and Y while preserving Z (never reading stale float regs into Z!)
        actor.Velocity = new Vec3D(12.5, -7.25, -3.5);
        CallMethod(rt, actor, "ZeroOwnerVelXY", ZScriptValue.FromRef(actorObj));
        actor.Velocity.X.Should().BeApproximately(0.0, 1e-6);
        actor.Velocity.Y.Should().BeApproximately(0.0, 1e-6);
        actor.Velocity.Z.Should().BeApproximately(-3.5, 1e-6,
            "owner.vel.xy *= 0 must not overwrite vel.z with stale float register values");

        // 2. Implicit self vel.xy = ... and vel.xz += ...
        actor.Velocity = new Vec3D(0, 0, 10.0);
        CallMethod(rt, actor, "SetSelfVelSwizzles");
        actor.Velocity.X.Should().BeApproximately(5.0, 1e-6);
        actor.Velocity.Y.Should().BeApproximately(-4.5, 1e-6);
        actor.Velocity.Z.Should().BeApproximately(12.0, 1e-6);

        // 3. Local Vector4 swizzle swap/scale (preserving W) and script Vector3 field swizzle writeback from SharedZero
        CallMethod(rt, actor, "MutateLocalAndStoredVectors");
        ReadField(actorObj, "outLocalX").AsDouble().Should().BeApproximately(4.0, 1e-6);
        ReadField(actorObj, "outLocalY").AsDouble().Should().BeApproximately(2.0, 1e-6);
        ReadField(actorObj, "outLocalZ").AsDouble().Should().BeApproximately(6.0, 1e-6);
        ReadField(actorObj, "outLocalW").AsDouble().Should().BeApproximately(99.0, 1e-6);
        ReadField(actorObj, "outStoredX").AsDouble().Should().BeApproximately(7.0, 1e-6);
        ReadField(actorObj, "outStoredY").AsDouble().Should().BeApproximately(8.0, 1e-6);
        ReadField(actorObj, "outStoredZ").AsDouble().Should().BeApproximately(-5.0, 1e-6);
    }

    [Fact(DisplayName = "Weapon overlay A_ClearOverlays on self aborts remaining 0-tic frames, does not write back stale state, and preserves sibling overlay ticking")]
    public void OverlaySelfClearAndSelfReplaceAbortZeroTicChain()
    {
        using var world = LoadEngineTestWorld(nameof(OverlaySelfClearAndSelfReplaceAbortZeroTicChain));
        var rt = world.ZScriptRuntime!;
        var p = world.Player;
        var wepDef = world.EntityManager.DefinitionComposer.GetByName("RegSelfClearOverlayWeapon")!;
        p.GiveWeapon(wepDef, giveDefaultAmmo: true, autoSwitch: true);
        for (int t = 0; t < 40; t++)
            world.Tick();

        var wep = p.AnimationWeapon!;
        wep.Definition.Name.Should().Be("RegSelfClearOverlayWeapon");
        var wepObj = rt.WrapWeapon(wep)!;
        int siblingTicksBefore = (int)ReadField(wepObj, "siblingTicks").AsInt();
        siblingTicksBefore.Should().BeGreaterThan(0);

        // Case 1: Self-clear during initial 0-tic SetOverlay chain (mirrors PB QuickMelee -> PB_Execute -> A_ClearOverlays(-998, -997))
        p.TickCommand.Clear();
        p.TickCommand.Add(TickCommands.User2);
        world.Tick();

        ReadField(wepObj, "enteredExec").AsInt().Should().Be(1,
            "0-tic AAA chain must abort immediately after first A_ClearOverlays(-998, -997) instead of running remaining A frames");
        ReadField(wepObj, "clobberedByFallthrough").AsInt().Should().Be(0,
            "overlay cleared during its own 0-tic SetOverlay must not fall through into subsequent frames");
        ReadField(wepObj, "execOverlayId").AsInt().Should().Be(1,
            "A_Overlay(PSP_WEAPON, ...) called from overlay -998 must execute with ActivePlayerSpriteLayer == 1");
        wep.FrameState.Frame.Sprite.Should().Be("PISG");
        wep.FrameState.Frame.Frame.Should().Be('E' - 'A',
            "PSP_WEAPON must remain in ExecState (PISG E) and not be clobbered by ClobberState (PISG F)");
        (wep.Overlays?.ContainsKey(-998) ?? false).Should().BeFalse(
            "cleared overlay -998 must not be written back into Overlays after SetOverlay returns");
        ReadField(wepObj, "siblingTicks").AsInt().Should().Be(siblingTicksBefore + 1,
            "A_ClearOverlays inside TickOverlays must not corrupt TickOverlays' iteration buffer for sibling overlay -776");

        // Let ExecState return to ReadyLoop
        for (int t = 0; t < 10; t++)
        {
            p.TickCommand.Clear();
            world.Tick();
        }

        // Case 2: Self-clear on a later tick inside TickOverlays (layer -995)
        p.TickCommand.Clear();
        p.TickCommand.Add(TickCommands.User3);
        world.Tick();
        (wep.Overlays?.ContainsKey(-995) ?? false).Should().BeTrue();

        p.TickCommand.Clear();
        world.Tick();

        ReadField(wepObj, "deferredExecTriggered").AsInt().Should().Be(1);
        ReadField(wepObj, "deferredClobbered").AsInt().Should().Be(0,
            "overlay cleared during TickOverlays must abort remaining 0-tic frames");
        wep.FrameState.Frame.Frame.Should().Be('E' - 'A');
        (wep.Overlays?.ContainsKey(-995) ?? false).Should().BeFalse(
            "overlay cleared during TickOverlays must not be re-inserted by TickOverlays writeback");
    }
}
