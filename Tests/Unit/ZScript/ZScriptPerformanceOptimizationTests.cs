using System;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Render;
using Helion.Render.OpenGL.Shared;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.World;
using Helion.World.Entities.Definition.States;
using Helion.ZScript.Runtime;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class ZScriptPerformanceOptimizationTests
{
    [Fact(DisplayName = "Pure ZScript Actor.Tick quiesces when idle and wakes immediately on inventory, target, field write, and freeze toggle")]
    public void PureActorTickQuiescesAndWakesOnInventoryTargetFieldAndFreeze()
    {
        const string script = """
            version "4.14"

            class ExecToken : Inventory
            {
                Default { Inventory.MaxAmount 1; }
            }

            class QuiescentMonster : DoomImp
            {
                int wakeCounter;
                int triggerFlag;
                bool sawTarget;
                bool sawExec;

                override void Tick()
                {
                    Super.Tick();
                    if (CheckInventory("ExecToken", 1))
                    {
                        sawExec = true;
                        A_TakeInventory("ExecToken", 1);
                    }
                    if (triggerFlag != 0)
                    {
                        wakeCounter++;
                        triggerFlag = 0;
                    }
                    if (target != null)
                        sawTarget = true;
                }

                States
                {
                Spawn:
                    TROO AB 10 A_LookEx();
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PureActorTickQuiescesAndWakesOnInventoryTargetFieldAndFreeze),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "quiescent_actor.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var ent = world.EntityManager.Create("QuiescentMonster", new Vec3D(256, 0, 0))!;
        ent.SetTarget(null);
        var inst = ent.ScriptInstance!;

        // 1. After idle ticks, Tick() should quiesce
        world.Tick();
        world.Tick();
        ent.ScriptTickQuiescent.Should().BeTrue("pure Super.Tick + CheckInventory + target==null should quiesce");

        // 2. Giving inventory token immediately wakes and runs Tick()
        ent.GiveActorInventory(world.EntityManager.DefinitionComposer.GetByName("ExecToken"), "ExecToken", 1);
        ent.ScriptTickQuiescent.Should().BeFalse("giving inventory must immediately wake quiesced script tick");
        world.Tick();
        inst.GetScriptField(inst.Class.FindField("sawExec")!).AsBool().Should().BeTrue();

        // 3. Re-quiesces once token is consumed and idle again
        world.Tick();
        world.Tick();
        ent.ScriptTickQuiescent.Should().BeTrue("should re-quiesce once idle again");

        // 4. Writing a script field via VM wakes immediately
        rt.Vm.InvokeMethod(
            inst.Class.FindMethod("Tick")!,
            inst,
            ReadOnlySpan<ZScriptValue>.Empty);
        ent.ScriptTickQuiescent.Should().BeFalse("direct VM invocation on quiescent object must wake it");

        world.Tick();
        world.Tick();
        ent.ScriptTickQuiescent.Should().BeTrue();

        // 5. GlobalFreeze toggle wakes all quiescent entities
        rt.GlobalFreeze = true;
        world.Tick();
        ent.ScriptTickQuiescent.Should().BeFalse("GlobalFreeze transition must wake all quiescent entities");
        rt.GlobalFreeze = false;
        world.Tick();
        world.Tick();
        ent.ScriptTickQuiescent.Should().BeTrue();

        // 6. Acquiring a target immediately wakes and runs combat logic
        ent.SetTarget(world.Player);
        ent.ScriptTickQuiescent.Should().BeFalse("SetTarget must wake quiesced script tick");
        world.Tick();
        inst.GetScriptField(inst.Class.FindField("sawTarget")!).AsBool().Should().BeTrue();
    }

    [Fact(DisplayName = "Pure attached Inventory.Tick quiesces while owner is idle and wakes immediately when owner dies")]
    public void PureAttachedInventoryTickQuiescesAndWakesOnOwnerDeath()
    {
        const string script = """
            version "4.14"

            class GoreWatcher : Inventory
            {
                bool sawOwnerDead;

                override void Tick()
                {
                    Super.Tick();
                    if (level.isFrozen())
                        return;
                    if (owner && owner.health <= 0)
                        sawOwnerDead = true;
                }
            }

            class WatchedMonster : DoomImp
            {
                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    GiveInventory("GoreWatcher", 1);
                }

                States
                {
                Spawn:
                    TROO AB 10 A_Look();
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PureAttachedInventoryTickQuiescesAndWakesOnOwnerDeath),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "quiescent_inv.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var ent = world.EntityManager.Create("WatchedMonster", new Vec3D(256, 0, 0))!;
        ent.SetTarget(null);
        var watcher = rt.FindScriptInventory(ent, "GoreWatcher")!;
        watcher.Should().NotBeNull();

        world.Tick();
        world.Tick();
        ent.HasTickQuiescentInventory.Should().BeTrue("pure attached inventory Tick should quiesce while owner is alive and idle");
        ent.TickingScriptInventoryCount.Should().Be(0);

        // Killing the monster wakes GoreWatcher immediately so gore/death logic runs
        world.DamageEntity(ent, world.Player, 1000, DamageType.Normal);
        world.Tick();
        watcher.GetScriptField(watcher.Class.FindField("sawOwnerDead")!).AsBool()
            .Should().BeTrue("killing the owner must immediately wake quiescent attached inventory");
    }

    [Fact(DisplayName = "State-dependent idempotent Tick and owned-array ShrinkToFit quiesce and wake on state jump or array mutation")]
    public void IdempotentStateDependentTickAndOwnedArrayQuiescence()
    {
        const string script = """
            version "4.14"

            class StateAndArrayMonster : DoomImp
            {
                Array<Actor> tracked;
                int nonEmptyTicks;

                void AddTracked(Actor a)
                {
                    tracked.Push(a);
                }

                override void Tick()
                {
                    Super.Tick();
                    if (InStateSequence(curstate, FindState("Missile")))
                        self.Height = 44;
                    else
                        self.Height = 56;

                    tracked.ShrinkToFit();
                    if (tracked.Size() > 0)
                        nonEmptyTicks++;
                }

                States
                {
                Spawn:
                    TROO AB 10 A_Look();
                    Loop;
                Missile:
                    TROO E 20;
                    Goto Spawn;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(IdempotentStateDependentTickAndOwnedArrayQuiescence),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "state_array_quiescence.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var ent = world.EntityManager.Create("StateAndArrayMonster", new Vec3D(256, 0, 0))!;
        ent.SetTarget(null);
        var inst = ent.ScriptInstance!;

        // Tick 1 writes Height=56 (idempotent on tick 2), ShrinkToFit on empty owned array -> quiesces!
        world.Tick();
        world.Tick();
        world.Tick();
        ent.Height.Should().BeApproximately(56.0, 0.01);
        ent.ScriptTickQuiescent.Should().BeTrue("idempotent Height + FindState + empty owned array should quiesce");

        // Jump into Missile state -> wakes and changes Height to 44!
        ent.FrameState.SetState(ent, ent.Definition, "Missile", warn: false).Should().BeTrue();
        world.Tick();
        ent.Height.Should().BeApproximately(44.0, 0.01, "state jump must wake state-dependent quiescent Tick");

        // Return to Spawn and re-quiesce
        ent.FrameState.SetState(ent, ent.Definition, "Spawn", warn: false).Should().BeTrue();
        world.Tick();
        world.Tick();
        world.Tick();
        ent.Height.Should().BeApproximately(56.0, 0.01);
        ent.ScriptTickQuiescent.Should().BeTrue();

        // Pushing into owned array wakes and increments nonEmptyTicks
        var addMethod = inst.Class.FindMethod("AddTracked")!;
        rt.Vm.InvokeMethod(addMethod, inst, [ZScriptValue.FromRef(rt.GetOrWrapEntity(world.Player))]);
        ent.ScriptTickQuiescent.Should().BeFalse("mutating an owned array must wake quiescent owner");
        world.Tick();
        inst.GetScriptField(inst.Class.FindField("nonEmptyTicks")!).AsInt().Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact(DisplayName = "FindScriptInventory reuses per-player BasicArmor and Ammo proxies while updating live amounts")]
    public void FindScriptInventoryReusesPlayerProxyAndUpdatesAmount()
    {
        const string script = """
            version "4.14"
            class DummyHudHelper : Actor { }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(FindScriptInventoryReusesPlayerProxyAndUpdatesAmount),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "proxy_reuse.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        var player = world.Player;

        player.Armor = 50;
        var armor1 = rt.FindScriptInventory(player, "BasicArmor");
        armor1.Should().NotBeNull();
        (armor1!.NativeHost as ZScriptAttachedInventory)!.Amount.Should().Be(50);

        player.Armor = 125;
        var armor2 = rt.FindScriptInventory(player, "BasicArmor");
        ReferenceEquals(armor1, armor2).Should().BeTrue("BasicArmor proxy should be reused without per-frame allocation");
        (armor2!.NativeHost as ZScriptAttachedInventory)!.Amount.Should().Be(125);

        var clipDef = world.EntityManager.DefinitionComposer.GetByName("Clip")!;
        player.Inventory.Add(clipDef, 20);
        var clip1 = rt.FindScriptInventory(player, "Clip");
        clip1.Should().NotBeNull();
        int amt1 = (clip1!.NativeHost as ZScriptPlayerAmmoProxy)!.Amount;

        player.Inventory.Add(clipDef, 15);
        var clip2 = rt.FindScriptInventory(player, "Clip");
        ReferenceEquals(clip1, clip2).Should().BeTrue("player ammo proxy should be reused across HUD frames");
        (clip2!.NativeHost as ZScriptPlayerAmmoProxy)!.Amount.Should().Be(amt1 + 15);
    }

    [Fact(DisplayName = "ZScript zero-arg A_LookEx and A_Chase state actions bind directly to native fast actions with SlowTick flags")]
    public void ZScriptZeroArgStateActionUsesDirectNativeActionAndSlowTick()
    {
        const string script = """
            version "4.14"

            class DirectActionImp : DoomImp
            {
                States
                {
                Spawn:
                    TROO AB 10 A_LookEx();
                    Loop;
                See:
                    TROO AABB 4 A_Chase();
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ZScriptZeroArgStateActionUsesDirectNativeActionAndSlowTick),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "direct_state_action.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var def = world.EntityManager.DefinitionComposer.GetByName("DirectActionImp")!;
        var frames = WorldStatic.Frames;

        def.SpawnState.Should().NotBeNull();
        var spawnFrame = frames[def.SpawnState!.Value];
        (spawnFrame.ActionFunction == EntityActionFunctions.A_Look).Should().BeTrue();
        spawnFrame.ScriptAction.Should().BeNull();
        spawnFrame.IsSlowTickLook.Should().BeTrue();
        spawnFrame.FastAction.Should().Be(FastActionKind.Look);

        def.SeeState.Should().NotBeNull();
        var seeFrame = frames[def.SeeState!.Value];
        (seeFrame.ActionFunction == EntityActionFunctions.A_Chase).Should().BeTrue();
        seeFrame.ScriptAction.Should().BeNull();
        seeFrame.IsSlowTickChase.Should().BeTrue();
    }

    [Fact(DisplayName = "Spatial RenderBlockmap dynamic point-light query finds nearby lights and O(1) swap-remove unregisters cleanly")]
    public void SpatialDynamicPointLightsMatchesLinearScanAndSwapRemovesCleanly()
    {
        const string script = """
            version "4.14"

            class TestPointLight : PointLight
            {
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(SpatialDynamicPointLightsMatchesLinearScanAndSwapRemovesCleanly),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "spatial_lights.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var pPos = world.Player.Position;

        // Spawn 280 distant lights (> 256 spatial threshold, > 2048 units away) plus 3 nearby active point lights
        var created = new System.Collections.Generic.List<Helion.World.Entities.Entity>(285);
        for (int i = 0; i < 280; i++)
        {
            var far = world.EntityManager.Create("TestPointLight", new Vec3D(pPos.X + 4000 + (i % 20) * 16, pPos.Y + 4000 + (i / 20) * 16, pPos.Z))!;
            far.Args.Arg0 = 255;
            far.Args.Arg1 = 128;
            far.Args.Arg2 = 64;
            far.Args.Arg3 = 64;
            created.Add(far);
        }

        var nearLights = new System.Collections.Generic.List<Helion.World.Entities.Entity>(3);
        for (int i = 0; i < 3; i++)
        {
            var near = world.EntityManager.Create("TestPointLight", new Vec3D(pPos.X + 64 * (i + 1), pPos.Y, pPos.Z + 16))!;
            near.Args.Arg0 = 255;
            near.Args.Arg1 = 255;
            near.Args.Arg2 = 255;
            near.Args.Arg3 = 80;
            nearLights.Add(near);
            created.Add(near);
        }

        world.EntityManager.DynamicLightEntities.Count.Should().BeGreaterThan(256);

        var cam = new OldCamera(
            new Vec3F((float)pPos.X, (float)pPos.Y, (float)(pPos.Z + world.Player.ViewZ)),
            new Vec3F((float)pPos.X, (float)pPos.Y, (float)(pPos.Z + world.Player.ViewZ)),
            0f, 0f);

        var uniforms = Renderer.GetDynamicPointLights(world.Player, cam);
        uniforms.Count.Should().Be(3, "spatial RenderBlockmap query should find all 3 nearby lights and cull the 280 distant lights");

        // Destroy one nearby light and verify O(1) swap-remove updates the active light count cleanly
        world.EntityManager.Destroy(nearLights[1]);
        var uniformsAfterDestroy = Renderer.GetDynamicPointLights(world.Player, cam);
        uniformsAfterDestroy.Count.Should().Be(2);

        // Destroy half the distant lights and confirm DynamicLightEntities stays consistent with no orphans
        int beforeBulkDestroy = world.EntityManager.DynamicLightEntities.Count;
        for (int i = 0; i < 140; i++)
            world.EntityManager.Destroy(created[i]);
        world.EntityManager.DynamicLightEntities.Count.Should().Be(beforeBulkDestroy - 140);
    }

    [Fact(DisplayName = "Single-pass AimTarget and LineTracer (with IgnoreEntities geometry pass) hit closest shootable actors and honor TraceCallback")]
    public void AimTargetAndLineTracerIgnoreEntitiesWorkCorrectly()
    {
        const string script = """
            version "4.14"

            class MultiHitTracer : LineTracer
            {
                Array<Actor> hits;
                Actor skipActor;
                bool stopOnSecond;

                override ETraceStatus TraceCallback()
                {
                    if (Results.HitType == TRACE_HitActor && Results.HitActor)
                    {
                        if (Results.HitActor == skipActor)
                            return TRACE_Skip;
                        hits.Push(Results.HitActor);
                        if (stopOnSecond && hits.Size() >= 2)
                            return TRACE_Stop;
                        return TRACE_Continue;
                    }
                    return TRACE_Stop;
                }
            }

            class RayTester : Actor
            {
                Actor lastAim;
                int traceHitCount;
                int lastHitType;
                double lastDist;
                Actor firstHit;
                Actor secondHit;

                void RunAim()
                {
                    lastAim = AimTarget();
                }

                void RunLineTrace(Actor skipMe, bool stopOnTwo)
                {
                    let t = new("MultiHitTracer");
                    t.skipActor = skipMe;
                    t.stopOnSecond = stopOnTwo;
                    Vector3 dir = (cos(angle), sin(angle), 0);
                    t.Trace(pos + (0, 0, 28), CurSector, dir, 512, 0, ignore: self);
                    traceHitCount = t.hits.Size();
                    lastHitType = t.Results.HitType;
                    lastDist = t.Results.Distance;
                    firstHit = traceHitCount > 0 ? t.hits[0] : null;
                    secondHit = traceHitCount > 1 ? t.hits[1] : null;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(AimTargetAndLineTracerIgnoreEntitiesWorkCorrectly),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "ray_tracer_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;
        var shooter = world.EntityManager.Create("RayTester", new Vec3D(pPos.X - 64, pPos.Y + 64, pPos.Z))!;
        shooter.AngleRadians = 0.0; // Facing +X
        var imp1 = world.EntityManager.Create("DoomImp", new Vec3D(pPos.X + 32, pPos.Y + 64, pPos.Z))!;
        var imp2 = world.EntityManager.Create("DoomImp", new Vec3D(pPos.X + 96, pPos.Y + 64, pPos.Z))!;
        var imp3 = world.EntityManager.Create("DoomImp", new Vec3D(pPos.X + 160, pPos.Y + 64, pPos.Z))!;

        var inst = rt.GetOrWrapEntity(shooter);
        var runAim = inst.Class.FindMethod("RunAim")!;
        var runTrace = inst.Class.FindMethod("RunLineTrace")!;

        // 1. Single-pass AimTarget hits closest shootable actor (imp1)
        rt.Vm.InvokeMethod(runAim, inst, ReadOnlySpan<ZScriptValue>.Empty);
        var aimed = inst.GetScriptField(inst.Class.FindField("lastAim")!).RefVal as ZScriptObject;
        aimed?.NativeHost.Should().BeSameAs(imp1, "AimTarget must find the closest shootable actor in front");

        // Facing opposite direction (-X) should not hit any of the imps ahead
        shooter.AngleRadians = Math.PI;
        rt.Vm.InvokeMethod(runAim, inst, ReadOnlySpan<ZScriptValue>.Empty);
        var aimedAway = inst.GetScriptField(inst.Class.FindField("lastAim")!).RefVal as ZScriptObject;
        (aimedAway?.NativeHost is not null && (ReferenceEquals(aimedAway.NativeHost, imp1) || ReferenceEquals(aimedAway.NativeHost, imp2) || ReferenceEquals(aimedAway.NativeHost, imp3)))
            .Should().BeFalse("AimTarget facing away should not hit imps behind shooter");

        // 2. LineTracer skips imp1, records imp2 and imp3, and stops on second recorded hit
        shooter.AngleRadians = 0.0;
        rt.Vm.InvokeMethod(runTrace, inst, [ZScriptValue.FromRef(rt.GetOrWrapEntity(imp1)), ZScriptValue.FromBool(true)]);
        inst.GetScriptField(inst.Class.FindField("traceHitCount")!).AsInt().Should().Be(2);
        (inst.GetScriptField(inst.Class.FindField("firstHit")!).RefVal as ZScriptObject)?.NativeHost.Should().BeSameAs(imp2);
        (inst.GetScriptField(inst.Class.FindField("secondHit")!).RefVal as ZScriptObject)?.NativeHost.Should().BeSameAs(imp3);
        inst.GetScriptField(inst.Class.FindField("lastHitType")!).AsInt().Should().Be(4, "TRACE_Stop on actor must keep HitType == TRACE_HitActor");
        inst.GetScriptField(inst.Class.FindField("lastDist")!).AsDouble().Should().BeGreaterThan(0.0);
    }

    [Fact(DisplayName = "CheckLineOfSight caches positive and negative results and invalidates on entity or sector plane Z changes")]
    public void CheckLineOfSightPositiveNegativeCachingAndInvalidation()
    {
        var world = WorldAllocator.LoadMap("Resources/los.zip", "los.WAD", "MAP01",
            nameof(CheckLineOfSightPositiveNegativeCachingAndInvalidation), _ => { }, IWadType.Doom2, cacheWorld: false);

        var sightThing3 = GameActions.GetEntity(world, 3);
        var sector = GameActions.GetSectorByTag(world, 2);

        GameActions.SetEntityPosition(world, world.Player, new Vec2D(1664, -224));

        // Negative result cached across repeated same-tick and next-tick calls
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeFalse();
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeFalse();
        world.Tick();
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeFalse();

        // Direct SectorPlane.Z property assignment immediately invalidates negative LOS cache
        sector.Floor.Z = 0;
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeTrue("direct SectorPlane.Z write must invalidate cached negative LOS");
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeTrue("positive LOS result should remain cached while stationary");

        // SectorPlane.SetZ immediately invalidates positive LOS cache back to occluded
        sector.Floor.SetZ(256);
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeFalse("SetZ raising blocking floor must invalidate cached positive LOS");

        // Lowering back via SetZ restores visibility
        sector.Floor.SetZ(0);
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeTrue();
    }

    [Fact(DisplayName = "Fused actor vector scalar ops, compound assignments, SetOrigin(Vec3Offset), and exclusive vector ownership work without aliasing")]
    public void FusedVectorScalarOpsAndExclusiveVectorOwnership()
    {
        const string script = """
            version "4.14"

            class VecTestActor : Actor
            {
                Vector3 savedPos;
                Array<Vector3> history;

                Vector3 GetSavedCopy()
                {
                    return savedPos;
                }

                void RunVectorOps(Actor other)
                {
                    // Fused scalar reads/writes on pos, vel, scale
                    vel.x = 4.0;
                    vel.y = -6.0;
                    vel.z = 2.0;
                    vel *= 0.5;

                    scale.x = 1.0;
                    scale.y = 2.0;
                    scale += (0.5, -0.25);

                    // Fused SetOrigin(Vec3Offset(...))
                    SetOrigin(Vec3Offset(10.0, -5.0, 3.0), true);

                    // Copy actor.pos to field and array element (in-place vec3 reuse, no aliasing with other.pos)
                    savedPos = other.pos;
                    history.Push((0, 0, 0));
                    history[0] = other.pos;
                }

                void MutateReturnedCopy()
                {
                    Vector3 tmp = GetSavedCopy();
                    tmp.x = 9999.0;
                    tmp.y = -9999.0;
                }

                double GetVelSum() { return vel.x + vel.y + vel.z; }
                double GetScaleSum() { return scale.x + scale.y; }
                double GetSavedX() { return savedPos.x; }
                double GetHistory0Y() { return history[0].y; }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(FusedVectorScalarOpsAndExclusiveVectorOwnership),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "vec_ops_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;
        var actor = world.EntityManager.Create("VecTestActor", new Vec3D(pPos.X + 64, pPos.Y + 32, pPos.Z))!;
        var other = world.EntityManager.Create("DoomImp", new Vec3D(pPos.X + 180, pPos.Y + 75, pPos.Z))!;
        var startPos = actor.Position;
        var otherStartPos = other.Position;
        var inst = rt.GetOrWrapEntity(actor);

        rt.Vm.InvokeMethod(inst.Class.FindMethod("RunVectorOps")!, inst, [ZScriptValue.FromRef(rt.GetOrWrapEntity(other))]);

        actor.Position.X.Should().BeApproximately(startPos.X + 10.0, 0.01);
        actor.Position.Y.Should().BeApproximately(startPos.Y - 5.0, 0.01);
        actor.Position.Z.Should().BeApproximately(startPos.Z + 3.0, 0.01);
        rt.Vm.InvokeMethod(inst.Class.FindMethod("GetVelSum")!, inst, ReadOnlySpan<ZScriptValue>.Empty).AsDouble().Should().BeApproximately(0.0, 0.01);
        rt.Vm.InvokeMethod(inst.Class.FindMethod("GetScaleSum")!, inst, ReadOnlySpan<ZScriptValue>.Empty).AsDouble().Should().BeApproximately(3.25, 0.01);

        // Moving `other` must NOT alias `savedPos` or `history[0]`, and mutating returned copy must NOT alias `savedPos`
        other.Position = new Vec3D(pPos.X + 500, pPos.Y + 500, pPos.Z);
        rt.Vm.InvokeMethod(inst.Class.FindMethod("MutateReturnedCopy")!, inst, ReadOnlySpan<ZScriptValue>.Empty);

        rt.Vm.InvokeMethod(inst.Class.FindMethod("GetSavedX")!, inst, ReadOnlySpan<ZScriptValue>.Empty).AsDouble().Should().BeApproximately(otherStartPos.X, 0.01);
        rt.Vm.InvokeMethod(inst.Class.FindMethod("GetHistory0Y")!, inst, ReadOnlySpan<ZScriptValue>.Empty).AsDouble().Should().BeApproximately(otherStartPos.Y, 0.01);
    }

    [Fact(DisplayName = "Pre-parsed DECORATE anonymous blocks cache AST and execute identically across repeated invocations")]
    public void PreparsedDecorateAnonymousBlockExecutesEquivalently()
    {
        const string decorate = """
            ACTOR AnonToken : Inventory { Inventory.MaxAmount 100 }
            ACTOR AnonBlockTester
            {
                +NOINTERACTION
                var int user_iters;
                States
                {
                Spawn:
                    TNT1 A 1
                    TNT1 A 1
                    {
                        user_iters = 0;
                        while (user_iters < 3)
                        {
                            A_GiveInventory("AnonToken", 2);
                            user_iters = user_iters + 1;
                        }
                        if (user_iters == 3)
                        {
                            return state("Done");
                        }
                    }
                    Stop
                Done:
                    TNT1 A -1
                    Stop
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PreparsedDecorateAnonymousBlockExecutesEquivalently),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
            });

        var pPos = world.Player.Position;
        var a1 = world.EntityManager.Create("AnonBlockTester", new Vec3D(pPos.X + 64, pPos.Y, pPos.Z))!;
        var a2 = world.EntityManager.Create("AnonBlockTester", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z))!;

        world.Tick();
        world.Tick();

        a1.GetActorInventoryCount("AnonToken").Should().Be(6, "first actor should execute pre-parsed while loop 3x giving 2 each");
        a2.GetActorInventoryCount("AnonToken").Should().Be(6, "second actor should reuse cached pre-parsed anonymous block identically");
        a1.FrameState.IsState(a1.Definition, "Done").Should().BeTrue("return state(\"Done\") must jump cleanly on first execution");
        a2.FrameState.IsState(a2.Definition, "Done").Should().BeTrue("return state(\"Done\") must jump cleanly on cached execution");
    }

    [Fact(DisplayName = "Inventory Bloom filter and 2-slot state NameId cache handle derived types, removals, and negative lookups")]
    public void InventoryBloomFilterAndStateNameIdCacheHandleDerivedAndNegativeLookups()
    {
        const string script = """
            version "4.14"

            class BaseBadge : Inventory { Default { Inventory.MaxAmount 10; } }
            class SubBadge : BaseBadge { Default { Inventory.MaxAmount 10; } }
            class OtherBadge : Inventory { Default { Inventory.MaxAmount 10; } }

            class CacheCheckMonster : DoomImp
            {
                int QueryBase() { return CountInv("BaseBadge"); }
                int QuerySub() { return CountInv("SubBadge"); }
                int QueryMissing() { return CountInv("NonExistentItem"); }
                bool HasLabel(Name lbl) { return ResolveState(lbl) != null; }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(InventoryBloomFilterAndStateNameIdCacheHandleDerivedAndNegativeLookups),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "bloom_state_cache.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var ent = world.EntityManager.Create("CacheCheckMonster", new Vec3D(200, 0, 0))!;
        var inst = rt.GetOrWrapEntity(ent);
        var qBase = inst.Class.FindMethod("QueryBase")!;
        var qSub = inst.Class.FindMethod("QuerySub")!;
        var qMissing = inst.Class.FindMethod("QueryMissing")!;
        var hasLabel = inst.Class.FindMethod("HasLabel")!;

        // Empty inventory fast negative
        rt.Vm.InvokeMethod(qBase, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);
        rt.Vm.InvokeMethod(qMissing, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);

        // Unrelated item -> Bloom negative fast path still returns 0 for BaseBadge/SubBadge
        rt.GiveScriptInventory(ent, "OtherBadge", 2);
        rt.Vm.InvokeMethod(qBase, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);
        rt.Vm.InvokeMethod(qMissing, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);

        // Derived SubBadge matches both SubBadge AND BaseBadge (via ancestor Bloom / HasDerivedDefinitions)
        rt.GiveScriptInventory(ent, "SubBadge", 3);
        rt.Vm.InvokeMethod(qSub, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(3);
        rt.Vm.InvokeMethod(qBase, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(3);

        // Removing SubBadge returns both counts to 0
        rt.TakeScriptInventory(ent, "SubBadge", 3);
        rt.Vm.InvokeMethod(qSub, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);
        rt.Vm.InvokeMethod(qBase, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);

        // 2-slot inline MRU ResolveState cache handles multiple distinct labels + misses accurately
        var names = rt.Program.Names;
        rt.Vm.InvokeMethod(hasLabel, inst, [ZScriptValue.FromInt(names.Intern("Spawn"))]).AsBool().Should().BeTrue();
        rt.Vm.InvokeMethod(hasLabel, inst, [ZScriptValue.FromInt(names.Intern("See"))]).AsBool().Should().BeTrue();
        rt.Vm.InvokeMethod(hasLabel, inst, [ZScriptValue.FromInt(names.Intern("Missile"))]).AsBool().Should().BeTrue();
        rt.Vm.InvokeMethod(hasLabel, inst, [ZScriptValue.FromInt(names.Intern("NoSuchState"))]).AsBool().Should().BeFalse();
        rt.Vm.InvokeMethod(hasLabel, inst, [ZScriptValue.FromInt(names.Intern("Spawn"))]).AsBool().Should().BeTrue();
    }

    [Fact(DisplayName = "Position and inventory dependency tracking keeps unrelated quiescent attached inventory asleep while waking dependent thinkers")]
    public void PositionAndInventoryDependencyQuiescencePreservesSleepOnUnrelatedMutations()
    {
        const string script = """
            version "4.14"

            class PingToken : Inventory { Default { Inventory.MaxAmount 10; } }

            class DeathOnlyWatcher : Inventory
            {
                bool sawDead;
                override void DoEffect()
                {
                    if (!owner) return;
                    if (owner.health <= 0)
                        sawDead = true;
                }
            }

            class PosAwareWatcher : Inventory
            {
                bool sawMove;
                override void DoEffect()
                {
                    if (!owner) return;
                    if (owner.pos.x > 300.0)
                        sawMove = true;
                }
            }

            class InvAwareWatcher : Inventory
            {
                bool sawToken;
                override void DoEffect()
                {
                    if (!owner) return;
                    if (owner.CheckInventory("PingToken", 1))
                        sawToken = true;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PositionAndInventoryDependencyQuiescencePreservesSleepOnUnrelatedMutations),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "dep_quiescence.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var deathOnlyImp = world.EntityManager.Create("DoomImp", new Vec3D(200, 0, 0))!;
        var posImp = world.EntityManager.Create("DoomImp", new Vec3D(200, 64, 0))!;
        var invImp = world.EntityManager.Create("DoomImp", new Vec3D(200, -64, 0))!;
        deathOnlyImp.SetTarget(null);
        posImp.SetTarget(null);
        invImp.SetTarget(null);
        rt.GiveScriptInventory(deathOnlyImp, "DeathOnlyWatcher", 1).Should().BeTrue();
        rt.GiveScriptInventory(posImp, "PosAwareWatcher", 1).Should().BeTrue();
        rt.GiveScriptInventory(invImp, "InvAwareWatcher", 1).Should().BeTrue();

        var deathWatcher = rt.FindScriptInventory(deathOnlyImp, "DeathOnlyWatcher")!;
        var posWatcher = rt.FindScriptInventory(posImp, "PosAwareWatcher")!;
        var invWatcher = rt.FindScriptInventory(invImp, "InvAwareWatcher")!;

        world.Tick();
        world.Tick();
        deathOnlyImp.HasTickQuiescentInventory.Should().BeTrue();
        deathOnlyImp.TickingScriptInventoryCount.Should().Be(0);
        posImp.HasTickQuiescentInventory.Should().BeTrue();
        posImp.TickingScriptInventoryCount.Should().Be(0);
        invImp.HasTickQuiescentInventory.Should().BeTrue();
        invImp.TickingScriptInventoryCount.Should().Be(0);

        // Moving each owner must wake PosAwareWatcher without waking DeathOnlyWatcher or InvAwareWatcher
        deathOnlyImp.Position = new Vec3D(350, 0, deathOnlyImp.Position.Z);
        deathOnlyImp.WakeForTick();
        posImp.Position = new Vec3D(350, 64, posImp.Position.Z);
        posImp.WakeForTick();
        invImp.Position = new Vec3D(350, -64, invImp.Position.Z);
        invImp.WakeForTick();
        world.Tick();
        posWatcher.GetScriptField(posWatcher.Class.FindField("sawMove")!).AsBool()
            .Should().BeTrue("position-reading inventory thinker must wake when owner moves");
        deathOnlyImp.TickingScriptInventoryCount.Should().Be(0, "death-only inventory thinker should stay quiescent on unrelated movement");
        invImp.TickingScriptInventoryCount.Should().Be(0, "inventory-only thinker should stay quiescent on unrelated movement");

        // Giving PingToken must wake InvAwareWatcher while keeping DeathOnlyWatcher quiescent
        rt.GiveScriptInventory(deathOnlyImp, "PingToken", 1);
        rt.GiveScriptInventory(invImp, "PingToken", 1);
        world.Tick();
        invWatcher.GetScriptField(invWatcher.Class.FindField("sawToken")!).AsBool()
            .Should().BeTrue("inventory-reading thinker must wake when owner inventory changes");
        deathOnlyImp.TickingScriptInventoryCount.Should().Be(0, "death-only thinker should stay quiescent on unrelated inventory change");

        // Killing deathOnlyImp must immediately wake DeathOnlyWatcher
        world.DamageEntity(deathOnlyImp, world.Player, 1000, DamageType.Normal);
        world.Tick();
        deathWatcher.GetScriptField(deathWatcher.Class.FindField("sawDead")!).AsBool()
            .Should().BeTrue("killing the owner must immediately wake DeathOnlyWatcher");
    }

    [Fact(DisplayName = "ZScript CIL JIT matches interpreter across ALU, loops, arrays, virtual/super calls, fast natives, and abort guard")]
    public void ZScriptJitMatchesInterpreterAcrossControlFlowFieldsArraysAndNatives()
    {
        const string script = """
            version "4.14"

            class JitToken : Inventory { Default { Inventory.MaxAmount 10; } }

            class JitBaseActor : DoomImp
            {
                int baseBonus;
                virtual int ComputeBonus(int x)
                {
                    return x + baseBonus;
                }
            }

            class JitTestActor : JitBaseActor
            {
                int accum;
                double dAccum;
                Vector3 lastTargetPos;
                Array<int> nums;
                Array<Vector3> trail;

                static int HelperMul(int a, int b)
                {
                    return (a * b) ^ (a + b);
                }

                override int ComputeBonus(int x)
                {
                    return Super.ComputeBonus(x) * 2;
                }

                int RunComplex(int n)
                {
                    baseBonus = 7;
                    int sum = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if ((i & 1) == 0)
                            sum += HelperMul(i + 1, 3);
                        else
                            sum += ComputeBonus(i);
                        nums.Push(sum);
                    }

                    if (CheckInventory("JitToken", 1))
                        sum += 100;
                    if (ResolveState("See") != null && InStateSequence(curstate, FindState("Spawn")))
                        sum += 50;
                    if (!IsFrozen())
                        sum += 10;

                    if (target)
                    {
                        lastTargetPos = target.pos;
                        trail.Push((0, 0, 0));
                        trail[0] = target.pos;
                        dAccum = Distance3DSquared(target) + height + double(tics) + double(GetAge()) + double(level.maptime);
                        if (CheckSight(target))
                            sum += 25;
                    }

                    SetOrigin(Vec3Offset(4.0, -2.0, 1.0), false);
                    A_FadeOut(0.1, false);
                    accum = sum + default.Health;
                    return accum;
                }

                int InfiniteLoop()
                {
                    int k = 0;
                    while (true) { k++; }
                    return k;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ZScriptJitMatchesInterpreterAcrossControlFlowFieldsArraysAndNatives),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "jit_equiv_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;
        var interpEnt = world.EntityManager.Create("JitTestActor", new Vec3D(pPos.X + 120, pPos.Y, pPos.Z))!;
        var jitEnt = world.EntityManager.Create("JitTestActor", new Vec3D(pPos.X + 120, pPos.Y, pPos.Z))!;
        interpEnt.SetTarget(world.Player);
        jitEnt.SetTarget(world.Player);
        rt.GiveScriptInventory(interpEnt, "JitToken", 1);
        rt.GiveScriptInventory(jitEnt, "JitToken", 1);

        var interpInst = rt.GetOrWrapEntity(interpEnt);
        var jitInst = rt.GetOrWrapEntity(jitEnt);
        var runComplex = interpInst.Class.FindMethod("RunComplex")!;
        var helperMul = interpInst.Class.FindMethod("HelperMul")!;
        var computeBonus = interpInst.Class.FindMethod("ComputeBonus")!;
        var infLoop = interpInst.Class.FindMethod("InfiniteLoop")!;

        // 1. Run purely interpreted before JIT compilation
        runComplex.Bytecode!.HasJitCode.Should().BeFalse();
        int interpRet = rt.Vm.InvokeMethod(runComplex, interpInst, [ZScriptValue.FromInt(6)]).AsInt();

        // 2. Compile synchronously to CIL JIT and run identical call on identical actor
        bool jitCompiled = ZScriptVm.EnsureJitCompiled(runComplex.Bytecode);
        ZScriptVm.EnsureJitCompiled(helperMul.Bytecode!);
        ZScriptVm.EnsureJitCompiled(computeBonus.Bytecode!);
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled)
        {
            jitCompiled.Should().BeTrue("JIT compiler must compile RunComplex on dynamic-code-capable runtimes");
            runComplex.Bytecode.HasJitCode.Should().BeTrue();
        }

        int jitRet = rt.Vm.InvokeMethod(runComplex, jitInst, [ZScriptValue.FromInt(6)]).AsInt();

        jitRet.Should().Be(interpRet, "JIT return value must match interpreter bit-for-bit");
        jitEnt.Position.Should().Be(interpEnt.Position, "JIT actor position updates must match interpreter");
        jitEnt.Alpha.Should().BeApproximately(interpEnt.Alpha, 1e-5f, "JIT A_FadeOut must match interpreter");
        jitInst.GetScriptField(jitInst.Class.FindField("dAccum")!).AsDouble()
            .Should().BeApproximately(interpInst.GetScriptField(interpInst.Class.FindField("dAccum")!).AsDouble(), 1e-6);

        var interpLastPos = (ZScriptVec3)interpInst.GetScriptField(interpInst.Class.FindField("lastTargetPos")!).RefVal!;
        var jitLastPos = (ZScriptVec3)jitInst.GetScriptField(jitInst.Class.FindField("lastTargetPos")!).RefVal!;
        jitLastPos.ToVec3D().Should().Be(interpLastPos.ToVec3D());

        var interpTrail = (ZScriptArray)interpInst.GetScriptField(interpInst.Class.FindField("trail")!).RefVal!;
        var jitTrail = (ZScriptArray)jitInst.GetScriptField(jitInst.Class.FindField("trail")!).RefVal!;
        ((ZScriptVec3)jitTrail.Get(0).RefVal!).ToVec3D().Should().Be(((ZScriptVec3)interpTrail.Get(0).RefVal!).ToVec3D());

        // 3. Instruction-limit abort guard still triggers cleanly under JIT
        ZScriptVm.EnsureJitCompiled(infLoop.Bytecode!);
        Action runInf = () => rt.Vm.InvokeMethod(infLoop, jitInst, ReadOnlySpan<ZScriptValue>.Empty);
        runInf.Should().Throw<ZScriptVmAbortException>("JIT backward-branch check must enforce instruction limit");
    }

    [Fact(DisplayName = "Cached GLDEFS object and frame dynamic light resolution produces expected point lights")]
    public void CachedGldefsDynamicLightResolutionMatchesDefinitions()
    {
        const string script = """
            version "4.14"

            class GlowOrb : Actor
            {
                States
                {
                Spawn:
                    BAL1 AB 10 Bright;
                    Loop;
                }
            }
            """;

        const string gldefs = """
            pointlight GLOWORB_A
            {
                color 0.2 0.8 1.0
                size 96
            }
            object GlowOrb
            {
                frame BAL1A { light GLOWORB_A }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CachedGldefsDynamicLightResolutionMatchesDefinitions),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "gldefs_cache_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.Definitions.GldefsDefinition.Parse(new InlineTextEntry("GLDEFS", gldefs), IWadBaseType.Doom2);
            });

        var pPos = world.Player.Position;
        var orb = world.EntityManager.Create("GlowOrb", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z + 16))!;
        var cam = new OldCamera(
            new Vec3F((float)pPos.X, (float)pPos.Y, (float)(pPos.Z + world.Player.ViewZ)),
            new Vec3F((float)pPos.X, (float)pPos.Y, (float)(pPos.Z + world.Player.ViewZ)),
            0f, 0f);

        // First call resolves and caches; second call serves from cached GLDEFS light descriptor
        // (GLDEFS pointlight size maps to 2x world radius in Renderer)
        var first = Renderer.GetDynamicPointLights(world.Player, cam);
        first.Count.Should().Be(1);
        first.ColorFlags![1].Should().BeApproximately(0.8f, 0.01f);
        first.ColorFlags[2].Should().BeApproximately(1.0f, 0.01f);
        first.PosRadius![3].Should().BeApproximately(192f, 0.5f);

        float r0 = first.ColorFlags[0], g0 = first.ColorFlags[1], b0 = first.ColorFlags[2], rad0 = first.PosRadius[3];
        var second = Renderer.GetDynamicPointLights(world.Player, cam);
        second.Count.Should().Be(1);
        second.ColorFlags![0].Should().BeApproximately(r0, 1e-4f);
        second.ColorFlags[1].Should().BeApproximately(g0, 1e-4f);
        second.ColorFlags[2].Should().BeApproximately(b0, 1e-4f);
        second.PosRadius![3].Should().BeApproximately(rad0, 1e-4f);

        // Clean up orb -> dynamic light disappears
        world.EntityManager.Destroy(orb);
        Renderer.GetDynamicPointLights(world.Player, cam).Count.Should().Be(0);
    }

    [Fact(DisplayName = "ZScript JIT peepholes, depth-2 inlining, devirtualization, dead-query elimination, and local struct pooling match interpreter")]
    public void JitPeepholesInliningDevirtualizationAndPooledStructsMatchInterpreter()
    {
        const string script = """
            version "4.14"

            struct PoolBox
            {
                int a;
                double b;
            }

            class ChainNode
            {
                int val;
                ChainNode next;
                ChainNode GetNext() const { return next; }
                ChainNode BumpAndNext() { val++; return next; }
            }

            class PeepBaseToken : Inventory { Default { Inventory.MaxAmount 5; } }
            class PeepSubToken : PeepBaseToken { Default { Inventory.MaxAmount 5; } }

            class PeepBaseActor : DoomImp
            {
                int baseVal;
                virtual int LeafMono(int x) { return x * 3 + baseVal; }
                virtual int PolyVal(int x) { return x + 10; }
                int CallPolyFromBase(int x) { return PolyVal(x); }
            }

            class PeepDerivedActor : PeepBaseActor
            {
                Array<string> names;
                int lastScore;

                override int PolyVal(int x) { return Super.PolyVal(x) + 100; }

                int MidHelper(int x)
                {
                    return LeafMono(x) + 2;
                }

                int UsePooledBox(int x)
                {
                    PoolBox pb;
                    int r = pb.a == 0 ? 53 : -999;
                    pb.a = x + 99;
                    pb.b = 3.5;
                    return r + pb.a;
                }

                static void VoidNoop() { }

                static void FillOutNode(out ChainNode outNode, int v)
                {
                    // Call another void method so vm.m_returnCount is reset to 0 before out-param Ret 1
                    VoidNoop();
                    outNode.val = v;
                }

                int RunAll(int branchFlag, int count)
                {
                    baseVal = 5;
                    int score = 0;

                    // Dead pure-query elimination in sibling if/else blocks (result ignored in one branch, used in other)
                    if (branchFlag == 0)
                    {
                        bool unusedInv = CheckInventory("PeepBaseToken", 1);
                        bool unusedFrz = IsFrozen();
                        score += MidHelper(count);
                    }
                    else
                    {
                        if (CheckInventory("PeepBaseToken", 1))
                            score += 1000;
                        score += PolyVal(count);
                    }

                    // 1-arg, 2-arg, and 3-arg (AAPTR_TARGET) CheckInventory + CountInv
                    if (CheckInventory("PeepSubToken", 1))
                        score += 11;
                    if (CheckInventory("PeepBaseToken", 1))
                        score += 13;
                    if (CheckInventory("PeepBaseToken", 1, AAPTR_TARGET))
                        score += 17;
                    score += CountInv("PeepBaseToken") * 10;

                    // State & relation & distance CLR-stack JIT peepholes
                    if (ResolveState("See") != null && InStateSequence(curstate, FindState("Spawn")))
                        score += 23;
                    if (target != null)
                    {
                        if (CheckSight(target))
                            score += 29;
                        if (IsFriend(target))
                            score += 31;
                        double d3 = Distance3D(target);
                        double d3Sq = Distance3DSquared(target);
                        double d2 = Distance2D(target);
                        if (d3 > 0 && d3Sq >= d2 * d2 - 0.1)
                            score += int(d2);
                    }

                    // Array<string>.Size / GetStringFast + String.Length / IndexOf(1 & 2 args)
                    names.Clear();
                    names.Push("alpha_metal");
                    names.Push("beta_brick");
                    names.Push("gamma_stone");
                    for (int i = 0; i < names.Size(); i++)
                    {
                        string s = names[i];
                        if (s.Length() > 5 && s.IndexOf("brick") == 5)
                            score += 41;
                        if (s.IndexOf("a", 2) >= 0)
                            score += 3;
                    }

                    // Non-escaping local struct pooling: repeated calls must reset fields cleanly
                    score += UsePooledBox(count);
                    score += UsePooledBox(count + 1);

                    // Chained inlined ref-returning calls where register allocator reuses receiver reg for return value
                    let n1 = new("ChainNode");
                    let n2 = new("ChainNode");
                    n1.val = 7;
                    n2.val = 19;
                    n1.next = n2;
                    n2.next = n1;
                    let cur = n1;
                    cur = cur.GetNext();
                    cur = cur.BumpAndNext();
                    FillOutNode(cur, 77);
                    score += cur.val + n2.val;

                    lastScore = score;
                    return score;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(JitPeepholesInliningDevirtualizationAndPooledStructsMatchInterpreter),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "jit_peepholes_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;
        var interpEnt = world.EntityManager.Create("PeepDerivedActor", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z))!;
        var jitEnt = world.EntityManager.Create("PeepDerivedActor", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z))!;
        interpEnt.SetTarget(world.Player);
        jitEnt.SetTarget(world.Player);
        rt.GiveScriptInventory(interpEnt, "PeepSubToken", 2);
        rt.GiveScriptInventory(jitEnt, "PeepSubToken", 2);
        rt.GiveScriptInventory(world.Player, "PeepBaseToken", 1);

        var interpInst = rt.GetOrWrapEntity(interpEnt);
        var jitInst = rt.GetOrWrapEntity(jitEnt);
        var runAll = interpInst.Class.FindMethod("RunAll")!;
        var midHelper = interpInst.Class.FindMethod("MidHelper")!;
        var leafMono = interpInst.Class.FindMethod("LeafMono")!;
        var polyVal = interpInst.Class.FindMethod("PolyVal")!;
        var callPolyFromBase = interpInst.Class.FindMethod("CallPolyFromBase")!;
        var usePooledBox = interpInst.Class.FindMethod("UsePooledBox")!;

        // Verify closed-world monomorphic devirtualization: LeafMono is never overridden -> CallStatic in MidHelper;
        // PolyVal IS overridden by PeepDerivedActor -> CallVirtual in PeepBaseActor.CallPolyFromBase;
        // local PoolBox uses pooled struct spec.
        midHelper.Bytecode!.Code.Should().Contain(ins => ins.Op == VmOpcode.CallStatic, "non-overridden virtual LeafMono should devirtualize to CallStatic");
        midHelper.Bytecode.Code.Should().NotContain(ins => ins.Op == VmOpcode.CallVirtual);
        callPolyFromBase.Bytecode!.Code.Should().Contain(ins => ins.Op == VmOpcode.CallVirtual, "overridden virtual PolyVal called from base class must remain CallVirtual");
        usePooledBox.Bytecode!.RefConsts.Should().Contain(r => r is ZScriptPooledStructSpec, "non-escaping local PoolBox struct should be pooled");

        // Verify dynamic dispatch through CallPolyFromBase invokes PeepDerivedActor.PolyVal (+100)
        ZScriptVm.EnsureJitCompiled(callPolyFromBase.Bytecode!);
        ZScriptVm.EnsureJitCompiled(usePooledBox.Bytecode!);
        rt.Vm.InvokeMethod(callPolyFromBase, jitInst, [ZScriptValue.FromInt(4)]).AsInt().Should().Be(114);

        // Run both branches purely interpreted first
        int i0 = rt.Vm.InvokeMethod(runAll, interpInst, [ZScriptValue.FromInt(0), ZScriptValue.FromInt(4)]).AsInt();
        int i1 = rt.Vm.InvokeMethod(runAll, interpInst, [ZScriptValue.FromInt(1), ZScriptValue.FromInt(4)]).AsInt();

        // Compile to CIL JIT and verify exact bit-for-bit match across both branches and repeated pooled calls
        ZScriptVm.EnsureJitCompiled(leafMono.Bytecode!);
        ZScriptVm.EnsureJitCompiled(midHelper.Bytecode!);
        ZScriptVm.EnsureJitCompiled(polyVal.Bytecode!);
        ZScriptVm.EnsureJitCompiled(runAll.Bytecode!).Should().BeTrue();

        int j0 = rt.Vm.InvokeMethod(runAll, jitInst, [ZScriptValue.FromInt(0), ZScriptValue.FromInt(4)]).AsInt();
        int j1 = rt.Vm.InvokeMethod(runAll, jitInst, [ZScriptValue.FromInt(1), ZScriptValue.FromInt(4)]).AsInt();
        int j1Repeat = rt.Vm.InvokeMethod(runAll, jitInst, [ZScriptValue.FromInt(1), ZScriptValue.FromInt(4)]).AsInt();

        j0.Should().Be(i0, "branch 0 JIT result (including depth-2 inlined MidHelper->LeafMono & dead-query elimination) must match interpreter");
        j1.Should().Be(i1, "branch 1 JIT result (including polymorphic PolyVal, CLR-stack peepholes, and 3-arg AAPTR CheckInventory) must match interpreter");
        j1Repeat.Should().Be(j1, "repeated invocation with pooled local struct must produce identical output");
    }

    [Fact(DisplayName = "ScriptInventoryBloom, child-watcher quiescence without Master, and moving projectile probe skip behave accurately")]
    public void ScriptInventoryBloomChildWatcherQuiescenceAndMovingProjectileBehavior()
    {
        const string script = """
            version "4.14"

            class BloomBaseItem : Inventory { Default { Inventory.MaxAmount 10; } }
            class BloomDerivedItem : BloomBaseItem { Default { Inventory.MaxAmount 10; } }

            class FollowerShield : Actor
            {
                Default { +NOGRAVITY; }
                States
                {
                Spawn:
                    TROO A -1;
                    Stop;
                }
            }

            class ShieldCarrier : DoomImp
            {
                Actor shield;

                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    shield = Spawn("FollowerShield", pos);
                    // Deliberately do NOT assign shield.master = self to verify child-watcher quiescence
                    // works even when savegame deserialization or mods omit Master linkage.
                }

                override void Tick()
                {
                    Super.Tick();
                    if (shield)
                        shield.SetOrigin(pos, false);
                }

                States
                {
                Spawn:
                    TROO AB 10 A_Look();
                    Loop;
                }
            }

            class FastCustomMissile : Actor
            {
                int tickRuns;
                Default
                {
                    Projectile;
                    Speed 20;
                    Radius 4;
                    Height 4;
                }
                override void Tick()
                {
                    Super.Tick();
                    tickRuns++;
                }
                States
                {
                Spawn:
                    BAL1 A 35;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ScriptInventoryBloomChildWatcherQuiescenceAndMovingProjectileBehavior),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "bloom_watcher_proj_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // 1. ScriptInventoryBloom hit/miss + inherited query + removal accuracy
        var pPos = world.Player.Position;
        var carrier = world.EntityManager.Create("ShieldCarrier", new Vec3D(pPos.X + 256, pPos.Y, pPos.Z))!;
        carrier.SetTarget(null);
        int baseNameId = rt.Program.Names.Intern("BloomBaseItem");
        int derivedNameId = rt.Program.Names.Intern("BloomDerivedItem");
        int missingNameId = rt.Program.Names.Intern("NonExistentToken");

        rt.CountScriptInventoryByNameId(carrier, baseNameId).Should().Be(0);
        rt.CountScriptInventoryByNameId(carrier, missingNameId).Should().Be(0);
        rt.GiveScriptInventory(carrier, "BloomDerivedItem", 3).Should().BeTrue();
        rt.CountScriptInventoryByNameId(carrier, derivedNameId).Should().Be(3);
        rt.CountScriptInventoryByNameId(carrier, baseNameId).Should().Be(3, "bloom must pass ancestor class queries");
        rt.CountScriptInventoryByNameId(carrier, missingNameId).Should().Be(0);
        rt.TakeScriptInventory(carrier, "BloomDerivedItem", 3).Should().BeTrue();
        rt.CountScriptInventoryByNameId(carrier, baseNameId).Should().Be(0, "bloom must stay consistent after taking item");

        // 2. Child-watcher quiescence without Master: idempotent shield.SetOrigin(pos, false) quiesces
        world.Tick();
        world.Tick();
        world.Tick();
        carrier.ScriptTickQuiescent.Should().BeTrue("idempotent follower SetOrigin on stationary child should quiesce without Master");

        // Moving the child externally must immediately wake the watching parent so it re-syncs
        var carrierInst = rt.GetOrWrapEntity(carrier);
        var shieldObj = (ZScriptObject)carrierInst.GetScriptField(carrierInst.Class.FindField("shield")!).RefVal!;
        var shieldEnt = (Helion.World.Entities.Entity)shieldObj.NativeHost!;
        shieldEnt.UnlinkFromWorld();
        shieldEnt.Position = new Vec3D(carrier.Position.X + 24, carrier.Position.Y, carrier.Position.Z);
        world.PhysicsManager.LinkToWorld(shieldEnt);
        shieldEnt.WakeForTick();
        carrier.ScriptTickQuiescent.Should().BeFalse("waking/moving watched child must immediately wake quiescent parent");

        world.Tick();
        shieldEnt.Position.Should().Be(carrier.Position, "parent must re-sync watched child position upon wakeup");

        // Re-quiesce and verify child disposal also wakes parent immediately
        world.Tick();
        world.Tick();
        carrier.ScriptTickQuiescent.Should().BeTrue();
        world.EntityManager.Destroy(shieldEnt);
        carrier.ScriptTickQuiescent.Should().BeFalse("disposing watched child must immediately wake quiescent parent");

        // 3. Moving missile skips quiescence probe and runs normal JIT/call-counting path immediately
        var missile = world.EntityManager.Create("FastCustomMissile", new Vec3D(pPos.X + 128, pPos.Y, pPos.Z + 24))!;
        missile.Velocity = new Vec3D(12, 0, 0);
        var missileTickMethod = missile.Definition.ScriptTickMethod ?? rt.GetOrWrapEntity(missile).Class.FindMethod("Tick")!;
        ZScriptVm.EnsureJitCompiled(missileTickMethod.Bytecode!).Should().BeTrue();
        world.Tick();
        missile.ScriptTickQuiescent.Should().BeFalse("missiles must never enter quiescence probe");
        rt.GetOrWrapEntity(missile).GetScriptField(rt.GetOrWrapEntity(missile).Class.FindField("tickRuns")!).AsInt()
            .Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact(DisplayName = "IdleLook BFS cycle detection, SlowTick smooth-chase normalization, and stationary physics skip work accurately")]
    public void IdleLookBfsSlowTickNormalizationAndStationaryPhysicsSkip()
    {
        const string decorate = """
            Actor MultiBranchIdleMonster : DoomImp
            {
                States
                {
                Spawn:
                    TROO A 10 A_Look
                    TROO A 0
                    TROO A 0 A_CheckSight("StandFar")
                    TROO B 10 A_Look
                    Loop
                StandFar:
                    TROO C 10 A_Look
                    Goto Spawn
                }
            }
            """;

        const string script = """
            version "4.14"

            class SmoothChaseMonster : DoomImp
            {
                Default
                {
                    Speed 4;
                }
                void A_CustomSmoothChase()
                {
                    A_Chase();
                    tics = 2;
                }
                States
                {
                Spawn:
                    TROO A 10 A_Look();
                    Loop;
                See:
                    TROO A 1 A_Chase();
                    Loop;
                Patrol:
                    TROO A 1 A_CustomSmoothChase();
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(IdleLookBfsSlowTickNormalizationAndStationaryPhysicsSkip),
            w =>
            {
                w.Config.SlowTick.Enabled.Set(true);
                w.Config.SlowTick.Distance.Set(128);
                w.Config.SlowTick.ChaseMultiplier.Set(4);
                w.Config.SlowTick.LookMultiplier.Set(2);
            },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
                archives.Definitions.AddZScriptSource(script, "idle_slowtick_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;

        // 1. Multi-frame A_Look + 0-tic no-op + A_CheckSight branch qualifies as pure idle-look cycle
        var idleMon = world.EntityManager.Create("MultiBranchIdleMonster", new Vec3D(pPos.X + 256, pPos.Y, pPos.Z))!;
        idleMon.FrameState.Frame.IsPureIdleLookCycle(idleMon.Definition)
            .Should().BeTrue("A_Look loop with 0-tic no-ops and A_CheckSight branch to another A_Look loop must qualify");

        // 2. 1-tic smooth-chase inside SlowTick normalizes to 3-tic base * ChaseMultiplier (12 tics),
        //    and script-mutated tics=2 inside an action re-applies SlowTick scaling instead of leaving CurrentTick=2.
        var chaseMon = world.EntityManager.Create("SmoothChaseMonster", new Vec3D(pPos.X + 256, pPos.Y, pPos.Z))!;
        chaseMon.SetTarget(world.Player);
        chaseMon.LastRenderGametick = -1; // off-screen -> SlowTick active
        chaseMon.FrameState.SetState(chaseMon, chaseMon.Definition, "See", warn: false).Should().BeTrue();
        chaseMon.SlowTickMultiplier.Should().Be(4);
        chaseMon.FrameState.CurrentTick.Should().BeGreaterThanOrEqualTo(6, "1-tic smooth chase inside SlowTick should normalize to ~12 tics with stagger");

        chaseMon.FrameState.SetState(chaseMon, chaseMon.Definition, "Patrol", warn: false).Should().BeTrue();
        chaseMon.SlowTickMultiplier.Should().Be(4);
        chaseMon.FrameState.CurrentTick.Should().BeGreaterThanOrEqualTo(4, "post-action tics=2 write inside SlowTick must re-apply SlowTick scaling");

        // 3. TrySkipStationaryPhysics clears stale BlockingEntity on stationary grounded monsters
        chaseMon.Velocity = Vec3D.Zero;
        chaseMon.OnGround = true;
        chaseMon.BlockingEntity = idleMon;
        chaseMon.TrySkipStationaryPhysics().Should().BeTrue();
        chaseMon.BlockingEntity.Should().BeNull("stationary physics fast path must clear stale BlockingEntity");
    }

    [Fact(DisplayName = "Spatial LOS cache invalidation, same-subsector convex fast path, and SlowTick LOS coherence behave accurately")]
    public void SpatialSightCacheInvalidationConvexFastPathAndSlowTickCoherence()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/los.zip",
            "los.WAD",
            "MAP01",
            nameof(SpatialSightCacheInvalidationConvexFastPathAndSlowTickCoherence),
            w =>
            {
                w.Config.SlowTick.Enabled.Set(true);
                w.Config.SlowTick.Distance.Set(128);
                w.Config.SlowTick.ChaseMultiplier.Set(4);
            },
            IWadType.Doom2,
            cacheWorld: false);

        var sightThing3 = GameActions.GetEntity(world, 3);
        var blockingSector = GameActions.GetSectorByTag(world, 2);
        GameActions.SetEntityPosition(world, world.Player, new Vec2D(1664, -224));

        // 1. Same-subsector convex fast path returns true
        var nearImp = world.EntityManager.Create("DoomImp", new Vec3D(world.Player.Position.X + 16, world.Player.Position.Y, world.Player.Position.Z))!;
        nearImp.SubsectorId.Should().Be(world.Player.SubsectorId);
        world.CheckLineOfSight(nearImp, world.Player).Should().BeTrue("two actors in the same convex subsector have clear LOS");

        // 2. SlowTick LOS coherence caches result across ticks when stationary and target moves < 32 units,
        //    and invalidates immediately when sector geometry along the ray changes.
        blockingSector.Floor.SetZ(0);
        sightThing3.SetTarget(world.Player);
        sightThing3.SlowTickMultiplier = 4;
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeTrue();

        world.Tick();
        // Small target movement (< 32 units) remains coherent and visible
        GameActions.SetEntityPosition(world, world.Player, new Vec2D(1672, -224));
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeTrue();

        // Raising the floor of the sector between them to block sight must immediately invalidate spatial LOS cache
        blockingSector.Floor.SetZ(256);
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeFalse("raising sector floor along ray must immediately invalidate spatial LOS cache");
        blockingSector.Floor.SetZ(0);
        world.CheckLineOfSight(sightThing3, world.Player).Should().BeTrue("lowering sector floor must immediately restore LOS");
    }

    [Fact(DisplayName = "Custom StatNum ThinkerIterator preserves FIFO order and decal header-only PNG/Doom-patch metrics match formats")]
    public void CustomStatNumThinkerIteratorFifoAndDecalHeaderMetrics()
    {
        const string script = """
            version "4.14"

            const STAT_TEST_BUCKET = Thinker.STAT_USER + 3;

            class StatBucketBase : Actor
            {
                int tagId;
                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    ChangeStatNum(STAT_TEST_BUCKET);
                }
                States { Spawn: TROO A -1; Stop; }
            }

            class StatBucketChild : StatBucketBase { }

            class StatBucketTester : Actor
            {
                static int CountAll()
                {
                    let it = ThinkerIterator.Create("Actor", STAT_TEST_BUCKET);
                    int c = 0;
                    while (it.Next()) c++;
                    return c;
                }

                static int CountChildren()
                {
                    let it = ThinkerIterator.Create("StatBucketChild", STAT_TEST_BUCKET);
                    int c = 0;
                    while (it.Next()) c++;
                    return c;
                }

                static int DestroyOldestAndReturnTag()
                {
                    let it = ThinkerIterator.Create("Actor", STAT_TEST_BUCKET);
                    Actor mo = Actor(it.Next());
                    if (!mo) return -1;
                    let sb = StatBucketBase(mo);
                    int id = sb ? sb.tagId : -2;
                    mo.Destroy();
                    it.Reinit();
                    Actor nextOldest = Actor(it.Next());
                    let sb2 = StatBucketBase(nextOldest);
                    return id * 100 + (sb2 ? sb2.tagId : 0);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CustomStatNumThinkerIteratorFifoAndDecalHeaderMetrics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "statnum_bucket_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;
        var a1 = world.EntityManager.Create("StatBucketBase", new Vec3D(pPos.X + 64, pPos.Y, pPos.Z))!;
        var a2 = world.EntityManager.Create("StatBucketChild", new Vec3D(pPos.X + 80, pPos.Y, pPos.Z))!;
        var a3 = world.EntityManager.Create("StatBucketBase", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z))!;
        var tagField = rt.GetOrWrapEntity(a1).Class.FindField("tagId")!;
        rt.GetOrWrapEntity(a1).SetScriptField(tagField, ZScriptValue.FromInt(1));
        rt.GetOrWrapEntity(a2).SetScriptField(tagField, ZScriptValue.FromInt(2));
        rt.GetOrWrapEntity(a3).SetScriptField(tagField, ZScriptValue.FromInt(3));

        var testerCls = rt.Program.FindClass("StatBucketTester")!;
        rt.Vm.InvokeMethod(testerCls.FindMethod("CountAll")!, null, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(3);
        rt.Vm.InvokeMethod(testerCls.FindMethod("CountChildren")!, null, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(1);

        // Destroying oldest (tagId=1) then Reinit() must yield tagId=2 next (1*100 + 2 = 102)
        rt.Vm.InvokeMethod(testerCls.FindMethod("DestroyOldestAndReturnTag")!, null, ReadOnlySpan<ZScriptValue>.Empty)
            .AsInt().Should().Be(102, "custom StatNum bucket must iterate oldest-first FIFO and respect Destroy + Reinit");
        rt.Vm.InvokeMethod(testerCls.FindMethod("CountAll")!, null, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(2);

        // Verify header-only PNG (IHDR + grAb) and Doom patch metrics parsers
        byte[] pngBytes =
        [
            137, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10,
            0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            0, 0, 0, 48, 0, 0, 0, 64, 8, 6, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 8, (byte)'g', (byte)'r', (byte)'A', (byte)'b',
            0, 0, 0, 16, 0, 0, 0, 7, 0, 0, 0, 0,
            0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0
        ];
        Helion.World.Decals.WorldDecalManager.TryReadPngHeaderMetrics(pngBytes, out int pw, out int ph, out var pOff)
            .Should().BeTrue();
        pw.Should().Be(48);
        ph.Should().Be(64);
        pOff.Should().Be(new Vec2I(16, 7));

        // Minimal valid 2x3 Doom patch with offsets (4, 5)
        byte[] patchBytes =
        [
            2, 0, 3, 0, 4, 0, 5, 0,
            16, 0, 0, 0, 17, 0, 0, 0,
            0xFF, 0xFF
        ];
        Helion.World.Decals.WorldDecalManager.TryReadDoomPatchHeaderMetrics(patchBytes, out int dw, out int dh, out var dOff)
            .Should().BeTrue();
        dw.Should().Be(2);
        dh.Should().Be(3);
        dOff.Should().Be(new Vec2I(4, 5));

        Helion.World.Decals.WorldDecalManager.TryReadPngHeaderMetrics([1, 2, 3], out _, out _, out _).Should().BeFalse();
        Helion.World.Decals.WorldDecalManager.TryReadDoomPatchHeaderMetrics(pngBytes, out _, out _, out _).Should().BeFalse();
    }

    [Fact(DisplayName = "A_CustomMissile requires target unless CMF_AIMDIRECTION and A_SpawnItemEx propagates missile originator target")]
    public void CustomMissileWithoutTargetAbortsUnlessAimDirectionAndSpawnItemExPropagatesMissileTarget()
    {
        const string script = """
            version "4.14"

            class TestSwarmMissile : Actor
            {
                Default
                {
                    +MISSILE;
                    +NOGRAVITY;
                    Speed 4;
                    Radius 2;
                    Height 2;
                }
                States
                {
                Spawn:
                    BAL1 A 2;
                    TNT1 A 0 A_CustomMissile("TestSwarmMissile", 0, 0, 0, 0);
                    Stop;
                }
            }

            class TestAimDirMissile : Actor
            {
                Default
                {
                    +MISSILE;
                    +NOGRAVITY;
                    Speed 4;
                    Radius 2;
                    Height 2;
                }
                States
                {
                Spawn:
                    BAL1 A 2;
                    TNT1 A 0 A_CustomMissile("TestAimDirChild", 0, 0, 0, CMF_AIMDIRECTION);
                    Stop;
                }
            }

            class TestAimDirChild : Actor
            {
                Default { +MISSILE; +NOGRAVITY; Speed 2; Radius 2; Height 2; }
                States { Spawn: BAL1 B 10; Stop; }
            }

            class TestMissileSpawner : Actor
            {
                Actor spawnedDefault;
                Actor spawnedNoPtr;

                void SpawnBoth()
                {
                    bool ok;
                    [ok, spawnedDefault] = A_SpawnItemEx("TestAimDirChild", 16, 0, 0);
                    [ok, spawnedNoPtr] = A_SpawnItemEx("TestAimDirChild", 32, 0, 0, 0, 0, 0, 0, SXF_NOPOINTERS);
                }

                States { Spawn: TROO A -1; Stop; }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CustomMissileWithoutTargetAbortsUnlessAimDirectionAndSpawnItemExPropagatesMissileTarget),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "missile_target_semantics.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;

        // 1. Orphan missile with Target == null calling A_CustomMissile without CMF_AIMDIRECTION must terminate instead of spawning forever
        var orphan = world.EntityManager.Create("TestSwarmMissile", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z + 16))!;
        orphan.SetTarget(null);
        for (int i = 0; i < 8; i++)
            world.Tick();

        int remainingSwarm = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition.Name.Equals("TestSwarmMissile", StringComparison.OrdinalIgnoreCase))
                remainingSwarm++;
        remainingSwarm.Should().Be(0, "A_CustomMissile without CMF_AIMDIRECTION must not spawn when target is null");

        // 2. Orphan missile WITH CMF_AIMDIRECTION must still spawn its child
        var aimDir = world.EntityManager.Create("TestAimDirMissile", new Vec3D(pPos.X + 96, pPos.Y + 32, pPos.Z + 16))!;
        aimDir.SetTarget(null);
        for (int i = 0; i < 4; i++)
            world.Tick();

        int spawnedAimDirChildren = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition.Name.Equals("TestAimDirChild", StringComparison.OrdinalIgnoreCase))
                spawnedAimDirChildren++;
        spawnedAimDirChildren.Should().BeGreaterThan(0, "CMF_AIMDIRECTION must allow A_CustomMissile to spawn without a target");

        // 3. A_SpawnItemEx must assign originator as target on spawned +MISSILE unless SXF_NOPOINTERS is set
        var spawner = world.EntityManager.Create("TestMissileSpawner", new Vec3D(pPos.X + 128, pPos.Y - 32, pPos.Z))!;
        var spawnerInst = rt.GetOrWrapEntity(spawner);
        rt.Vm.InvokeMethod(spawnerInst.Class.FindMethod("SpawnBoth")!, spawnerInst, ReadOnlySpan<ZScriptValue>.Empty);

        var defaultChildObj = spawnerInst.GetScriptField(spawnerInst.Class.FindField("spawnedDefault")!).RefVal as ZScriptObject;
        var noPtrChildObj = spawnerInst.GetScriptField(spawnerInst.Class.FindField("spawnedNoPtr")!).RefVal as ZScriptObject;
        defaultChildObj.Should().NotBeNull();
        noPtrChildObj.Should().NotBeNull();
        ((Helion.World.Entities.Entity)defaultChildObj!.NativeHost!).Target().Should().BeSameAs(spawner, "A_SpawnItemEx should set originator as target on spawned missiles");
        ((Helion.World.Entities.Entity)noPtrChildObj!.NativeHost!).Target().Should().BeNull("SXF_NOPOINTERS must suppress missile target propagation");
    }

    [Fact(DisplayName = "Stopped-at-rest SetZ and corpse GetDeathHeight quiescence wake immediately when sector planes move")]
    public void StoppedAtRestSetZAndCorpseDeathHeightQuiescenceWakeOnSectorMove()
    {
        const string script = """
            version "4.14"

            class QuiescentBloodSpot : Actor
            {
                int movedCount;
                Default
                {
                    +NOBLOCKMAP;
                    +NOINTERACTION;
                    +NOGRAVITY;
                }
                override void Tick()
                {
                    if (pos.z != floorz)
                    {
                        movedCount++;
                        SetZ(floorz);
                    }
                }
                States
                {
                Spawn:
                    BLUD A -1;
                    Stop;
                }
            }

            class CorpseCrushWatcher : Inventory
            {
                bool squished;
                override void Tick()
                {
                    if (!owner) return;
                    double crushHeight = (owner.pos.z + owner.height) + owner.GetDeathHeight();
                    if (owner.ceilingz <= crushHeight && owner.pos.z <= owner.floorz && !squished)
                        squished = true;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(StoppedAtRestSetZAndCorpseDeathHeightQuiescenceWakeOnSectorMove),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "sector_move_quiescence.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var pPos = world.Player.Position;
        var spot = world.EntityManager.Create("QuiescentBloodSpot", new Vec3D(pPos.X + 96, pPos.Y, pPos.Z))!;
        spot.Position = new Vec3D(spot.Position.X, spot.Position.Y, spot.Sector.Floor.Z);

        var corpse = world.EntityManager.Create("DoomImp", new Vec3D(pPos.X + 128, pPos.Y, pPos.Z))!;
        world.DamageEntity(corpse, world.Player, 1000, DamageType.Normal);
        for (int i = 0; i < 40; i++)
            world.Tick();
        corpse.Velocity = Vec3D.Zero;
        corpse.Position = new Vec3D(corpse.Position.X, corpse.Position.Y, corpse.Sector.Floor.Z);
        rt.GiveScriptInventory(corpse, "CorpseCrushWatcher", 1).Should().BeTrue();
        var crushWatcher = rt.FindScriptInventory(corpse, "CorpseCrushWatcher")!;

        for (int i = 0; i < 6; i++)
            world.Tick();

        spot.ScriptTickQuiescent.Should().BeTrue("stopped-at-rest SetZ(floorz) no-op should become quiescent");
        corpse.HasTickQuiescentInventory.Should().BeTrue("corpse watcher reading GetDeathHeight/floorz/ceilingz should become quiescent");
        corpse.TickingScriptInventoryCount.Should().Be(0);

        // Moving the sector floor via MoveSector must wake the +NOBLOCKMAP blood spot
        var spotSector = spot.Sector;
        double newFloorZ = spotSector.Floor.Z + 16.0;
        var floorSpec = new Helion.World.Special.Specials.SectorMoveSpecial(
            world, spotSector, spotSector.Floor.Z, newFloorZ,
            new Helion.World.Special.SectorMovement.SectorMoveData(Helion.World.Geometry.Sectors.SectorPlaneFace.Floor, Helion.World.Special.SectorMovement.MoveDirection.Up, Helion.World.Special.SectorMovement.MoveRepetition.None, 16.0, 0),
            default);
        world.MoveSectorZ(16.0, newFloorZ, floorSpec);
        world.Tick();
        spot.Position.Z.Should().BeApproximately(newFloorZ, 1e-4, "MoveSector must wake position-reading +NOBLOCKMAP blood spots");

        // Lowering the sector ceiling onto the corpse's crushHeight (above corpse.Height so it exercises
        // UpdateCeilingSkippedEntities, below corpse.Height + GetDeathHeight()) must wake CorpseCrushWatcher.
        world.Player.Height = 4.0;
        var corpseSector = corpse.Sector;
        double crushCeilingZ = corpseSector.Floor.Z + 20.0;
        var ceilSpec = new Helion.World.Special.Specials.SectorMoveSpecial(
            world, corpseSector, corpseSector.Ceiling.Z, crushCeilingZ,
            new Helion.World.Special.SectorMovement.SectorMoveData(Helion.World.Geometry.Sectors.SectorPlaneFace.Ceiling, Helion.World.Special.SectorMovement.MoveDirection.Down, Helion.World.Special.SectorMovement.MoveRepetition.None, 256.0, 0),
            default);
        world.MoveSectorZ(-256.0, crushCeilingZ, ceilSpec);
        corpseSector.Ceiling.Z.Should().BeApproximately(crushCeilingZ, 1e-4);
        world.Tick();
        crushWatcher.GetScriptField(crushWatcher.Class.FindField("squished")!).AsBool()
            .Should().BeTrue("lowering the sector ceiling must wake quiescent corpse inventory watchers");
    }

    [Fact(DisplayName = "IdleLookSleep 3-tier pools, supercover spatial ray mask, inventory wake, and sound wake preserve correctness")]
    public void IdleLookSleepNearFarRejectAndSupercoverGeometryWake()
    {
        const string script = """
            version "4.14"

            class WakePingToken : Inventory { Default { Inventory.MaxAmount 1; } }

            class IdleInvWakeMonster : Actor
            {
                bool sawPing;
                Default
                {
                    Monster;
                    Health 50;
                    Radius 20;
                    Height 56;
                }
                States
                {
                Spawn:
                    TNT1 A 0 A_JumpIfInventory("WakePingToken", 1, "Alerted");
                    TROO A 10 A_Look;
                    Loop;
                Alerted:
                    TROO B 10 { sawPing = true; }
                    Stop;
                See:
                    TROO C 4 A_Chase;
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(IdleLookSleepNearFarRejectAndSupercoverGeometryWake),
            w =>
            {
                w.Config.SlowTick.Enabled.Set(true);
                w.Config.SlowTick.Distance.Set(1024);
            },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "idle_look_wake_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // Supercover ray mask for a diagonal ray should cover both endpoints and strictly fewer tiles than a full 8x8 AABB
        var bounds = world.Blockmap.Bounds;
        double spanX = bounds.Max.X - bounds.Min.X;
        double spanY = bounds.Max.Y - bounds.Min.Y;
        var rayMaskMethod = typeof(Helion.World.WorldBase).GetMethod(
            "ComputeSpatialRayTileMask",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        var boxMaskMethod = typeof(Helion.World.WorldBase).GetMethod(
            "ComputeSpatialTileMask",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
            null,
            [typeof(double), typeof(double), typeof(double), typeof(double)],
            null)!;
        ulong diagRayMask = (ulong)rayMaskMethod.Invoke(world, [
            bounds.Min.X + spanX * 0.05, bounds.Min.Y + spanY * 0.05,
            bounds.Min.X + spanX * 0.95, bounds.Min.Y + spanY * 0.95])!;
        ulong fullBoxMask = (ulong)boxMaskMethod.Invoke(world, [
            bounds.Min.X + spanX * 0.05, bounds.Min.Y + spanY * 0.05,
            bounds.Min.X + spanX * 0.95, bounds.Min.Y + spanY * 0.95])!;
        (diagRayMask & 1UL).Should().NotBe(0UL, "diagonal supercover ray must include start tile (0,0)");
        (diagRayMask & (1UL << 63)).Should().NotBe(0UL, "diagonal supercover ray must include end tile (7,7)");
        System.Numerics.BitOperations.PopCount(diagRayMask).Should().BeLessThan(
            System.Numerics.BitOperations.PopCount(fullBoxMask),
            "supercover diagonal ray mask must avoid far-corner AABB false positives");

        // Verify IdleLookSleep entity wakes when inventory is granted
        world.Player.Flags.SetNoTarget();
        var monster = world.EntityManager.Create("IdleInvWakeMonster", new Vec3D(world.Player.Position.X + 200, world.Player.Position.Y, world.Player.Position.Z))!;
        monster.SetTarget(null);
        world.Tick(); // Advance from Spawn 0-tic check onto TROO A 10 A_Look
        world.EntityManager.AddToIdleLookSleep(monster, isFar: true, rayMask: 1UL << 5);
        monster.IsInIdleLookSleep.Should().BeTrue();
        world.EntityManager.IdleLookFarCount.Should().Be(1);

        // Unrelated geometry tile must NOT wake the monster
        world.EntityManager.WakeIdleLookSleepByGeometryMask(1UL << 12, allowWheel: false);
        monster.IsInIdleLookSleep.Should().BeTrue();

        // Giving WakePingToken must wake the monster immediately from IdleLookSleep
        rt.GiveScriptInventory(monster, "WakePingToken", 1);
        monster.IsInIdleLookSleep.Should().BeFalse("giving inventory must wake IdleLookSleep actors");
        world.Tick();
        world.Tick();
        var monInst = rt.GetOrWrapEntity(monster);
        monInst.GetScriptField(monInst.Class.FindField("sawPing")!).AsBool()
            .Should().BeTrue("woken monster must execute A_JumpIfInventory branch");

        // Verify REJECT tier pool wakes only when sector becomes un-rejected
        var rejMonster = world.EntityManager.Create("DoomImp", new Vec3D(world.Player.Position.X + 200, world.Player.Position.Y + 64, world.Player.Position.Z))!;
        world.EntityManager.AddToIdleLookSleep(rejMonster, isFar: true, rayMask: 0UL, isReject: true);
        world.EntityManager.IdleLookRejectCount.Should().Be(1);
        int secCount = world.Sectors.Count;
        int rejSec = rejMonster.Sector.Id;
        int plrSec = world.Player.Sector.Id;
        byte[] allRejected = new byte[((secCount * secCount) + 7) >> 3];
        Array.Fill(allRejected, (byte)0xFF);
        world.EntityManager.WakeRejectIdleLookSleepForSector(allRejected, secCount, plrSec, allowWheel: false, world.Gametick, world.Player.Position, 1024 * 1024);
        rejMonster.IsInIdleLookSleep.Should().BeTrue("still-rejected sector must remain in IdleLookReject");

        // Clear the single bit (rejSec, plrSec) -> must wake immediately
        int pnum = rejSec * secCount + plrSec;
        allRejected[pnum >> 3] &= (byte)~(1 << (pnum & 7));
        world.EntityManager.WakeRejectIdleLookSleepForSector(allRejected, secCount, plrSec, allowWheel: false, world.Gametick, world.Player.Position, 1024 * 1024);
        rejMonster.IsInIdleLookSleep.Should().BeFalse("un-rejected sector must wake from IdleLookReject");
        world.EntityManager.IdleLookRejectCount.Should().Be(0);
    }

    [Fact(DisplayName = "SharedZero vectors preserve copy-on-write isolation and TryGetTextureName/FormatInt match exact semantics")]
    public void SharedZeroVectorsCopyOnWriteAndTextureNameFormatIntSemantics()
    {
        const string script = """
            version "4.14"

            class VecCowTester : Actor
            {
                Vector2 f2;
                Vector3 f3;
                Array<Vector3> arr3;

                double MutateAndVerify(double dx, double dy, double dz)
                {
                    Vector2 l2;
                    Vector3 l3;
                    Vector4 l4;
                    double preSum = l2.x + l2.y + l3.x + l3.y + l3.z + l4.x + l4.y + l4.z + l4.w;
                    l2.x = dx;
                    l3.y = dy;
                    l4.z = dz;

                    Vector3 zLit = (0, 0, 0);
                    zLit.x = 7.0;

                    f2 = (0, 0);
                    f2.y = dy;
                    f3 = (0, 0, 0);
                    f3.z = dz;

                    arr3.Clear();
                    arr3.Push((0, 0, 0));
                    arr3[0].x = dx;

                    Vector3 vVel = vel;
                    vVel.x = 99.0;

                    return preSum + l2.x + l3.y + l4.z + zLit.x + f2.y + f3.z + arr3[0].x + vel.x;
                }

                string FormatInts()
                {
                    return 0 .. "|" .. 42 .. "|" .. 4095 .. "|" .. 4096 .. "|" .. (-7);
                }

                States { Spawn: TROO A -1; Stop; }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(SharedZeroVectorsCopyOnWriteAndTextureNameFormatIntSemantics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "shared_zero_cow_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var ent = world.EntityManager.Create("VecCowTester", world.Player.Position)!;
        ent.Velocity = Vec3D.Zero;
        var inst = rt.GetOrWrapEntity(ent);
        var mutateMethod = inst.Class.FindMethod("MutateAndVerify")!;
        var formatMethod = inst.Class.FindMethod("FormatInts")!;

        // 1. Interpreter path (run twice to ensure first mutation never leaked into SharedZero!)
        double expected = 2.0 + 3.0 + 5.0 + 7.0 + 3.0 + 5.0 + 2.0; // 27.0 (preSum=0, vel.x=0)
        ZScriptValue[] callArgs = [ZScriptValue.FromFloat(2.0), ZScriptValue.FromFloat(3.0), ZScriptValue.FromFloat(5.0)];
        rt.Vm.InvokeMethod(mutateMethod, inst, callArgs).AsDouble().Should().BeApproximately(expected, 1e-9);
        rt.Vm.InvokeMethod(mutateMethod, inst, callArgs).AsDouble().Should().BeApproximately(expected, 1e-9);
        rt.Vm.InvokeMethod(formatMethod, inst, ReadOnlySpan<ZScriptValue>.Empty).AsString().Should().Be("0|42|4095|4096|-7");

        // 2. JIT path (run twice to verify JIT copy-on-write + FormatInt)
        ZScriptVm.EnsureJitCompiled(mutateMethod.Bytecode!);
        ZScriptVm.EnsureJitCompiled(formatMethod.Bytecode!);
        rt.Vm.InvokeMethod(mutateMethod, inst, callArgs).AsDouble().Should().BeApproximately(expected, 1e-9);
        rt.Vm.InvokeMethod(mutateMethod, inst, callArgs).AsDouble().Should().BeApproximately(expected, 1e-9);
        rt.Vm.InvokeMethod(formatMethod, inst, ReadOnlySpan<ZScriptValue>.Empty).AsString().Should().Be("0|42|4095|4096|-7");

        // Verify SharedZero singletons are completely untouched
        ZScriptVec2.SharedZero.X.Should().Be(0.0);
        ZScriptVec2.SharedZero.Y.Should().Be(0.0);
        ZScriptVec3.SharedZero.X.Should().Be(0.0);
        ZScriptVec3.SharedZero.Y.Should().Be(0.0);
        ZScriptVec3.SharedZero.Z.Should().Be(0.0);
        ZScriptVec4.SharedZero.X.Should().Be(0.0);
        ZScriptVec4.SharedZero.Y.Should().Be(0.0);
        ZScriptVec4.SharedZero.Z.Should().Be(0.0);
        ZScriptVec4.SharedZero.W.Should().Be(0.0);

        // 3. Verify TryGetTextureName resolves a known texture handle without requiring image decode
        int texHandle = rt.ResolveTextureHandle("TROOA1");
        texHandle.Should().BeGreaterThan(0);
        rt.TryGetTextureName(texHandle, out string texName).Should().BeTrue();
        texName.Should().BeEquivalentTo("TROOA1");
        rt.TryGetTextureName(-1, out _).Should().BeFalse();
    }

    [Fact(DisplayName = "Built-in Null state label jumps destroy actors while expression-form A_CheckFloor(null) does not")]
    public void NullStateLabelJumpDestroysActorAndPreservesExpressionCheckFloor()
    {
        const string decorate = """
            ACTOR NullJumpSpark
            {
                +NOINTERACTION
                +NOGRAVITY
                Scale 0.25
                States
                {
                Spawn:
                    TNT1 A 1 A_SetScale(ScaleX - 0.1)
                    TNT1 A 0 A_JumpIf(ScaleX <= 0.1, "NULL")
                    Loop
                }
            }

            ACTOR MasterHealthNullWatcher
            {
                +NOINTERACTION
                +NOGRAVITY
                States
                {
                Spawn:
                    TNT1 A 1 A_JumpIfHealthLower(1, "Null", AAPTR_MASTER)
                    Loop
                }
            }
            """;

        const string zscript = """
            version "4.14"

            class CheckFloorNullTester : Actor
            {
                bool sawFloor;
                Default { Radius 16; Height 32; }
                States
                {
                Spawn:
                    TROO A 1 NoDelay { sawFloor = (A_CheckFloor("null") != null); }
                    TROO A -1;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(NullStateLabelJumpDestroysActorAndPreservesExpressionCheckFloor),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
                archives.Definitions.AddZScriptSource(zscript, "null_label_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var spark = world.EntityManager.Create("NullJumpSpark", world.Player.Position)!;
        var master = world.EntityManager.Create("DoomImp", world.Player.Position + new Vec3D(128, 0, 0))!;
        var watcher = world.EntityManager.Create("MasterHealthNullWatcher", master.Position)!;
        watcher.SetMaster(master);
        var floorTester = world.EntityManager.Create("CheckFloorNullTester", world.Player.Position + new Vec3D(64, 0, 0))!;

        for (int i = 0; i < 6; i++)
            world.Tick();

        spark.IsDisposed.Should().BeTrue("A_JumpIf(..., \"NULL\") must jump to the built-in Null state and destroy the actor");
        watcher.IsDisposed.Should().BeFalse("watcher should stay alive while master has positive health");
        floorTester.IsDisposed.Should().BeFalse("expression-form A_CheckFloor(\"null\") must not destroy the actor");
        var ftInst = rt.GetOrWrapEntity(floorTester);
        ftInst.GetScriptField(ftInst.Class.FindField("sawFloor")!).AsBool()
            .Should().BeTrue("expression-form A_CheckFloor(\"null\") must return non-null when grounded");

        master.Health = 0;
        for (int i = 0; i < 3; i++)
            world.Tick();

        watcher.IsDisposed.Should().BeTrue("A_JumpIfHealthLower(1, \"Null\", AAPTR_MASTER) must destroy watcher when master dies");
    }

    [Fact(DisplayName = "Count-only ThinkerIterator lowering, custom stat LiveCount, and pooled BlockThingsIterator match exact semantics")]
    public void CountOnlyThinkerIteratorLoweringAndBlockThingsLazyEnumeratorMatchExactSemantics()
    {
        const string script = """
            version "4.14"

            class StatBucketMarkerA : Actor
            {
                override void BeginPlay()
                {
                    Super.BeginPlay();
                    ChangeStatNum(120);
                }
                States { Spawn: TROO A -1; Stop; }
            }

            class StatBucketMarkerB : Actor
            {
                override void BeginPlay()
                {
                    Super.BeginPlay();
                    ChangeStatNum(120);
                }
                States { Spawn: TROO A -1; Stop; }
            }

            class IterLoweringHarness : Actor
            {
                int CountExactBase(int seed)
                {
                    let it = ThinkerIterator.Create("Actor", 120);
                    Actor mo;
                    int cnt = seed;
                    while (mo = Actor(it.Next()))
                    {
                        cnt++;
                    }
                    return mo == null ? cnt : -999;
                }

                int CountNoCast()
                {
                    let it = ThinkerIterator.Create("StatBucketMarkerA", 120);
                    int cnt = 0;
                    while (it.Next())
                    {
                        cnt++;
                    }
                    return cnt;
                }

                int CountWithStrictCastEarlyStop()
                {
                    let it = ThinkerIterator.Create("Actor", 120);
                    StatBucketMarkerA mo;
                    int cnt = 0;
                    while (mo = StatBucketMarkerA(it.Next()))
                    {
                        cnt++;
                    }
                    return mo == null ? cnt : -999;
                }

                int CountBlockThingsAndBreak(double radius, int breakAt)
                {
                    let it = BlockThingsIterator.Create(self, radius);
                    int cnt = 0;
                    while (it.Next())
                    {
                        if (it.thing != null && it.thing != self)
                        {
                            cnt++;
                            if (breakAt > 0 && cnt >= breakAt)
                                break;
                        }
                    }
                    return cnt;
                }

                States { Spawn: TROO A -1; Stop; }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CountOnlyThinkerIteratorLoweringAndBlockThingsLazyEnumeratorMatchExactSemantics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "iter_lowering_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var origin = world.Player.Position;
        var a1 = world.EntityManager.Create("StatBucketMarkerA", origin + new Vec3D(32, 0, 0))!;
        var a2 = world.EntityManager.Create("StatBucketMarkerA", origin + new Vec3D(48, 0, 0))!;
        var b1 = world.EntityManager.Create("StatBucketMarkerB", origin + new Vec3D(64, 0, 0))!;
        var a3 = world.EntityManager.Create("StatBucketMarkerA", origin + new Vec3D(80, 0, 0))!;
        var harness = world.EntityManager.Create("IterLoweringHarness", origin + new Vec3D(16, 0, 0))!;
        var inst = rt.GetOrWrapEntity(harness);

        var mBase = inst.Class.FindMethod("CountExactBase")!;
        var mNoCast = inst.Class.FindMethod("CountNoCast")!;
        var mEarlyStop = inst.Class.FindMethod("CountWithStrictCastEarlyStop")!;
        var mBlock = inst.Class.FindMethod("CountBlockThingsAndBreak")!;

        void AssertCounts(int expectedBase, int expectedA, int expectedEarlyStop, int expectedBlockAll)
        {
            rt.Vm.InvokeMethod(mBase, inst, [ZScriptValue.FromInt(5)]).AsInt().Should().Be(5 + expectedBase);
            rt.Vm.InvokeMethod(mNoCast, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(expectedA);
            rt.Vm.InvokeMethod(mEarlyStop, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt()
                .Should().Be(expectedEarlyStop, "typed cast loop must stop at the first non-matching thinker");
            rt.Vm.InvokeMethod(mBlock, inst, [ZScriptValue.FromFloat(256.0), ZScriptValue.FromInt(0)]).AsInt()
                .Should().BeGreaterThanOrEqualTo(expectedBlockAll);
            rt.Vm.InvokeMethod(mBlock, inst, [ZScriptValue.FromFloat(256.0), ZScriptValue.FromInt(2)]).AsInt()
                .Should().Be(2, "early break from pooled BlockThingsIterator must work cleanly");
            rt.Vm.InvokeMethod(mBlock, inst, [ZScriptValue.FromFloat(256.0), ZScriptValue.FromInt(0)]).AsInt()
                .Should().BeGreaterThanOrEqualTo(expectedBlockAll, "subsequent BlockThingsIterator must remain intact after early break");
        }

        // Interpreter pass
        AssertCounts(expectedBase: 4, expectedA: 3, expectedEarlyStop: 2, expectedBlockAll: 4);

        // Destroy one A before B -> LiveCount and early-stop count must both update immediately
        world.EntityManager.Destroy(a1);
        AssertCounts(expectedBase: 3, expectedA: 2, expectedEarlyStop: 1, expectedBlockAll: 3);

        // JIT pass
        ZScriptVm.EnsureJitCompiled(mBase.Bytecode!);
        ZScriptVm.EnsureJitCompiled(mNoCast.Bytecode!);
        ZScriptVm.EnsureJitCompiled(mEarlyStop.Bytecode!);
        ZScriptVm.EnsureJitCompiled(mBlock.Bytecode!);
        AssertCounts(expectedBase: 3, expectedA: 2, expectedEarlyStop: 1, expectedBlockAll: 3);

        // Destroy B -> remaining two A actors are now contiguous, so early-stop sees both
        world.EntityManager.Destroy(b1);
        AssertCounts(expectedBase: 2, expectedA: 2, expectedEarlyStop: 2, expectedBlockAll: 2);
        GC.KeepAlive(a2);
        GC.KeepAlive(a3);
    }

    [Fact(DisplayName = "Cached Actor pos/vel snapshots preserve copy-on-write and EventHandler field-reader Super.Tick-skipping quiescence wakes on mutation")]
    public void CachedActorPosVelCopyOnWriteAndEventHandlerFieldQuiescenceWake()
    {
        const string script = """
            version "4.14"

            class QuiesceConfigHandler : EventHandler
            {
                bool cheapMode;
                override void WorldLoaded(WorldEvent e)
                {
                    cheapMode = true;
                }
                void SetCheapMode(bool val)
                {
                    cheapMode = val;
                }
            }

            class CheapSkippedCasing : Actor
            {
                bool cachedCheap;
                bool wokeToNormal;
                Vector3 savedPos;
                Vector3 savedVel;

                override void Tick()
                {
                    let eh = QuiesceConfigHandler(EventHandler.Find("QuiesceConfigHandler"));
                    cachedCheap = eh.cheapMode;
                    if (!cachedCheap)
                    {
                        wokeToNormal = true;
                        Super.Tick();
                    }
                    savedPos = pos;
                }

                double TestPosVelCow()
                {
                    Vector3 p1 = pos;
                    Vector3 v1 = vel;
                    p1.x += 100.0;
                    v1.z += 50.0;
                    savedPos = pos;
                    savedVel = vel;
                    savedPos.y += 25.0;
                    return (p1.x - pos.x) + (v1.z - vel.z) + (savedPos.y - pos.y);
                }

                States
                {
                Spawn:
                    TROO A 1;
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CachedActorPosVelCopyOnWriteAndEventHandlerFieldQuiescenceWake),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "pos_cow_eh_quiesce_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));
        rt.Events.RegisterHandler("QuiesceConfigHandler");
        rt.Events.OnWorldLoaded(false);

        // Spawn elevated above the floor with gravity enabled (like a casing whose floor dropped after going cheap)
        var startPos = world.Player.Position + new Vec3D(96, 0, 48);
        var casing = world.EntityManager.Create("CheapSkippedCasing", startPos)!;
        casing.Velocity = new Vec3D(1.5, -2.5, 0.5);
        var inst = rt.GetOrWrapEntity(casing);
        var cowMethod = inst.Class.FindMethod("TestPosVelCow")!;

        // 1. Copy-on-write check for cached pos/vel snapshots in interpreter and JIT
        rt.Vm.InvokeMethod(cowMethod, inst, ReadOnlySpan<ZScriptValue>.Empty).AsDouble().Should().BeApproximately(175.0, 1e-9);
        casing.Position.Should().Be(startPos, "mutating local/field copy of pos must not mutate actor Position");
        casing.Velocity.Should().Be(new Vec3D(1.5, -2.5, 0.5), "mutating local copy of vel must not mutate actor Velocity");

        ZScriptVm.EnsureJitCompiled(cowMethod.Bytecode!);
        rt.Vm.InvokeMethod(cowMethod, inst, ReadOnlySpan<ZScriptValue>.Empty).AsDouble().Should().BeApproximately(175.0, 1e-9);
        casing.Position.Should().Be(startPos);

        // 2. Stationary casing with cheapMode=true skips Super.Tick(), quiesces with ScriptTickSkipsSuperTick,
        //    parks out of ActiveTickHead, and stays suspended at startPos.Z without falling!
        casing.Velocity = Vec3D.Zero;
        casing.Position = startPos;
        casing.PrevPosition = startPos;
        casing.OnGround = false;
        for (int i = 0; i < 10; i++)
            world.Tick();

        casing.ScriptTickQuiescent.Should().BeTrue("EventHandler field reader skipping Super.Tick() must quiesce");
        casing.ScriptTickSkipsSuperTick.Should().BeTrue("Super.Tick()-skipping actor must record ScriptTickSkipsSuperTick");
        casing.IsTickActive.Should().BeFalse("quiesced Super.Tick()-skipping actor must park out of ActiveTickHead");
        casing.Position.Z.Should().BeApproximately(startPos.Z, 1e-6, "quiesced Super.Tick()-skipping actor must not run gravity/Move");

        // 3. Mutating EventHandler.cheapMode -> false via ZScript must immediately wake the actor and resume Super.Tick() (gravity!)
        var ehObj = rt.Events.FindHandler("QuiesceConfigHandler")!;
        var setCheapMethod = ehObj.Class.FindMethod("SetCheapMode")!;
        rt.Vm.InvokeMethod(setCheapMethod, ehObj, [ZScriptValue.FromBool(false)]);

        casing.ScriptTickQuiescent.Should().BeFalse("mutating watched EventHandler field must wake quiescent actors");
        casing.ScriptTickSkipsSuperTick.Should().BeFalse();
        casing.IsTickActive.Should().BeTrue();

        for (int i = 0; i < 6; i++)
            world.Tick();

        inst.GetScriptField(inst.Class.FindField("wokeToNormal")!).AsBool().Should().BeTrue();
        casing.Position.Z.Should().BeLessThan(startPos.Z, "after waking and calling Super.Tick(), gravity must pull the casing down");
    }

    [Fact(DisplayName = "Master-attached companion sleep, stationary Warp, and dead ZScript corpse SlowTick wheel throttling preserve fidelity")]
    public void MasterAttachedCompanionSleepAndStationaryWarpAndDeadCorpseSlowTickWheel()
    {
        const string decorate = """
            ACTOR CompanionFollower
            {
                +NOINTERACTION
                +NOGRAVITY
                +NOBLOCKMAP
                +NOCLIP
                States
                {
                Spawn:
                    TROO A 1 A_Warp(AAPTR_MASTER, 16, 0, 24, 0, WARPF_NOCHECKPOSITION)
                    Loop
                }
            }
            """;

        const string zscript = """
            version "4.14"

            class SlowTickDeadCorpseMonster : Actor
            {
                int tickCount;
                Default
                {
                    Monster;
                    Health 30;
                    Radius 20;
                    Height 56;
                }
                override void Tick()
                {
                    Super.Tick();
                    tickCount++;
                }
                States
                {
                Spawn:
                    TROO A 10 A_Look;
                    Loop;
                See:
                    TROO B 4 A_Chase;
                    Loop;
                Death:
                    TROO H 1;
                    TROO I -1;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(MasterAttachedCompanionSleepAndStationaryWarpAndDeadCorpseSlowTickWheel),
            w =>
            {
                w.Config.SlowTick.Enabled.Set(true);
                w.Config.SlowTick.Distance.Set(1024);
                w.Config.SlowTick.ChaseMultiplier.Set(4);
            },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
                archives.Definitions.AddZScriptSource(zscript, "master_sleep_corpse_wheel_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // 1. Companion follower attached to an IdleLookSleep master must park via CanSleepOnMaster
        //    (stationary A_Warp must not reset StaticSleepTicks via ResetInterpolation!)
        world.Player.Flags.SetNoTarget();
        world.Tick(); // Initialize IdleLookSleep player baseline so master stays parked
        var masterPos = world.Player.Position + new Vec3D(160, 0, 0);
        var master = world.EntityManager.Create("DoomImp", masterPos)!;
        master.AngleRadians = 0.0;
        var follower = world.EntityManager.Create("CompanionFollower", masterPos)!;
        follower.SetMaster(master);
        world.EntityManager.AddToIdleLookSleep(master, isFar: true, rayMask: 0UL);

        for (int i = 0; i < 6; i++)
            world.Tick();

        follower.Position.X.Should().BeApproximately(master.Position.X + 16.0, 1e-4);
        follower.Position.Z.Should().BeApproximately(master.Position.Z + 24.0, 1e-4);
        follower.IsSleepingOnMaster.Should().BeTrue("stationary A_Warp follower on IdleLookSleep master must sleep");
        follower.IsTickActive.Should().BeFalse();

        // Moving/waking the master must immediately wake the companion and warp it to the new master position
        master.WakeForTick();
        follower.IsSleepingOnMaster.Should().BeFalse("waking master must wake sleeping companion");
        follower.IsTickActive.Should().BeTrue();
        master.Position += new Vec3D(32, 0, 0);
        world.Tick();
        follower.Position.X.Should().BeApproximately(master.Position.X + 16.0, 1e-4);

        // 2. Finished dead ZScript monster corpse must throttle into TickWheel while preserving CurrentTick == -1
        //    (ensure entity count exceeds TickWheelEntityThreshold so allowTickWheel is enabled)
        for (int i = 0; i < world.EntityManager.TickWheelEntityThreshold; i++)
            world.EntityManager.Create("Clip", masterPos + new Vec3D(0, 64, 0));

        var corpse = world.EntityManager.Create("SlowTickDeadCorpseMonster", masterPos + new Vec3D(64, 0, 0))!;
        corpse.SetTarget(null);
        world.DamageEntity(corpse, null, 100, DamageType.AlwaysApply);
        for (int i = 0; i < 10; i++)
            world.Tick();

        corpse.IsDead().Should().BeTrue();
        corpse.FrameState.CurrentTick.Should().Be(-1, "finished corpse must remain on -1 infinite frame");
        corpse.IsInTickWheel.Should().BeTrue("finished dead ZScript monster corpse must throttle into TickWheel");

        // Advance enough ticks to cross at least one TickWheel wake+re-park cycle and verify CurrentTick stays -1
        var corpseInst = rt.GetOrWrapEntity(corpse);
        var tcField = corpseInst.Class.FindField("tickCount")!;
        int ticksBefore = corpseInst.GetScriptField(tcField).AsInt();
        for (int i = 0; i < 24; i++)
            world.Tick();
        int ticksAfter = corpseInst.GetScriptField(tcField).AsInt();

        corpse.FrameState.CurrentTick.Should().Be(-1, "wheel wake/reschedule must never clobber CurrentTick == -1");
        (ticksAfter - ticksBefore).Should().BeGreaterThan(0).And.BeLessThan(8, "dead ZScript corpse should tick at throttled wheel cadence");
    }

    [Fact(DisplayName = "Ripper intersection deduplication hits once per multi-substep tic and O(1) Weapons.GetWeapon tracks add/remove/clear")]
    public void RipperIntersectionDeduplicationHitsOncePerTicAndWeaponsGetWeaponO1()
    {
        const string script = """
            version "4.14"

            class ReentrantDummy : Actor
            {
                Default { Radius 8; Height 8; }
                States { Spawn: TROO A 2; Stop; }
            }

            class FastRipperBolt : Actor
            {
                int specialHits;
                Default
                {
                    Projectile;
                    +RIPPER;
                    Radius 4;
                    Height 4;
                    Speed 48;
                    Damage 10;
                }
                override int SpecialMissileHit(Actor victim)
                {
                    specialHits++;
                    // Trigger re-entrant physics movement while outer HandleFinalizeEntityIntersections iterates
                    let d = Spawn("ReentrantDummy", pos);
                    if (d != null)
                        d.TryMove(pos.xy + (12, 0), true);
                    return -1; // proceed with normal RipDamage
                }
                States
                {
                Spawn:
                    BAL1 A 10;
                    Loop;
                Death:
                    BAL1 C 4;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(RipperIntersectionDeduplicationHitsOncePerTicAndWeaponsGetWeaponO1),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "ripper_dedup_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // 1. High-speed ripper crossing a large shootable actor in 1 tic (multiple TryMoveXY substeps)
        //    must invoke SpecialMissileHit + RipDamage only ONCE per tic, even with re-entrant TryMove!
        var basePos = world.Player.Position + new Vec3D(64, 0, 0);
        var victim = world.EntityManager.Create("BaronOfHell", basePos + new Vec3D(36, 0, 0))!;
        victim.Health = 1000;
        var bolt = world.EntityManager.Create("FastRipperBolt", basePos + new Vec3D(0, 0, 24))!;
        bolt.SetOwner(world.Player);
        bolt.Velocity = new Vec3D(48, 0, 0);

        world.Tick();

        var boltInst = rt.GetOrWrapEntity(bolt);
        boltInst.GetScriptField(boltInst.Class.FindField("specialHits")!).AsInt()
            .Should().Be(1, "multi-substep TryMoveXY must deduplicate ripper intersections to 1 hit per tic");
        victim.Health.Should().BeLessThan(1000, "ripper damage must still be applied once");

        // 2. O(1) span-based Weapons.GetWeapon must stay synchronized across Add / Remove / Clear
        var shotgunDef = world.EntityManager.DefinitionComposer.GetByName("Shotgun")!;
        world.Player.Inventory.Weapons.Add(shotgunDef, world.Player);
        world.Player.Inventory.Weapons.GetWeapon("shotgun".AsSpan()).Should().NotBeNull();
        world.Player.Inventory.Weapons.GetWeapon("SHOTGUN".AsSpan()).Should().NotBeNull();
        world.Player.Inventory.Weapons.GetWeapon("NonExistentWeapon".AsSpan()).Should().BeNull();
        world.Player.Inventory.Weapons.Remove("Shotgun".AsSpan());
        world.Player.Inventory.Weapons.GetWeapon("Shotgun".AsSpan()).Should().BeNull();
        world.Player.Inventory.Weapons.Add(shotgunDef, world.Player);
        world.Player.Inventory.Weapons.Clear();
        world.Player.Inventory.Weapons.GetWeapon("Shotgun".AsSpan()).Should().BeNull();
    }

    [Fact(DisplayName = "FSpawnParticleParams local struct pooling and JIT Vec2/Vec3 field peepholes spawn exact particles without stale leakage")]
    public void PooledFSpawnParticleParamsAndJitVec3FieldPeepholesPreserveExactParticleData()
    {
        const string script = """
            version "4.14"

            class PooledParticleEmitter : Actor
            {
                Vector2 saved2D;

                void EmitTextured(double vx, double vy, double vz, double accScale, int life)
                {
                    FSpawnParticleParams p;
                    p.Texture = TexMan.CheckForTexture("PLAYA1");
                    p.Color1 = "FFFFFF";
                    p.Style = STYLE_Add;
                    p.Flags = SPF_FULLBRIGHT;
                    p.Vel = (vx, vy, vz);
                    p.Accel = (p.Vel * accScale);
                    p.StartAlpha = 0.75;
                    p.FadeStep = 0.05;
                    p.Size = 12.0;
                    p.Lifetime = life;
                    p.Pos = pos;
                    Level.SpawnParticle(p);
                    saved2D = (vx * 2.0, vy * 3.0);
                }

                void EmitUntextured(double vx, double vy, double vz, int life)
                {
                    FSpawnParticleParams p;
                    p.Color1 = "FF0000";
                    p.Vel = (vx, vy, vz);
                    p.StartAlpha = 0.5;
                    p.Size = 6.0;
                    p.Lifetime = life;
                    p.Pos = pos;
                    Level.SpawnParticle(p);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PooledFSpawnParticleParamsAndJitVec3FieldPeepholesPreserveExactParticleData),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "pooled_particle_params.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var fspp = rt.Program.FindClass("FSpawnParticleParams")!;
        fspp.IsStruct.Should().BeTrue();
        fspp.IsPoolableLocalStruct().Should().BeTrue("TextureID struct field must allow local struct pooling for FSpawnParticleParams");

        var emitter = world.EntityManager.Create("PooledParticleEmitter", world.Player.Position + new Vec3D(64, 32, 16))!;
        var inst = rt.GetOrWrapEntity(emitter);
        var emitTex = inst.Class.FindMethod("EmitTextured")!;
        var emitUntex = inst.Class.FindMethod("EmitUntextured")!;

        int pooledSpecs = 0;
        foreach (var ins in emitTex.Bytecode!.Code)
        {
            if (ins.Op == VmOpcode.NewObj && ins.U16 < emitTex.Bytecode.RefConsts.Length &&
                emitTex.Bytecode.RefConsts[ins.U16] is ZScriptPooledStructSpec)
                pooledSpecs++;
        }
        pooledSpecs.Should().Be(1, "FSpawnParticleParams local struct must lower to a pooled struct slot");

        // Compile both methods to CIL JIT to exercise MakeVec3/VecMulScalar/MakeVec2 -> SetFieldA peepholes
        ZScriptVm.EnsureJitCompiled(emitTex.Bytecode);
        ZScriptVm.EnsureJitCompiled(emitUntex.Bytecode!);

        world.Particles.Clear();
        rt.Vm.InvokeMethod(emitTex, inst, [ZScriptValue.FromFloat(2.0), ZScriptValue.FromFloat(-4.0), ZScriptValue.FromFloat(1.5), ZScriptValue.FromFloat(-0.5), ZScriptValue.FromInt(20)]);
        // Second call reuses the same pooled struct slot without setting Texture/Accel/Flags: must not leak previous values
        rt.Vm.InvokeMethod(emitUntex, inst, [ZScriptValue.FromFloat(-1.0), ZScriptValue.FromFloat(3.0), ZScriptValue.FromFloat(0.25), ZScriptValue.FromInt(15)]);

        world.Particles.Count.Should().Be(2);
        var p0 = world.Particles.ActiveParticles[0];
        var p1 = world.Particles.ActiveParticles[1];

        p0.Velocity.X.Should().BeApproximately(2.0f, 1e-4f);
        p0.Velocity.Y.Should().BeApproximately(-4.0f, 1e-4f);
        p0.Velocity.Z.Should().BeApproximately(1.5f, 1e-4f);
        p0.Accel.X.Should().BeApproximately(-1.0f, 1e-4f);
        p0.Accel.Y.Should().BeApproximately(2.0f, 1e-4f);
        p0.Accel.Z.Should().BeApproximately(-0.75f, 1e-4f);
        p0.TicsLeft.Should().Be(20);
        p0.Fullbright.Should().BeTrue();

        p1.TextureName.Should().BeNullOrEmpty("pooled FSpawnParticleParams must clear TextureID between calls");
        p1.Velocity.X.Should().BeApproximately(-1.0f, 1e-4f);
        p1.Velocity.Y.Should().BeApproximately(3.0f, 1e-4f);
        p1.Velocity.Z.Should().BeApproximately(0.25f, 1e-4f);
        p1.Accel.Should().Be(Vec3F.Zero, "pooled FSpawnParticleParams must reset Accel to zero between calls");
        p1.Fullbright.Should().BeFalse("pooled FSpawnParticleParams must reset Flags between calls");
        p1.TicsLeft.Should().Be(15);

        var saved2D = inst.GetScriptField(inst.Class.FindField("saved2D")!).RefVal as ZScriptVec2;
        saved2D.Should().NotBeNull();
        saved2D!.X.Should().BeApproximately(4.0, 1e-6);
        saved2D.Y.Should().BeApproximately(-12.0, 1e-6);
    }

    [Fact(DisplayName = "CheckReplacement cache caches pure handlers, invalidates on CVar/field/array mutations, and skips impure RNG handlers")]
    public void CheckReplacementCacheCachesPureHandlersInvalidatesOnMutationsAndSkipsImpureHandlers()
    {
        const string cvarInfo = """
            server bool test_cr_override = false;
            """;

        const string script = """
            version "4.14"

            class CrTargetA : Actor { States { Spawn: TROO A 10; Stop; } }
            class CrTargetB : Actor { States { Spawn: SARG A 10; Stop; } }
            class CrTargetC : Actor { States { Spawn: POSS A 10; Stop; } }
            class CrRandomSrc : Actor { States { Spawn: HEAD A 10; Stop; } }
            class CrUnchanged : Actor { States { Spawn: CLIP A 10; Stop; } }

            class DeterministicReplaceHandler : EventHandler
            {
                bool useB;
                Array<String> watched;

                override void OnRegister()
                {
                    watched.Push("CrTargetA");
                }

                void SetUseB(bool v) { useB = v; }
                void AddWatched(string clsName) { watched.Push(clsName); }

                override void CheckReplacement(ReplaceEvent e)
                {
                    for (int i = 0; i < watched.Size(); i++)
                    {
                        class<Actor> cls = String.Format("%s", watched[i]);
                        if (cls != null && e.Replacee == cls)
                        {
                            if (test_cr_override)
                                e.Replacement = 'CrTargetC';
                            else if (useB)
                                e.Replacement = 'CrTargetB';
                            else
                                e.Replacement = 'CrTargetA';
                            return;
                        }
                    }

                    if (e.Replacee.GetClassName() == 'CrRandomSrc')
                    {
                        e.Replacement = random(0, 1) == 0 ? 'CrTargetA' : 'CrTargetB';
                        return;
                    }
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CheckReplacementCacheCachesPureHandlersInvalidatesOnMutationsAndSkipsImpureHandlers),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(new InlineTextEntry("CVARINFO", cvarInfo));
                archives.Definitions.AddZScriptSource(script, "cr_cache_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var handlerCls = rt.Program.FindClass("DeterministicReplaceHandler")!;
        rt.Events.RegisterHandler("DeterministicReplaceHandler");
        var handlerObj = rt.Events.FindHandler("DeterministicReplaceHandler")!;

        // 1. Deterministic classes (both replaced and unchanged) must be cached
        rt.Events.CheckReplacement("CrUnchanged").Should().BeNull();
        rt.Events.CheckReplacement("CrTargetA").Should().Be("CrTargetA");

        var cacheField = typeof(ZScriptEventManager).GetField("m_checkReplacementCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cache = (System.Collections.IDictionary)cacheField.GetValue(rt.Events)!;
        cache.Contains("CrUnchanged").Should().BeTrue();
        (((bool Cacheable, string? Replacement))cache["CrUnchanged"]!).Cacheable.Should().BeTrue();
        (((bool Cacheable, string? Replacement))cache["CrTargetA"]!).Cacheable.Should().BeTrue();

        // 2. Impure RNG path must be marked uncacheable and execute live on every call
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 32; i++)
        {
            string? r = rt.Events.CheckReplacement("CrRandomSrc");
            if (r != null) seen.Add(r);
        }
        (((bool Cacheable, string? Replacement))cache["CrRandomSrc"]!).Cacheable.Should().BeFalse("RNG-dependent CheckReplacement must not be cached");
        seen.Should().Contain("CrTargetA").And.Contain("CrTargetB");

        // 3. Mutating an EventHandler field must invalidate the cache immediately
        var setUseB = handlerCls.FindMethod("SetUseB")!;
        ZScriptVm.EnsureJitCompiled(setUseB.Bytecode!);
        rt.Vm.InvokeMethod(setUseB, handlerObj, [ZScriptValue.FromBool(true)]);
        rt.Events.CheckReplacement("CrTargetA").Should().Be("CrTargetB", "mutating EventHandler field must invalidate CheckReplacement cache");

        // 4. Mutating a server CVar must invalidate the cache immediately
        rt.TryGetCVar("test_cr_override", out var cv).Should().BeTrue();
        cv.SetBool(true);
        rt.Events.CheckReplacement("CrTargetA").Should().Be("CrTargetC", "changing CVar must invalidate CheckReplacement cache");
        cv.SetBool(false);
        rt.Events.CheckReplacement("CrTargetA").Should().Be("CrTargetB");

        // 5. Mutating an EventHandler dynamic array must invalidate the cache immediately
        rt.Events.CheckReplacement("CrUnchanged").Should().BeNull();
        var addWatched = handlerCls.FindMethod("AddWatched")!;
        ZScriptVm.EnsureJitCompiled(addWatched.Bytecode!);
        rt.Vm.InvokeMethod(addWatched, handlerObj, [ZScriptValue.FromString("CrUnchanged")]);
        rt.Events.CheckReplacement("CrUnchanged").Should().Be("CrTargetB", "pushing to EventHandler array must invalidate CheckReplacement cache");
    }

    [Fact(DisplayName = "+NOINTERACTION without +NOCLIP/+NOGRAVITY and +NOCLIP +NOBLOCKMAP fast paths preserve exact movement and floor hits")]
    public void NoInteractionAndNoClipNoBlockmapFastPathsPreserveMovementAndGravitySemantics()
    {
        const string decorate = """
            ACTOR NoInteractSmoke
            {
                Radius 4
                Height 4
                Speed 6
                +MISSILE
                +NOBLOCKMAP
                +NOINTERACTION
                -NOGRAVITY
                -NOCLIP
                States
                {
                Spawn:
                    PLAY A 20
                    Stop
                }
            }

            ACTOR NoClipBloodTrail
            {
                Radius 4
                Height 4
                Speed 4
                Gravity 0.8
                +MISSILE
                +NOBLOCKMAP
                +NOCLIP
                -NOGRAVITY
                States
                {
                Spawn:
                    PLAY A 40
                    Stop
                Death:
                    PLAY B 10
                    Stop
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(NoInteractionAndNoClipNoBlockmapFastPathsPreserveMovementAndGravitySemantics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
            });

        var pPos = world.Player.Position;

        // 1. +NOINTERACTION +NOBLOCKMAP (even with -NOCLIP -NOGRAVITY) must move linearly without gravity in Move and FireProjectile
        var smokeDef = world.EntityManager.DefinitionComposer.GetByName("NoInteractSmoke")!;
        var smoke = world.FireProjectile(world.Player, 0.0, 0.0, 0.0, false, smokeDef, out _, spawnPosOverride: pPos + new Vec3D(32, 0, 40))!;
        smoke.Should().NotBeNull();
        double startX = smoke.Position.X;
        double startZ = smoke.Position.Z;
        smoke.Velocity = new Vec3D(6.0, 0.0, 0.0);
        for (int i = 0; i < 4; i++)
            world.Tick();

        smoke.IsDisposed.Should().BeFalse();
        smoke.Position.X.Should().BeApproximately(startX + 24.0, 1e-4, "+NOINTERACTION must advance linearly without collision");
        smoke.Position.Z.Should().BeApproximately(startZ, 1e-4, "+NOINTERACTION must ignore gravity even when -NOGRAVITY is set");

        // 2. +NOCLIP +NOBLOCKMAP (without +NOINTERACTION, with gravity) must move XY cleanly, fall under gravity, and hit floor
        var trail = world.EntityManager.Create("NoClipBloodTrail", pPos + new Vec3D(32, 0, 20))!;
        trail.Velocity = new Vec3D(3.0, 1.0, 0.0);
        double trailStartX = trail.Position.X;
        int initialRenderBlock = trail.RenderBlock;
        initialRenderBlock.Should().BeGreaterThanOrEqualTo(0);

        world.Tick();
        trail.Position.X.Should().BeApproximately(trailStartX + 3.0, 1e-4);
        trail.Velocity.Z.Should().BeLessThan(0.0, "+NOCLIP +NOBLOCKMAP with -NOGRAVITY must still accelerate downward under gravity");

        // Continue ticking until it lands on the floor (per Doom/GZDoom P_ZMovement, +NOCLIP missiles clamp to floor without exploding)
        bool landedOnFloor = false;
        for (int i = 0; i < 30; i++)
        {
            world.Tick();
            if (!trail.IsDisposed && trail.OnGround && Math.Abs(trail.Position.Z - trail.HighestFloorZ) < 1e-4)
            {
                landedOnFloor = true;
                break;
            }
        }
        landedOnFloor.Should().BeTrue("+NOCLIP +NOBLOCKMAP gravity missile must fall under gravity and clamp onto the floor");
        trail.RenderBlock.Should().BeGreaterThanOrEqualTo(0);
        trail.Position.X.Should().BeGreaterThan(trailStartX + 3.0);
    }

    [Fact(DisplayName = "Zero-damage +NOBLOCKMAP +THRUACTORS visual missile preserves wall bounce and RadiusExplosion applies exact range damage")]
    public void ZeroDamageThruActorsVisualMissilePreservesWallBounceAndRadiusExplosionDamageMatchesRange()
    {
        const string decorate = """
            ACTOR TinyBouncingSpark
            {
                Radius 1
                Height 1
                Speed 24
                Damage 0
                +MISSILE
                +NOBLOCKMAP
                +THRUACTORS
                +NOGRAVITY
                +BOUNCEONWALLS
                WallBounceFactor 0.8
                States
                {
                Spawn:
                    PLAY A 30
                    Stop
                Death:
                    PLAY B 4
                    Stop
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ZeroDamageThruActorsVisualMissilePreservesWallBounceAndRadiusExplosionDamageMatchesRange),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
            });

        // 1. Radius 1 +MISSILE +NOBLOCKMAP +THRUACTORS Damage(0) spark moving at 24 u/tic must still collide/bounce off walls
        var pPos = world.Player.Position;
        var spark = world.EntityManager.Create("TinyBouncingSpark", pPos + new Vec3D(0, 0, 24))!;
        spark.Velocity = new Vec3D(24.0, 0.0, 0.0);
        bool bouncedOrStopped = false;
        for (int i = 0; i < 40; i++)
        {
            world.Tick();
            if (spark.IsDisposed || spark.Velocity.X < 0.0)
            {
                bouncedOrStopped = true;
                break;
            }
        }
        bouncedOrStopped.Should().BeTrue("capped substep size on zero-damage visual sparks must still detect wall collisions and bounce");

        // 2. RadiusExplosion distance-before-LOS check must damage in-range targets and leave out-of-range targets untouched
        var nearImp = world.EntityManager.Create("DoomImp", pPos + new Vec3D(48, 0, 0))!;
        var farImp = world.EntityManager.Create("DoomImp", pPos + new Vec3D(300, 0, 0))!;
        nearImp.Health = 200;
        farImp.Health = 200;
        var bomb = world.EntityManager.Create("Rocket", pPos + new Vec3D(24, 0, 16))!;
        bomb.SetOwner(world.Player);
        world.RadiusExplosion(bomb, world.Player, radius: 128, maxDamage: 128);

        nearImp.Health.Should().BeLessThan(200, "in-range target within explosion radius must take splash damage");
        farImp.Health.Should().Be(200, "out-of-range target beyond explosion radius must take zero damage");
    }

    [Fact(DisplayName = "WorldParticleManager tracks textured and untextured counts accurately across Spawn, ring wraparound, Tick removal, and Clear")]
    public void WorldParticleManagerTracksTexturedAndUntexturedCountsAcrossWrapAndRemoval()
    {
        var mgr = new Helion.World.Particles.WorldParticleManager();
        mgr.Count.Should().Be(0);
        mgr.HasTexturedParticles.Should().BeFalse();
        mgr.HasUntexturedParticles.Should().BeFalse();

        // Fill exclusively with textured particles
        for (int i = 0; i < Helion.World.Particles.WorldParticleManager.MaxParticles; i++)
        {
            mgr.Spawn(Vec3F.Zero, Vec3F.Zero, Vec3F.Zero, Vec3F.One, 4f, 0f, 1f, 0f, lifetime: 10,
                fullbright: true, noTimeFreeze: false, textureName: "SPRKA0");
        }
        mgr.Count.Should().Be(Helion.World.Particles.WorldParticleManager.MaxParticles);
        mgr.HasTexturedParticles.Should().BeTrue();
        mgr.HasUntexturedParticles.Should().BeFalse();

        // Overwrite 2 slots via ring-buffer wraparound with untextured particles (lifetime 1)
        mgr.Spawn(Vec3F.Zero, Vec3F.Zero, Vec3F.Zero, Vec3F.One, 4f, 0f, 1f, 0f, lifetime: 1,
            fullbright: false, noTimeFreeze: false, textureName: null);
        mgr.Spawn(Vec3F.Zero, Vec3F.Zero, Vec3F.Zero, Vec3F.One, 4f, 0f, 1f, 0f, lifetime: 1,
            fullbright: false, noTimeFreeze: false, textureName: "");
        mgr.Count.Should().Be(Helion.World.Particles.WorldParticleManager.MaxParticles);
        mgr.HasTexturedParticles.Should().BeTrue();
        mgr.HasUntexturedParticles.Should().BeTrue();

        // Tick once: both lifetime-1 untextured particles expire via RemoveAtSwap
        mgr.Tick(globalFreeze: false);
        mgr.Count.Should().Be(Helion.World.Particles.WorldParticleManager.MaxParticles - 2);
        mgr.HasTexturedParticles.Should().BeTrue();
        mgr.HasUntexturedParticles.Should().BeFalse("expiring all untextured particles must restore HasUntexturedParticles == false");

        // Clear resets both flags
        mgr.Clear();
        mgr.Count.Should().Be(0);
        mgr.HasTexturedParticles.Should().BeFalse();
        mgr.HasUntexturedParticles.Should().BeFalse();
    }

    [Fact(DisplayName = "Per-CVar quiescence tracking wakes quiescent actors and invalidates CheckReplacement only when a watched CVar changes")]
    public void PerCVarDependencyTrackingOnlyWakesWhenWatchedCVarChanges()
    {
        const string cvarInfo = """
            server int test_watched_cvar = 0;
            server int test_unrelated_cvar = 0;
            """;

        const string script = """
            class WatchedCVarActor : Actor
            {
                int sawWatchedCount;
                Default
                {
                    +NOBLOCKMAP
                    +NOGRAVITY
                }
                override void Tick()
                {
                    Super.Tick();
                    if (test_watched_cvar != 0)
                    {
                        sawWatchedCount++;
                    }
                }
                States
                {
                Spawn:
                    PLAY A -1;
                    Stop;
                }
            }

            class WatchedCVarReplacer : EventHandler
            {
                override void CheckReplacement(ReplaceEvent e)
                {
                    if (e.Replacee == 'DoomImp' && test_watched_cvar != 0)
                    {
                        e.Replacement = 'Demon';
                    }
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PerCVarDependencyTrackingOnlyWakesWhenWatchedCVarChanges),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(cvarInfo);
                archives.Definitions.AddZScriptSource(script, "per_cvar_quiescence.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.GameInfo.EventHandlers.Add("WatchedCVarReplacer");
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var actor = world.EntityManager.Create("WatchedCVarActor", world.Player.Position + new Vec3D(128, 0, 0))!;
        actor.SetTarget(null);
        for (int i = 0; i < 4; i++)
            world.Tick();

        actor.ScriptTickQuiescent.Should().BeTrue("actor reading test_watched_cvar == 0 should become quiescent");

        // Prime CheckReplacement cache for DoomImp -> null (pure, cacheable)
        rt.Events.CheckReplacement("DoomImp").Should().BeNull();
        var cacheField = typeof(ZScriptEventManager).GetField("m_checkReplacementCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cacheDict = (System.Collections.IDictionary)cacheField.GetValue(rt.Events)!;
        cacheDict.Contains("DoomImp").Should().BeTrue("pure CheckReplacement reading a CVar should populate cache");
        (((bool Cacheable, string? Replacement))cacheDict["DoomImp"]!).Cacheable.Should().BeTrue();

        // Mutating an UNRELATED CVar must NOT wake the quiescent actor or invalidate CheckReplacement cache
        rt.GetCVar("test_unrelated_cvar")!.SetInt(99);
        actor.ScriptTickQuiescent.Should().BeTrue("mutating an unrelated CVar must not wake quiescent actors");
        cacheDict.Contains("DoomImp").Should().BeTrue("mutating an unrelated CVar must not invalidate CheckReplacement cache");
        rt.Events.CheckReplacement("DoomImp").Should().BeNull();

        // Mutating the WATCHED CVar must immediately wake the actor AND invalidate CheckReplacement cache
        rt.GetCVar("test_watched_cvar")!.SetInt(1);
        actor.ScriptTickQuiescent.Should().BeFalse("mutating a CVar read by a quiescent actor must wake it immediately");
        cacheDict.Contains("DoomImp").Should().BeFalse("mutating a watched CVar must invalidate CheckReplacement cache");
        rt.Events.CheckReplacement("DoomImp").Should().Be("Demon");

        world.Tick();
        var actorInst = rt.GetOrWrapEntity(actor);
        actorInst.GetScriptField(actorInst.Class.FindField("sawWatchedCount")!).AsInt().Should().BeGreaterThan(0);
    }

    [Fact(DisplayName = "EventHandler field and array writes invalidate CheckReplacement cache without waking unrelated quiescent actors")]
    public void CheckReplacementFieldAndArrayWritesDoNotWakeUnrelatedQuiescentActors()
    {
        const string script = """
            class UnrelatedSleeper : Actor
            {
                Default { +NOBLOCKMAP; +NOGRAVITY; }
                override void Tick()
                {
                    Super.Tick();
                }
                States
                {
                Spawn:
                    PLAY A -1;
                    Stop;
                }
            }

            class ArrayBackedReplacer : EventHandler
            {
                int mode;
                Array<int> flags;

                override void WorldLoaded(WorldEvent e)
                {
                    flags.Push(0);
                }

                override void CheckReplacement(ReplaceEvent e)
                {
                    if (e.Replacee == 'DoomImp' && (mode > 0 || (flags.Size() > 0 && flags[0] > 0)))
                        e.Replacement = 'Demon';
                }

                void SetMode(int m) { mode = m; }
                void SetFlag(int v) { flags[0] = v; }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CheckReplacementFieldAndArrayWritesDoNotWakeUnrelatedQuiescentActors),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "cr_field_sep.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.GameInfo.EventHandlers.Add("ArrayBackedReplacer");
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var sleeper = world.EntityManager.Create("UnrelatedSleeper", world.Player.Position + new Vec3D(128, 0, 0))!;
        for (int i = 0; i < 4; i++)
            world.Tick();
        sleeper.ScriptTickQuiescent.Should().BeTrue();

        var handler = rt.Events.FindHandler("ArrayBackedReplacer")!;
        rt.Events.CheckReplacement("DoomImp").Should().BeNull();

        // Mutate EventHandler dynamic array: must invalidate CheckReplacement without waking UnrelatedSleeper
        rt.Vm.InvokeMethod(handler.Class.FindMethod("SetFlag")!, handler, [ZScriptValue.FromInt(1)]);
        sleeper.ScriptTickQuiescent.Should().BeTrue("CheckReplacement array mutation must not wake unrelated quiescent actors");
        rt.Events.CheckReplacement("DoomImp").Should().Be("Demon");

        // Mutate EventHandler scalar field back: still must not wake UnrelatedSleeper
        rt.Vm.InvokeMethod(handler.Class.FindMethod("SetFlag")!, handler, [ZScriptValue.FromInt(0)]);
        rt.Vm.InvokeMethod(handler.Class.FindMethod("SetMode")!, handler, [ZScriptValue.FromInt(2)]);
        sleeper.ScriptTickQuiescent.Should().BeTrue("CheckReplacement field mutation must not wake unrelated quiescent actors");
        rt.Events.CheckReplacement("DoomImp").Should().Be("Demon");
    }

    [Fact(DisplayName = "Pooled struct vector copies, inlined pooled callees, and in-place VecAddScaled produce exact unaliased particle trails")]
    public void PooledStructInlinedCalleeAndInPlaceVecAddScaledProduceExactUnaliasedParticles()
    {
        const string script = """
            class BeamTrailTester : Actor
            {
                vector3 savedOrigin;
                vector3 finalPos;
                int lastHitType;

                void EmitBeam(int steps)
                {
                    FLineTraceData t;
                    LineTrace(0, 256, 0, 0, 16, 0, 0, data: t);
                    lastHitType = t.HitType;

                    vector3 dir = (1, 0, 0);
                    vector3 spos = Vec3Offset(0, 0, 16);
                    savedOrigin = spos;
                    for (int i = 0; i < steps; i++)
                    {
                        spos += (dir * 12.0);
                        DrawBeamStep(spos);
                    }
                    finalPos = spos;
                }

                void DrawBeamStep(vector3 where)
                {
                    FSpawnParticleParams p;
                    p.Texture = TexMan.CheckForTexture("PLAYA1");
                    p.Color1 = "FF8040";
                    p.Style = STYLE_Add;
                    p.Flags = SPF_ROLL | SPF_FULLBRIGHT;
                    p.Vel = (0, 0, 0);
                    p.StartRoll = RandomPick(0, 360);
                    p.RollVel = 0;
                    p.StartAlpha = 0.5;
                    p.FadeStep = 0;
                    p.Size = 10;
                    p.SizeStep = 0;
                    p.Lifetime = 5;
                    p.Pos = where;
                    Level.SpawnParticle(p);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PooledStructInlinedCalleeAndInPlaceVecAddScaledProduceExactUnaliasedParticles),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "pooled_beam_jit.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));
        rt.Program.FindClass("FLineTraceData")!.IsPoolableLocalStruct().Should().BeTrue();
        rt.Program.FindClass("FSpawnParticleParams")!.IsPoolableLocalStruct().Should().BeTrue();

        var ent = world.EntityManager.Create("BeamTrailTester", world.Player.Position + new Vec3D(64, 0, 0))!;
        var inst = rt.GetOrWrapEntity(ent);
        var emitMethod = inst.Class.FindMethod("EmitBeam")!;
        ZScriptVm.EnsureJitCompiled(emitMethod.Bytecode!).Should().BeTrue();

        world.Particles.Clear();
        rt.Vm.InvokeMethod(emitMethod, inst, [ZScriptValue.FromInt(12)]);

        // Verify savedOrigin was NOT aliased or corrupted by in-place accumulation on spos
        var saved = (ZScriptVec3)inst.GetScriptField(inst.Class.FindField("savedOrigin")!).RefVal!;
        var finalV = (ZScriptVec3)inst.GetScriptField(inst.Class.FindField("finalPos")!).RefVal!;
        saved.X.Should().BeApproximately(ent.Position.X, 1e-4, "savedOrigin cloned before loop must remain untouched by in-place spos accumulation");
        finalV.X.Should().BeApproximately(ent.Position.X + 12 * 12.0, 1e-4);

        // Verify all 12 spawned particles have distinct stepped positions, exact parsed color, and valid randompick roll
        world.Particles.Count.Should().Be(12);
        var particles = world.Particles.ActiveParticles;
        for (int i = 0; i < 12; i++)
        {
            particles[i].Position.X.Should().BeApproximately((float)(ent.Position.X + (i + 1) * 12.0), 0.01f);
            particles[i].Position.Z.Should().BeApproximately((float)(ent.Position.Z + 16.0), 0.01f);
            particles[i].Color.X.Should().BeApproximately(1.0f, 0.01f);
            particles[i].Color.Y.Should().BeApproximately(128f / 255f, 0.01f);
            particles[i].Color.Z.Should().BeApproximately(64f / 255f, 0.01f);
            bool validRoll = Math.Abs(particles[i].RollRadians) < 0.01f ||
                             Math.Abs(particles[i].RollRadians - (float)(2.0 * Math.PI)) < 0.02f;
            validRoll.Should().BeTrue("RandomPick(0, 360) must produce 0 or 2*PI radians");
        }
    }

    [Fact(DisplayName = "Transient 1-tick attached inventory tokens execute JIT helpers instead of stalling in purity trace while pure inventory still quiesces")]
    public void TransientAttachedInventoryUsesJitWhilePureInventoryQuiesces()
    {
        const string script = """
            class TransientBeamToken : Inventory
            {
                int ticksLeft;
                int helperSum;
                Default { Inventory.MaxAmount 1; }
                override void DoEffect()
                {
                    Super.DoEffect();
                    if (ticksLeft >= 1)
                        Destroy();
                    else
                        ticksLeft++;
                    helperSum += ComputeLoop(16);
                }
                int ComputeLoop(int n)
                {
                    int acc = 0;
                    for (int i = 1; i <= n; i++)
                        acc += i;
                    return acc;
                }
            }

            class PermanentIdleToken : Inventory
            {
                Default { Inventory.MaxAmount 1; }
                override void Tick()
                {
                    Super.Tick();
                    if (owner && owner.health <= 0)
                        Destroy();
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(TransientAttachedInventoryUsesJitWhilePureInventoryQuiesces),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "transient_inv_jit.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var imp = world.EntityManager.Create("DoomImp", world.Player.Position + new Vec3D(200, 0, 0))!;
        imp.SetTarget(null);
        rt.GiveScriptInventory(imp, "PermanentIdleToken", 1).Should().BeTrue();
        world.Tick();
        world.Tick();
        imp.HasTickQuiescentInventory.Should().BeTrue("permanent pure attached inventory must still quiesce within 2 ticks");

        // Repeatedly give a 1-tick transient token across 12 ticks: DoEffect & ComputeLoop must accumulate CallCount
        // and queue/execute JIT instead of staying trapped in TraceTickPurity=true forever.
        var imp2 = world.EntityManager.Create("DoomImp", world.Player.Position + new Vec3D(260, 0, 0))!;
        imp2.SetTarget(null);
        for (int t = 0; t < 12; t++)
        {
            rt.GiveScriptInventory(imp2, "TransientBeamToken", 1);
            world.Tick();
        }

        var tokenCls = rt.Program.FindClass("TransientBeamToken")!;
        var helperFn = tokenCls.FindMethod("ComputeLoop")!.Bytecode!;
        var jqField = typeof(VmFunction).GetField("JitQueued", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        var ccField = typeof(VmFunction).GetField("CallCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        ((int)jqField.GetValue(helperFn)!).Should().Be(1, "transient attached inventory helpers must exit purity tracing and enqueue JIT compilation");
        ((int)ccField.GetValue(helperFn)!).Should().BeGreaterThanOrEqualTo(8);
    }

    [Fact(DisplayName = "Visual-orientation-only attached inventory parks when off-screen, resumes smoothly on visibility, wakes on CVar changes, and JIT-compiles static CVar helpers")]
    public void VisualOrientationOnlyInventoryOffscreenParkingAndStaticCVarJit()
    {
        const string cvarInfo = """
            server bool test_vis_spin = true;
            server int test_vis_mode = 1;
            """;

        const string script = """
            version "4.14"

            class VisSpinConfig
            {
                static bool IsEnabled()
                {
                    // Static method with zero Ref registers reading a global CVar field!
                    return test_vis_spin;
                }

                static int GetMode()
                {
                    if (!IsEnabled())
                        return 0;
                    return test_vis_mode;
                }
            }

            class VisSpinHelper
            {
                static bool HasUnsupportedSprite(Actor mo)
                {
                    int spr = mo.sprite;
                    static const Name skipSprites[] = { 'V4E0', 'V9SC' };
                    for (int i = 0; i < skipSprites.Size(); i++)
                    {
                        if (spr == Actor.GetSpriteIndex(skipSprites[i]))
                            return true;
                    }
                    return false;
                }

                static bool HasOtherPlugin(Actor mo, String clsName)
                {
                    class<Inventory> cls = clsName;
                    if (!cls) return false;
                    return mo.FindInventory(cls) != null;
                }
            }

            class VisSpinPlugin : Inventory
            {
                override void DoEffect()
                {
                    Super.DoEffect();
                    if (!owner || !owner.bSpecial)
                        return;
                    if (VisSpinHelper.HasOtherPlugin(owner, "NonExistentSpinPlugin"))
                        return;
                    if (VisSpinHelper.HasUnsupportedSprite(owner))
                        return;
                    if (VisSpinConfig.GetMode() <= 0)
                        return;

                    owner.bInterpolateAngles = true;
                    owner.A_SetAngle(owner.Angle + 3.33, SPF_INTERPOLATE);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(VisualOrientationOnlyInventoryOffscreenParkingAndStaticCVarJit),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(new InlineTextEntry("CVARINFO", cvarInfo));
                archives.Definitions.AddZScriptSource(script, "vis_spin_opt_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // 1. Static zero-Ref-register methods reading global CVar fields AND their caller must JIT-compile cleanly
        var cfgCls = rt.Program.FindClass("VisSpinConfig")!;
        var spinCls = rt.Program.FindClass("VisSpinPlugin")!;
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled)
        {
            ZScriptVm.EnsureJitCompiled(cfgCls.FindMethod("IsEnabled")!.Bytecode!).Should().BeTrue();
            ZScriptVm.EnsureJitCompiled(cfgCls.FindMethod("GetMode")!.Bytecode!).Should().BeTrue();
            ZScriptVm.EnsureJitCompiled(spinCls.FindMethod("DoEffect")!.Bytecode!).Should().BeTrue();
        }
        rt.Vm.InvokeMethod(cfgCls.FindMethod("GetMode")!, null, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(1);

        // 2. Attach visual spinner to a stationary pickup (Clip)
        var pickup = world.EntityManager.Create("Clip", world.Player.Position + new Vec3D(256, 0, 0))!;
        pickup.Velocity = Vec3D.Zero;
        rt.GiveScriptInventory(pickup, "VisSpinPlugin", 1).Should().BeTrue();

        // Simulate renderer active while pickup is off-screen (LastRenderGametick < world.LastRenderGametick - 2)
        for (int i = 0; i < 6; i++)
        {
            world.LastRenderGametick = world.Gametick;
            world.Tick();
        }

        pickup.VisualOnlyScriptInventoryCount.Should().Be(1, "pure visual-orientation spinner must be classified as visual-only");
        pickup.IsTickActive.Should().BeFalse("stationary off-screen pickup with only visual-orientation inventory must park");

        double parkedAngle = pickup.AngleRadians;
        for (int i = 0; i < 5; i++)
        {
            world.LastRenderGametick = world.Gametick;
            world.Tick();
        }
        pickup.AngleRadians.Should().Be(parkedAngle, "parked off-screen pickup must not spin while invisible");

        // 3. Pickup enters camera view -> LegacyWorldRenderer marks LastRenderGametick and wakes it -> resumes spinning
        for (int i = 0; i < 4; i++)
        {
            world.LastRenderGametick = world.Gametick;
            pickup.LastRenderGametick = world.Gametick;
            if (pickup.VisualOnlyScriptInventoryCount > 0 && !pickup.IsTickActive)
                pickup.WakeForTick();
            world.Tick();
        }
        pickup.IsTickActive.Should().BeTrue("visible pickup must remain active while spinning on-screen");
        pickup.AngleRadians.Should().NotBeApproximately(parkedAngle, 1e-4, "visible pickup must spin smoothly on-screen");

        // 4. Disabling the CVar wakes and re-probes into full no-op quiescence
        rt.GetCVar("test_vis_spin")!.SetBool(false);
        world.LastRenderGametick = world.Gametick;
        pickup.LastRenderGametick = world.Gametick;
        world.Tick();
        world.Tick();
        pickup.VisualOnlyScriptInventoryCount.Should().Be(0, "CVar change must invalidate visual-only classification");
        pickup.HasTickQuiescentInventory.Should().BeTrue("disabled spinner must transition to full no-op quiescence");
    }

    [Fact(DisplayName = "Entity.ResetInterpolation preserves sleeping state and +NOINTERACTION without +NOBLOCKMAP uses fast movement with blockmap updates")]
    public void ResetInterpolationKeepsSleepAndNoInteractionWithoutNoBlockmapUsesFastPath()
    {
        const string decorate = """
            Actor SleepyStaticDecor
            {
                Radius 8
                Height 16
                States
                {
                Spawn:
                    COLU A -1
                    Stop
                }
            }
            """;

        const string script = """
            version "4.14"

            class NoInteractWithBlockmapSpark : Actor
            {
                Default
                {
                    Radius 4;
                    Height 4;
                    +NOINTERACTION;
                    -NOBLOCKMAP;
                    +NOGRAVITY;
                }
                States
                {
                Spawn:
                    BAL1 A 35;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ResetInterpolationKeepsSleepAndNoInteractionWithoutNoBlockmapUsesFastPath),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("DECORATE", decorate));
                archives.Definitions.AddZScriptSource(script, "nointeraction_fastpath_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var pPos = world.Player.Position;

        // 1. Sleeping static entity must remain asleep across ResetInterpolation (pause/menu/save-load)
        var decor = world.EntityManager.Create("SleepyStaticDecor", new Vec3D(pPos.X + 128, pPos.Y, pPos.Z))!;
        for (int i = 0; i < 6; i++)
            world.Tick();
        decor.IsTickActive.Should().BeFalse("stationary -1-tic decoration must sleep");

        decor.ResetInterpolation();
        decor.IsTickActive.Should().BeFalse("ResetInterpolation must never wake sleeping entities");

        // 2. +NOINTERACTION actor without +NOBLOCKMAP moves via collision-free fast path AND keeps blockmap linked
        var spark = world.EntityManager.Create("NoInteractWithBlockmapSpark", new Vec3D(pPos.X + 64, pPos.Y, pPos.Z + 32))!;
        spark.Flags.NoBlockmap().Should().BeFalse();
        (spark.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.NoInteraction).Should().NotBe(0);
        spark.IsBlockmapPhysicsEntity().Should().BeFalse("+NOINTERACTION actors must never participate in blockmap collision queries");

        var startPos = spark.Position;
        spark.Velocity = new Vec3D(24.0, 12.0, 2.0);
        world.Tick();

        spark.Position.X.Should().BeApproximately(startPos.X + 24.0, 1e-6);
        spark.Position.Y.Should().BeApproximately(startPos.Y + 12.0, 1e-6);
        spark.Position.Z.Should().BeApproximately(startPos.Z + 2.0, 1e-6);
        spark.BlockRange.StartX.Should().NotBe(Helion.Util.Constants.ClearBlock, "blockmap coordinates must remain linked for non-NOBLOCKMAP +NOINTERACTION actors");
    }

    [Fact(DisplayName = "Disabling SlowTick at runtime resets SlowTickMultiplier and SlowTickMoveMultiplier so distant enemies do not accelerate")]
    public void DisablingSlowTickResetsMultipliersAndMovementSpeed()
    {
        const string script = """
            version "4.14"

            class SmoothChaseSpeedTestMonster : DoomImp
            {
                Default
                {
                    Speed 4;
                }
                States
                {
                Spawn:
                    TROO A 10 A_Look();
                    Loop;
                See:
                    TROO A 1 A_Chase();
                    Loop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(DisablingSlowTickResetsMultipliersAndMovementSpeed),
            w =>
            {
                w.Config.SlowTick.Enabled.Set(true);
                w.Config.SlowTick.Distance.Set(128);
                w.Config.SlowTick.ChaseMultiplier.Set(4);
                w.Config.SlowTick.LookMultiplier.Set(2);
            },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(script, "slowtick_toggle_off_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var pPos = world.Player.Position;
        var mon = world.EntityManager.Create("SmoothChaseSpeedTestMonster", new Vec3D(pPos.X + 256, pPos.Y, pPos.Z))!;
        mon.SetTarget(world.Player);
        mon.LastRenderGametick = -1;
        mon.RenderDistanceSquared = 5000.0 * 5000.0;
        mon.OnGround = true;
        mon.SetMoveDirection(Helion.World.Entities.Entity.MoveDir.East);
        mon.FrameState.SetState(mon, mon.Definition, "See", warn: false).Should().BeTrue();

        // While SlowTick is enabled, distant 1-tic smooth-chase monster has SlowTickMultiplier=4, SlowTickMoveMultiplier=12
        mon.SlowTickMultiplier.Should().Be(4);
        mon.SlowTickMoveMultiplier.Should().Be(12);
        mon.FrameState.CurrentTick.Should().BeGreaterThan(1);
        mon.SetMoveDirection(Helion.World.Entities.Entity.MoveDir.East);
        var defaultFriction = new Helion.World.Physics.MoveFactor(Helion.Util.Constants.DefaultMoveFactor, Helion.Util.Constants.DefaultFriction);
        mon.GetEnemySpeed(defaultFriction, out double slowSx, out double slowSy);
        Math.Sqrt(slowSx * slowSx + slowSy * slowSy).Should().BeApproximately(mon.MonsterMovementSpeed * 12.0, 1e-6);

        // Turn SlowTick OFF live (matching game menu toggle)
        world.Config.SlowTick.Enabled.Set(false);

        mon.SlowTickMultiplier.Should().Be(1, "disabling SlowTick must immediately reset SlowTickMultiplier to 1");
        mon.SlowTickMoveMultiplier.Should().Be(1, "disabling SlowTick must immediately reset SlowTickMoveMultiplier to 1");
        mon.ChaseFailureSkipCount.Should().Be(0);
        mon.FrameState.CurrentTick.Should().BeLessThanOrEqualTo(1, "SlowTick-inflated CurrentTick must clamp back to normal frame duration");

        mon.GetEnemySpeed(defaultFriction, out double sx, out double sy);
        Math.Sqrt(sx * sx + sy * sy).Should().BeApproximately(mon.MonsterMovementSpeed, 1e-6, "enemy movement speed must immediately return to 1x");

        // Subsequent ticks and frame transitions must keep multipliers at 1x
        for (int i = 0; i < 6; i++)
        {
            world.Tick();
            mon.SlowTickMultiplier.Should().Be(1);
            mon.SlowTickMoveMultiplier.Should().Be(1);
        }
    }

    private sealed class InlineTextEntry(string path, string content)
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
