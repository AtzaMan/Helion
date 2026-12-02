using System;
using System.Collections.Generic;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.World;
using Helion.World.Entities;
using Helion.ZScript.Bindings;
using Helion.ZScript.Runtime;
using Helion.ZScript.Serialization;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class WorldIntegrationAndSerializationTests
{
    private sealed class MockScreenDrawer : IZScriptScreenDrawer
    {
        public int Width => 1920;
        public int Height => 1080;
        public List<(uint Color, float Alpha, int X, int Y, int W, int H)> DimCalls { get; } = [];
        public List<(int L, int T, int R, int B, uint Color)> ClearCalls { get; } = [];
        public List<(int X0, int Y0, int X1, int Y1, double Thick, uint Color, int Alpha)> LineCalls { get; } = [];
        public List<(int X, int Y, int W, int H)> ClipRectCalls { get; } = [];
        public int ClearClipCount { get; private set; }
        public List<(string Font, double X, double Y, string Text, ZScriptDrawOptions Opts)> TextCalls { get; } = [];
        public List<(int TexIdx, double X, double Y, ZScriptDrawOptions Opts)> TextureCalls { get; } = [];
        public List<(int TexIdx, ZScriptShape2D Shape, ZScriptDrawOptions Opts)> ShapeCalls { get; } = [];

        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height) =>
            DimCalls.Add((argbColor, alpha, x, y, width, height));

        public void Clear(int left, int top, int right, int bottom, uint color) =>
            ClearCalls.Add((left, top, right, bottom, color));

        public void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255) =>
            LineCalls.Add((x0, y0, x1, y1, 1.0, color, alpha));

        public void DrawThickLine(int x0, int y0, int x1, int y1, double thickness, uint color, int alpha = 255) =>
            LineCalls.Add((x0, y0, x1, y1, thickness, color, alpha));

        public void SetClipRect(int x, int y, int width, int height) =>
            ClipRectCalls.Add((x, y, width, height));

        public void ClearClipRect() => ClearClipCount++;

        public void DrawText(string fontName, int translationColor, double x, double y, string text) =>
            TextCalls.Add((fontName, x, y, text, ZScriptDrawOptions.Default));

        public void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options) =>
            TextCalls.Add((fontName, x, y, text, options));

        public void DrawTexture(int textureIndex, double x, double y) =>
            TextureCalls.Add((textureIndex, x, y, ZScriptDrawOptions.Default));

        public void DrawTexture(int textureIndex, double x, double y, in ZScriptDrawOptions options) =>
            TextureCalls.Add((textureIndex, x, y, options));

        public void DrawShape(int textureIndex, ZScriptShape2D shape, in ZScriptDrawOptions options) =>
            ShapeCalls.Add((textureIndex, shape, options));
    }

    [Fact(DisplayName = "ZScript Actor Default/States/anonymous state actions, replaces, PostBeginPlay and Tick in live world")]
    public void ZScriptActorStatesAndReplacementInLiveWorld()
    {
        const string modScript = """
            version "4.14"

            class SuperImp : DoomImp replaces DoomImp
            {
                int tickCount;
                int bonus;
                bool initialized;
                bool reachedDone;

                Default
                {
                    Health 150;
                    Radius 22;
                    Height 60;
                    Scale 1.25;
                }

                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    initialized = true;
                }

                override void Tick()
                {
                    Super.Tick();
                    tickCount++;
                }

                States
                {
                Spawn:
                    TROO A 2
                    {
                        bonus += 7;
                        if (bonus >= 14)
                            return ResolveState("Done");
                        return null;
                    }
                    Loop;
                Done:
                    TROO B 10 { reachedDone = true; }
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ZScriptActorStatesAndReplacementInLiveWorld),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(modScript, "superimp.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        world.ZScriptRuntime.Should().NotBeNull();
        world.ZScriptRuntime!.Program.HasErrors.Should().BeFalse(
            string.Join("\n", world.ZScriptRuntime.Program.Diagnostics));

        // Verify replacement resolves DoomImp -> SuperImp
        var def = world.ArchiveCollection.EntityDefinitionComposer.GetByName("DoomImp");
        def.Should().NotBeNull();
        def!.Name.Should().Be("SuperImp");
        def.Properties.Health.Should().Be(150);
        def.Properties.Scale.Should().Be(1.25);

        // Spawn replaced actor in live world
        var spawned = world.EntityManager.Create("DoomImp", new Vec3D(0, 0, 0));
        spawned.Should().NotBeNull();
        spawned!.ScriptInstance.Should().NotBeNull();

        var inst = spawned.ScriptInstance!;
        var initField = inst.Class.FindField("initialized")!;
        inst.GetScriptField(initField).AsBool().Should().BeTrue("PostBeginPlay should execute on spawn");

        for (int i = 0; i < 8; i++)
            world.Tick();

        int ticks = inst.GetScriptField(inst.Class.FindField("tickCount")!).AsInt();
        int bonus = inst.GetScriptField(inst.Class.FindField("bonus")!).AsInt();
        bool reachedDone = inst.GetScriptField(inst.Class.FindField("reachedDone")!).AsBool();

        ticks.Should().BeGreaterThanOrEqualTo(8);
        bonus.Should().BeGreaterThanOrEqualTo(14);
        reachedDone.Should().BeTrue("anonymous state action should jump to Done via ResolveState");
    }

    [Fact(DisplayName = "EventHandler lifecycle, CVARINFO, MENUDEF, Damage/Death events, and RenderOverlay Screen drawing")]
    public void EventHandlerCVarInfoMenuDefAndOverlay()
    {
        const string cvarInfo = """
            server noarchive int zs_bonus_dmg = 5;
            server int zs_runtime_only = 3;
            user bool zs_show_hud = true;
            """;

        const string menuDef = """
            OptionValue "OnOff"
            {
                0, "Off"
                1, "On"
            }

            OptionMenu "VoxelModOptions"
            {
                Title "Voxel Settings"
                StaticText "General"
                Option "Show HUD", "zs_show_hud", "OnOff"
                Slider "Bonus Damage", "zs_bonus_dmg", 0, 20, 1
            }
            """;

        const string modScript = """
            version "4.14"

            class TelemetryHandler : EventHandler
            {
                int loadedCount;
                int tickCount;
                int spawnedCount;
                int damagedTotal;
                int diedCount;
                int destroyedCount;
                int cvarBonus;

                override void OnRegister()
                {
                    SetOrder(10);
                }

                override void WorldLoaded(WorldEvent e)
                {
                    loadedCount++;
                    let cv = CVar.FindCVar("zs_bonus_dmg");
                    if (cv != null)
                        cvarBonus = cv.GetInt();
                }

                override void WorldTick()
                {
                    tickCount++;
                }

                override void WorldThingSpawned(WorldEvent e)
                {
                    spawnedCount++;
                }

                override void WorldThingDamaged(WorldEvent e)
                {
                    damagedTotal += e.Damage;
                }

                override void WorldThingDied(WorldEvent e)
                {
                    diedCount++;
                }

                override void WorldThingDestroyed(WorldEvent e)
                {
                    destroyedCount++;
                }

                override void RenderOverlay(RenderEvent e)
                {
                    Screen.Dim(0xFF000000, 0.5, 10, 20, 200, 40);
                    Screen.DrawText("SMALLFONT", 0, 16.0, 24.0, String.Format("DMG=%d", damagedTotal));
                }
            }
            """;

        var config = WorldAllocator.CreateConfig();
        config.SetSavedCVarValue("zs_show_hud", "false");
        config.SetSavedCVarValue("zs_bonus_dmg", "8");
        config.SetSavedCVarValue("xp_storetoken", "1");
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(EventHandlerCVarInfoMenuDefAndOverlay),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(cvarInfo);
                archives.Definitions.MenuDef.Parse(menuDef);
                archives.GameInfo.EventHandlers.Add("TelemetryHandler");
                archives.Definitions.AddZScriptSource(modScript, "telemetry.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            },
            config: config);

        // Verify MENUDEF parsed cleanly
        world.ArchiveCollection.Definitions.MenuDef.OptionMenus.Should().ContainKey("VoxelModOptions");
        var optMenu = world.ArchiveCollection.Definitions.MenuDef.OptionMenus["VoxelModOptions"];
        optMenu.Title.Should().Be("Voxel Settings");
        optMenu.Items.Should().HaveCount(3);
        optMenu.Items[1].Kind.Should().Be(MenuDefItemKind.Option);
        optMenu.Items[2].Kind.Should().Be(MenuDefItemKind.Slider);
        optMenu.Items[2].Max.Should().Be(20);

        // Verify EventHandler ran WorldLoaded and read CVARINFO
        var rt = world.ZScriptRuntime!;
        rt.GetCVar("zs_show_hud")!.BoolValue.Should().BeFalse("saved user CVars should override CVARINFO defaults");
        rt.GetCVar("xp_storetoken")!.StringValue.Should().Be("1");
        rt.GetCVar("zs_show_hud")!.SetBool(true);
        config.TryGetSavedCVarValue("zs_show_hud", out string savedHudValue).Should().BeTrue();
        savedHudValue.Should().Be("true");

        rt.GetCVar("zs_bonus_dmg")!.SetInt(9);
        rt.GetCVar("zs_bonus_dmg")!.IntValue.Should().Be(9);
        config.TryGetSavedCVarValue("zs_bonus_dmg", out string savedBonusValue).Should().BeTrue();
        savedBonusValue.Should().Be("9", "CVars exposed as mod menu settings should persist regardless of scope");
        rt.GetCVar("zs_runtime_only")!.SetInt(7);
        config.TryGetSavedCVarValue("zs_runtime_only", out _).Should().BeFalse("unexposed server CVars should not be persisted");

        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));
        var handler = rt.Events.FindHandler("TelemetryHandler");
        handler.Should().NotBeNull();
        handler!.GetScriptField(handler.Class.FindField("loadedCount")!).AsInt().Should().Be(1);
        handler.GetScriptField(handler.Class.FindField("cvarBonus")!).AsInt().Should().Be(8);
        handler.GetScriptField(handler.Class.FindField("Order")!).AsInt().Should().Be(10);

        // Spawn, tick, damage, kill, destroy
        var target = world.EntityManager.Create("Zombieman", new Vec3D(64, 64, 0))!;
        world.Tick();
        world.Tick();

        world.DamageEntity(target, world.Player, 10, DamageType.AlwaysApply);
        world.DamageEntity(target, world.Player, 50, DamageType.AlwaysApply);
        world.EntityManager.Destroy(target);

        handler.GetScriptField(handler.Class.FindField("tickCount")!).AsInt().Should().Be(2);
        handler.GetScriptField(handler.Class.FindField("spawnedCount")!).AsInt().Should().BeGreaterThanOrEqualTo(1);
        handler.GetScriptField(handler.Class.FindField("damagedTotal")!).AsInt().Should().Be(60);
        handler.GetScriptField(handler.Class.FindField("diedCount")!).AsInt().Should().Be(1);
        handler.GetScriptField(handler.Class.FindField("destroyedCount")!).AsInt().Should().BeGreaterThanOrEqualTo(1);

        // RenderOverlay via mock IZScriptScreenDrawer
        var drawer = new MockScreenDrawer();
        rt.RenderOverlay(drawer, new ZScriptVec3(1, 2, 3), 90.0, 0.0, 0.0, 0.5, world.Player);

        drawer.DimCalls.Should().HaveCount(1);
        drawer.DimCalls[0].W.Should().Be(200);
        drawer.TextCalls.Should().HaveCount(1);
        drawer.TextCalls[0].Text.Should().Be("DMG=60");
    }

    [Fact(DisplayName = "Thinker, ThinkerIterator, and ZScriptSerializer binary round-trip preserve full state and entity references")]
    public void ThinkerIteratorAndSerializationRoundTrip()
    {
        const string modScript = """
            version "4.14"

            class TrackedActor : Actor
            {
                int energy;
                Vector3 homePos;

                Default
                {
                    Health 100;
                    Radius 16;
                    Height 40;
                }
            }

            class PulseThinker : Thinker
            {
                int counter;
                Array<int> history;
                Map<String, int> labels;
                Vector3 anchor;
                Actor tracked;

                override void Tick()
                {
                    counter++;
                    history.Push(counter * 10);
                }
            }

            class StateHarness : EventHandler
            {
                int foundThinkers;

                int CountThinkers()
                {
                    int n = 0;
                    let it = ThinkerIterator.Create("PulseThinker");
                    Thinker t;
                    while ((t = it.Next()) != null)
                        n++;
                    foundThinkers = n;
                    return n;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ThinkerIteratorAndSerializationRoundTrip),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("StateHarness");
                archives.Definitions.AddZScriptSource(modScript, "serialization.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // Create actor with custom ZScript fields + extended 3D orientation/scale/render flags
        var actor = world.EntityManager.Create("TrackedActor", new Vec3D(32, 48, 0))!;
        actor.PitchRadians = 0.25;
        actor.RollRadians = -0.15;
        actor.Scale = new Vec2D(1.5, 2.0);
        actor.RenderFlags = (int)(ZScriptRenderFlags.InterpolateAngles | ZScriptRenderFlags.ForceXyBillboard);

        var actorObj = rt.GetOrWrapEntity(actor);
        actorObj.SetScriptField(actorObj.Class.FindField("energy")!, ZScriptValue.FromInt(777));
        actorObj.SetScriptField(actorObj.Class.FindField("homePos")!, ZScriptValue.FromRef(new ZScriptVec3(10, 20, 30)));

        // Create custom Thinker referencing the actor, with Array, Map, and Vector3
        var thinkerCls = rt.Program.FindClass("PulseThinker")!;
        var thinker = (ZScriptThinker)thinkerCls.CreateInstance(rt.Thinkers.AllocateObjectId());
        thinker.SetScriptField(thinkerCls.FindField("anchor")!, ZScriptValue.FromRef(new ZScriptVec3(5, 6, 7)));
        thinker.SetScriptField(thinkerCls.FindField("tracked")!, ZScriptValue.FromRef(actorObj));
        var labels = (ZScriptMap)thinker.GetScriptField(thinkerCls.FindField("labels")!).RefVal!;
        labels.Insert(ZScriptValue.FromString("wave"), ZScriptValue.FromInt(3));
        rt.Thinkers.Register(thinker);

        // Tick 4 times -> counter == 4, history == [10, 20, 30, 40]
        for (int i = 0; i < 4; i++)
            world.Tick();

        // Verify ThinkerIterator finds our PulseThinker
        var harness = rt.Events.FindHandler("StateHarness")!;
        var countRes = rt.Vm.InvokeMethod(harness.Class.FindMethod("CountThinkers")!, harness, ReadOnlySpan<ZScriptValue>.Empty);
        countRes.AsInt().Should().Be(1);

        // Verify WorldModel / EntityModel capture ZScriptState and extended EntityModel fields
        var worldModel = world.ToWorldModel();
        worldModel.ZScriptState.Should().NotBeNull();
        worldModel.ZScriptState!.Length.Should().BeGreaterThan(8);

        var actorModel = actor.ToEntityModel(new Helion.Models.EntityModel());
        actorModel.PitchRadians.Should().BeApproximately(0.25, 1e-6);
        actorModel.RollRadians.Should().BeApproximately(-0.15, 1e-6);
        actorModel.ScaleX.Should().BeApproximately(1.5, 1e-6);
        actorModel.ScaleY.Should().BeApproximately(2.0, 1e-6);
        actorModel.RenderFlags.Should().Be((int)(ZScriptRenderFlags.InterpolateAngles | ZScriptRenderFlags.ForceXyBillboard));

        // Serialize and deserialize into a fresh runtime against the same entities
        byte[] saved = ZScriptSerializer.Save(rt);
        saved.Length.Should().BeGreaterThan(8);

        // Wipe ScriptInstance on entity to prove Load genuinely restores it from binary data
        actor.ScriptInstance = null;
        var restoredRt = new ZScriptWorldRuntime(world, rt.Program);
        ZScriptSerializer.Load(restoredRt, saved);

        // Verify restored Entity custom fields
        actor.ScriptInstance.Should().NotBeNull();
        actor.ScriptInstance!.GetScriptField(actor.ScriptInstance.Class.FindField("energy")!).AsInt().Should().Be(777);
        var restoredHome = (ZScriptVec3)actor.ScriptInstance.GetScriptField(actor.ScriptInstance.Class.FindField("homePos")!).RefVal!;
        restoredHome.X.Should().Be(10);
        restoredHome.Y.Should().Be(20);
        restoredHome.Z.Should().Be(30);

        // Verify restored Thinker + Array + Map + Vector3 + Entity reference
        restoredRt.Thinkers.Thinkers.Should().ContainSingle(t => t.Class.Name == "PulseThinker");
        var rtThinker = restoredRt.Thinkers.Thinkers[0];
        rtThinker.GetScriptField(thinkerCls.FindField("counter")!).AsInt().Should().Be(4);
        var rtHistory = (ZScriptArray)rtThinker.GetScriptField(thinkerCls.FindField("history")!).RefVal!;
        rtHistory.Size.Should().Be(4);
        rtHistory.Get(3).AsInt().Should().Be(40);

        var rtLabels = (ZScriptMap)rtThinker.GetScriptField(thinkerCls.FindField("labels")!).RefVal!;
        rtLabels.Get(ZScriptValue.FromString("wave")).AsInt().Should().Be(3);

        var rtAnchor = (ZScriptVec3)rtThinker.GetScriptField(thinkerCls.FindField("anchor")!).RefVal!;
        rtAnchor.X.Should().Be(5);
        rtAnchor.Y.Should().Be(6);
        rtAnchor.Z.Should().Be(7);

        var rtTracked = rtThinker.GetScriptField(thinkerCls.FindField("tracked")!).RefVal as ZScriptObject;
        rtTracked.Should().NotBeNull();
        rtTracked!.NativeHost.Should().BeSameAs(actor);
    }

    [Fact(DisplayName = "Wave 6: EntityBridge states/Goto Super, Inventory Destroy/Amount safety, Tick/Super.Tick, Action arg marshaling, EventHandler & Actor/Inventory/StatusBar hooks")]
    public void Wave6EntityBridgeInventoryAndHooksWork()
    {
        const string zscript = """
            version "4.14"

            class Wave6BaseActor : Actor
            {
                States
                {
                Spawn:
                    TROO A 4;
                    Loop;
                Pain:
                    TROO H 2;
                    Goto Spawn;
                BaseSpecial:
                    TROO B 5;
                    Stop;
                }
            }

            class Wave6DerivedActor : Wave6BaseActor
            {
                int tickCount;
                int dmgMobjCalls;
                int dieCalls;
                int usedCalls;
                bool allowRaise;
                bool allowCollide;

                Default
                {
                    Health 100;
                    Radius 20;
                    Height 56;
                    +SHOOTABLE;
                    +SOLID;
                }

                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    allowRaise = false;
                    allowCollide = false;
                    A_SetMass(555);
                    A_SetFriction(0.5);
                }

                override void Tick()
                {
                    Super.Tick();
                    tickCount++;
                }

                override int DamageMobj(Actor inflictor, Actor source, int damage, Name mod, int flags, double angle)
                {
                    dmgMobjCalls++;
                    return Super.DamageMobj(inflictor, source, damage, mod, flags, angle);
                }

                override void Die(Actor source, Actor inflictor, int dmgflags, Name MeansOfDeath)
                {
                    dieCalls++;
                    Super.Die(source, inflictor, dmgflags, MeansOfDeath);
                }

                override bool CanCollideWith(Actor other, bool passive)
                {
                    return allowCollide;
                }

                override bool Used(Actor user)
                {
                    usedCalls++;
                    return true;
                }

                override bool CanRaise()
                {
                    return allowRaise;
                }

                States
                {
                Spawn:
                    TROO A random(2, 5) Offset(4, 8) Light("Glow");
                    #### # 3;
                    Goto Super::BaseSpecial;
                Redirected:
                    Goto Super::BaseSpecial;
                Pain:
                    Stop;
                Death:
                    TROO I 4;
                    TROO J -1;
                    Stop;
                Raise:
                    TROO J 2;
                    Goto Spawn;
                }
            }

            class NoSuperTickActor : Actor
            {
                int stateHits;

                States
                {
                Spawn:
                    TROO A 1 { stateHits++; }
                    Loop;
                }

                override void Tick()
                {
                    // Intentionally omit Super.Tick() -> state machine must NOT advance!
                }
            }

            class SelfDestructBuff : Inventory
            {
                static int detachCount;
                int ticks;

                Default
                {
                    Inventory.MaxAmount 5;
                }

                override void DoEffect()
                {
                    ticks++;
                    if (ticks >= 2)
                        Destroy(); // Must destroy ONLY this inventory item, NEVER the owner!
                }

                override void DetachFromOwner()
                {
                    detachCount++;
                }
            }

            class StackableToken : Inventory
            {
                static int useCount;

                Default
                {
                    Inventory.MaxAmount 10;
                }

                override String PickupMessage()
                {
                    return "Picked up Wave6 token!";
                }

                override bool Use(bool pickup)
                {
                    useCount++;
                    return true;
                }
            }

            class DamageShield : Inventory
            {
                override void ModifyDamage(int damage, Name damageType, out int newdamage, bool passive, Actor inflictor, Actor source, int flags)
                {
                    if (passive)
                        newdamage = damage / 2;
                }

                override void AbsorbDamage(int damage, Name damageType, out int newdamage, Actor inflictor, Actor source)
                {
                    newdamage = max(0, damage - 3);
                }
            }

            class ReplaceeDummy : Actor {}
            class ReplacementDummy : Actor { Default { Health 321; } }

            class Wave6StatusBar : BaseStatusBar
            {
                int sbTicks;

                override void Tick()
                {
                    sbTicks++;
                }
            }

            class Wave6Handler : EventHandler
            {
                int newGameCount;
                int loadedCount;
                int unloadedCount;
                int unregisterCount;
                int revivedCount;
                int playerDiedCount;
                int playerRespawnedCount;
                ui int consoleProcCount;
                int lastDmgAmount;
                String lastDmgType;

                override void NewGame() { newGameCount++; }
                override void WorldLoaded(WorldEvent e) { loadedCount++; }
                override void WorldUnloaded(WorldEvent e) { unloadedCount++; }
                override void OnUnregister() { unregisterCount++; }
                override void WorldThingRevived(WorldEvent e) { revivedCount++; }
                override void PlayerDied(PlayerEvent e) { playerDiedCount++; }
                override void PlayerRespawned(PlayerEvent e) { playerRespawnedCount++; }
                override void ConsoleProcess(ConsoleEvent e) { consoleProcCount++; }

                override void WorldThingDamaged(WorldEvent e)
                {
                    lastDmgAmount = e.Damage;
                    lastDmgType = e.DamageType;
                }

                override void CheckReplacement(ReplaceEvent e)
                {
                    if (e.Replacee == "ReplaceeDummy")
                    {
                        e.Replacement = "ReplacementDummy";
                        e.IsFinal = true;
                    }
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(Wave6EntityBridgeInventoryAndHooksWork),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("Wave6Handler");
                archives.GameInfo.StatusBarClass = "Wave6StatusBar";
                archives.Definitions.AddZScriptSource(zscript, "wave6.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var handler = rt.Events.FindHandler("Wave6Handler")!;
        handler.GetScriptField(handler.Class.FindField("newGameCount")!).AsInt().Should().Be(1);
        handler.GetScriptField(handler.Class.FindField("loadedCount")!).AsInt().Should().Be(1);

        // 1. EntityBridge: Goto Super::BaseSpecial, Redirected label, Pain: Stop, random ticks, Offset, Light, KeepSprite/KeepFrame
        var derivedDef = world.EntityManager.DefinitionComposer.GetByName("Wave6DerivedActor")!;
        derivedDef.PainState.Should().BeNull("Pain: Stop; removes inherited Pain state");
        var baseDef = world.EntityManager.DefinitionComposer.GetByName("Wave6BaseActor")!;
        int baseSpecialIdx = baseDef.States.Labels["BaseSpecial"];
        derivedDef.States.Labels["Redirected"].Should().Be(baseSpecialIdx);

        int spawnIdx = derivedDef.SpawnState!.Value;
        var spawnFrame = WorldStatic.Frames[spawnIdx];
        spawnFrame.RandomTicksMin.Should().Be(2);
        spawnFrame.RandomTicksMax.Should().Be(5);
        spawnFrame.Properties.Offset.X.Should().Be(4);
        spawnFrame.Properties.Offset.Y.Should().Be(8);
        spawnFrame.Properties.Light.Should().Be("Glow");

        var nextFrame = WorldStatic.Frames[spawnFrame.NextFrameIndex];
        nextFrame.KeepSprite.Should().BeTrue();
        nextFrame.KeepFrame.Should().BeTrue();
        nextFrame.NextFrameIndex.Should().Be(baseSpecialIdx);

        // 2. CheckReplacement wired in EntityManager.Create
        var spawnedRep = world.EntityManager.Create("ReplaceeDummy", new Vec3D(64, 64, 0))!;
        spawnedRep.Definition.Name.Should().Be("ReplacementDummy");
        spawnedRep.Health.Should().Be(321);

        // 3. Action arg marshaling (A_SetMass(555), A_SetFriction(0.5)) + Actor.Tick / Super.Tick ordering
        var derived = world.EntityManager.Create("Wave6DerivedActor", new Vec3D(128, 128, 0))!;
        derived.EffectiveMass.Should().Be(555);
        derived.ScriptFrictionOverride.Should().BeApproximately(0.5, 1e-6);

        var noSuper = world.EntityManager.Create("NoSuperTickActor", new Vec3D(192, 128, 0))!;

        // 4. Attached Inventory: self.Destroy() destroys ONLY item (not owner), real Amount/MaxAmount stacking & Use
        rt.GiveScriptInventory(derived, "SelfDestructBuff", 1).Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(derived, "SelfDestructBuff").Should().Be(1);

        rt.GiveScriptInventory(derived, "StackableToken", 4).Should().BeTrue();
        rt.GiveScriptInventory(derived, "StackableToken", 3).Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(derived, "StackableToken").Should().Be(7);
        rt.TakeScriptInventory(derived, "StackableToken", 2).Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(derived, "StackableToken").Should().Be(5);
        rt.UseScriptInventory(derived, "StackableToken").Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(derived, "StackableToken").Should().Be(4);
        rt.GetScriptPickupMessage(derived, world.EntityManager.DefinitionComposer.GetByName("StackableToken")!).Should().Be("Picked up Wave6 token!");

        // Tick 3 times: SelfDestructBuff destroys itself at tick 2 WITHOUT destroying `derived`; StatusBar ticks 3 times; NoSuperTickActor doesn't advance states
        for (int i = 0; i < 3; i++)
            world.Tick();

        derived.IsDisposed.Should().BeFalse("SelfDestructBuff.Destroy() must NEVER destroy its owner entity");
        ZScriptWorldRuntime.CountScriptInventory(derived, "SelfDestructBuff").Should().Be(0);
        rt.Vm.GetStaticField(rt.Program.FindClass("SelfDestructBuff")!.FindField("detachCount")!).AsInt().Should().Be(1);
        rt.StatusBarObject!.GetScriptField(rt.StatusBarObject.Class.FindField("sbTicks")!).AsInt().Should().Be(3);
        noSuper.ScriptInstance!.GetScriptField(noSuper.ScriptInstance.Class.FindField("stateHits")!).AsInt().Should().Be(0);

        // 5. ModifyDamage (out newdamage: /2) + AbsorbDamage (-3) + DamageMobj + WorldEvent.DamageType + Die
        rt.GiveScriptInventory(derived, "DamageShield", 1).Should().BeTrue();
        int hpBefore = derived.Health;
        // Incoming 20 -> ModifyDamage halves to 10 -> AbsorbDamage reduces by 3 -> 7 damage dealt!
        world.DamageEntity(derived, world.Player, 20, Helion.World.DamageType.Normal, customDamageType: "Fire").Should().BeTrue();
        derived.Health.Should().Be(hpBefore - 7);
        derived.ScriptInstance!.GetScriptField(derived.ScriptInstance.Class.FindField("dmgMobjCalls")!).AsInt().Should().Be(1);
        handler.GetScriptField(handler.Class.FindField("lastDmgAmount")!).AsInt().Should().Be(7);
        handler.GetScriptField(handler.Class.FindField("lastDmgType")!).AsString().Should().Be("Fire");

        // 6. CanCollideWith, Used, Die, CanRaise, WorldThingRevived, ConsoleProcess
        rt.InvokeCanCollideWith(derived, world.Player).Should().BeFalse();
        rt.InvokeUsed(derived, world.Player).Should().BeTrue();
        derived.ScriptInstance.GetScriptField(derived.ScriptInstance.Class.FindField("usedCalls")!).AsInt().Should().Be(1);

        // Kill actor -> Die override runs -> CanRaise returns false -> SetRaiseState fires WorldThingRevived
        world.DamageEntity(derived, world.Player, 1000, Helion.World.DamageType.Normal).Should().BeTrue();
        derived.IsDead().Should().BeTrue();
        derived.ScriptInstance.GetScriptField(derived.ScriptInstance.Class.FindField("dieCalls")!).AsInt().Should().Be(1);
        rt.InvokeCanRaise(derived).Should().BeFalse();
        derived.SetRaiseState();
        handler.GetScriptField(handler.Class.FindField("revivedCount")!).AsInt().Should().Be(1);

        // ConsoleProcess via `event foo`
        rt.ExecuteConsoleCommand("event test_ui");
        handler.GetScriptField(handler.Class.FindField("consoleProcCount")!).AsInt().Should().Be(1);

        // Entity.Dispose detaches remaining inventory cleanly (StackableToken + DamageShield)
        world.EntityManager.Destroy(derived);
        derived.IsDisposed.Should().BeTrue();

        // World.Dispose fires WorldUnloaded + OnUnregister
        world.Dispose();
        handler.GetScriptField(handler.Class.FindField("unloadedCount")!).AsInt().Should().Be(1);
        handler.GetScriptField(handler.Class.FindField("unregisterCount")!).AsInt().Should().Be(1);
    }

    [Fact(DisplayName = "Wave 7: A_SpawnItemEx multi-return, GetDefaultByType, Level/Geometry, Iterators/LineTracer, Events, Screen & BaseStatusBar")]
    public void Wave7NativeApiGeometryTracingEventsAndUiWork()
    {
        const string zscript = """
            version "4.14"

            class Wave7Spawned : Actor
            {
                Default { Health 77; Radius 14; Height 28; +NOGRAVITY; -SOLID; }
            }

            class Wave7Spawner : Actor
            {
                Actor lastChild;
                bool spawnOk;
                int impDefHp;
                int childDefHp;
                int hitLineIdx;
                int hitSecIdx;
                int tracedHitType;
                int blockLineCount;

                void RunApiChecks()
                {
                    // A_SpawnItemEx multi-return + SXF_ABSOLUTEPOSITION (unrotated offset from caller) + SXF_ISMASTER
                    angle = 90; // Facing north; SXF_ABSOLUTEPOSITION must NOT rotate (48, 24, 45)
                    let [ok, mo] = A_SpawnItemEx("Wave7Spawned", 48, 24, 45, 0, 0, 0, 0, SXF_ABSOLUTEPOSITION | SXF_ISMASTER);
                    spawnOk = ok;
                    lastChild = mo;

                    // GetDefaultByType on both vanilla DoomImp and ZScript actor
                    let impDef = GetDefaultByType("DoomImp");
                    if (impDef != null) impDefHp = impDef.health;
                    let childDef = GetDefaultByType("Wave7Spawned");
                    if (childDef != null) childDefHp = childDef.health;

                    // FSpawnParticleParams via level.SpawnParticle + A_SpawnParticleEx
                    FSpawnParticleParams pp;
                    pp.color1 = 0xFFFF8800;
                    pp.lifetime = 20;
                    pp.size = 4.0;
                    pp.startalpha = 1.0;
                    pp.pos = pos;
                    level.SpawnParticle(pp);
                    A_SpawnParticleEx(0xFF00FF00, TexMan.CheckForTexture("STBAR", 0), 0, SPF_FULLBRIGHT, 15, 3.0);

                    // LineTrace populates HitLine & HitSector
                    FLineTraceData td;
                    LineTrace(0, 4096, 0, TRF_THRUACTORS, 16, 0, 0, td);
                    hitLineIdx = td.HitLine != null ? td.HitLine.Index() : -1;
                    hitSecIdx = td.HitSector != null ? td.HitSector.Index() : -1;

                    // LineTracer
                    let tr = new("LineTracer");
                    tr.Trace(pos + (0, 0, 16), cursector, (1, 0, 0), 4096, 0);
                    tracedHitType = tr.Results.HitType;

                    // BlockLinesIterator
                    let bli = BlockLinesIterator.Create(self, 2048);
                    while (bli.Next())
                    {
                        if (bli.CurLine != null)
                            blockLineCount++;
                    }
                }
            }

            class StatThinker : Thinker
            {
                int tagVal;
            }

            class Wave7StatusBar : BaseStatusBar
            {
                String formatted;
                int hpRead;

                override void Draw(int state, double TicFrac)
                {
                    BeginHUD(0.8, false, 640, 400);
                    formatted = FormatNumber(42, 4, 0, 0, "HP:");
                    if (CPlayer != null) hpRead = CPlayer.health;
                    DrawString(smallfont, formatted, (10, 20), DI_SCREEN_LEFT_TOP, Font.CR_GOLD, 0.9);
                    Fill(0xFF112233, 5, 5, 40, 10, DI_SCREEN_LEFT_TOP);
                }
            }

            class Wave7Handler : EventHandler
            {
                int netCount;
                int argSum;
                int secCount;
                int lineCount;
                int sideCount;
                int vertCount;
                bool p0InGame;
                int sbBlocks;
                int statStaticFound;
                int statUserFound;
                int statAllFound;
                int cvarDefInt;
                int cvarAfterReset;

                override void NetworkProcess(ConsoleEvent e)
                {
                    netCount++;
                    argSum = e.Args[0] + e.Args[1] + e.Args[2];
                }

                override void RenderOverlay(RenderEvent e)
                {
                    Screen.SetClipRect(10, 20, 300, 200);
                    Screen.Clear(0, 0, 50, 50, 0xFF334455);
                    Screen.DrawLine(1, 2, 30, 40, 0xFFFF0000, 200);
                    Screen.DrawThickLine(5, 5, 50, 5, 4.0, 0xFF00FF00, 180);
                    Screen.DrawText(smallfont, Font.CR_WHITE, 12, 14, "Wave7UI",
                        DTA_VirtualWidth, 640, DTA_VirtualHeight, 400, DTA_DestWidth, 120, DTA_FlipX, true, DTA_Color, 0xFFAABBCC);
                    let sh = new("Shape2D");
                    sh.PushVertex((0, 0));
                    sh.PushVertex((10, 0));
                    sh.PushVertex((10, 10));
                    sh.PushTriangle(0, 1, 2);
                    let xf = new("Shape2DTransform");
                    xf.Scale((2, 2));
                    xf.Translate((10, 20));
                    sh.SetTransform(xf);
                    Screen.DrawShape(TexMan.CheckForTexture("STBAR", 0), false, sh, DTA_VirtualWidth, 640, DTA_VirtualHeight, 400);
                    Screen.ClearClipRect();
                }

                void RunWorldChecks()
                {
                    secCount = level.Sectors.Size();
                    lineCount = level.Lines.Size();
                    sideCount = level.Sides.Size();
                    vertCount = level.Vertices.Size();
                    p0InGame = playeringame[0];
                    sbBlocks = screenblocks;

                    // SendNetworkEvent with 3 args + SetEnabled suppression
                    EventHandler.SendNetworkEvent("w7_ping", 10, 20, 30);
                    SetEnabled(false);
                    EventHandler.SendNetworkEvent("w7_ignored", 1, 2, 3);
                    SetEnabled(true);

                    // ThinkerIterator statnum filtering + skip destroyed
                    let t1 = new("StatThinker");
                    t1.ChangeStatNum(STAT_STATIC);
                    let t2 = new("StatThinker");
                    t2.ChangeStatNum(STAT_USER);
                    let t3 = new("StatThinker");
                    t3.ChangeStatNum(STAT_STATIC);
                    t3.Destroy();

                    let itS = ThinkerIterator.Create("StatThinker", STAT_STATIC);
                    while (itS.Next() != null) statStaticFound++;
                    let itU = ThinkerIterator.Create("StatThinker", STAT_USER);
                    while (itU.Next() != null) statUserFound++;
                    let itA = ThinkerIterator.Create("StatThinker");
                    while (itA.Next() != null) statAllFound++;

                    // CVar defaults & ResetToDefault
                    let cv = CVar.FindCVar("screenblocks");
                    if (cv != null)
                    {
                        cvarDefInt = cv.GetDefaultInt();
                        cv.SetInt(5);
                        cv.ResetToDefault();
                        cvarAfterReset = cv.GetInt();
                    }
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(Wave7NativeApiGeometryTracingEventsAndUiWork),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("Wave7Handler");
                archives.GameInfo.StatusBarClass = "Wave7StatusBar";
                archives.Definitions.AddZScriptSource(zscript, "wave7.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var spawnerPos = world.Player.Position;
        var spawner = world.EntityManager.Create("Wave7Spawner", spawnerPos)!;
        var spObj = rt.GetOrWrapEntity(spawner);
        rt.Vm.InvokeMethod(spObj.Class.FindMethod("RunApiChecks")!, spObj, ReadOnlySpan<ZScriptValue>.Empty);

        // 1. A_SpawnItemEx multi-return + SXF_ABSOLUTEPOSITION unrotated offset + SXF_ISMASTER
        spObj.GetScriptField(spObj.Class.FindField("spawnOk")!).AsBool().Should().BeTrue();
        var childObj = spObj.GetScriptField(spObj.Class.FindField("lastChild")!).RefVal as ZScriptObject;
        childObj.Should().NotBeNull();
        var childEnt = (Entity)childObj!.NativeHost!;
        childEnt.Position.X.Should().BeApproximately(spawnerPos.X + 48.0, 1e-3, "SXF_ABSOLUTEPOSITION offsets unrotated from caller");
        childEnt.Position.Y.Should().BeApproximately(spawnerPos.Y + 24.0, 1e-3, "SXF_ABSOLUTEPOSITION offsets unrotated from caller");
        childEnt.Position.Z.Should().BeApproximately(spawnerPos.Z + 45.0, 1e-3);
        spawner.Master().Should().Be(childEnt, "SXF_ISMASTER sets caller's master to spawned actor");

        // 2. GetDefaultByType (vanilla DoomImp + ZScript actor)
        spObj.GetScriptField(spObj.Class.FindField("impDefHp")!).AsInt().Should().Be(60);
        spObj.GetScriptField(spObj.Class.FindField("childDefHp")!).AsInt().Should().Be(77);

        // 3. Particles spawned via level.SpawnParticle & A_SpawnParticleEx
        world.Particles.Count.Should().BeGreaterThanOrEqualTo(2);

        // 4. LineTrace, LineTracer & BlockLinesIterator
        spObj.GetScriptField(spObj.Class.FindField("hitLineIdx")!).AsInt().Should().BeGreaterThanOrEqualTo(0);
        spObj.GetScriptField(spObj.Class.FindField("hitSecIdx")!).AsInt().Should().BeGreaterThanOrEqualTo(0);
        spObj.GetScriptField(spObj.Class.FindField("tracedHitType")!).AsInt().Should().BeGreaterThan(0);
        spObj.GetScriptField(spObj.Class.FindField("blockLineCount")!).AsInt().Should().BeGreaterThan(0);

        // 5. Level geometry arrays, SendNetworkEvent + Args, SetEnabled, ThinkerIterator statnum, CVar ResetToDefault
        var handler = rt.Events.FindHandler("Wave7Handler")!;
        rt.Vm.InvokeMethod(handler.Class.FindMethod("RunWorldChecks")!, handler, ReadOnlySpan<ZScriptValue>.Empty);

        handler.GetScriptField(handler.Class.FindField("secCount")!).AsInt().Should().Be(world.Sectors.Count);
        handler.GetScriptField(handler.Class.FindField("lineCount")!).AsInt().Should().Be(world.Lines.Count);
        handler.GetScriptField(handler.Class.FindField("sideCount")!).AsInt().Should().Be(world.Sides.Count);
        handler.GetScriptField(handler.Class.FindField("vertCount")!).AsInt().Should().BeGreaterThan(0);
        handler.GetScriptField(handler.Class.FindField("p0InGame")!).AsBool().Should().BeTrue();
        handler.GetScriptField(handler.Class.FindField("sbBlocks")!).AsInt().Should().Be(11);
        handler.GetScriptField(handler.Class.FindField("netCount")!).AsInt().Should().Be(1, "second event must be suppressed while SetEnabled(false)");
        handler.GetScriptField(handler.Class.FindField("argSum")!).AsInt().Should().Be(60);
        handler.GetScriptField(handler.Class.FindField("statStaticFound")!).AsInt().Should().Be(1, "destroyed thinker skipped & STAT_USER excluded");
        handler.GetScriptField(handler.Class.FindField("statUserFound")!).AsInt().Should().Be(1);
        handler.GetScriptField(handler.Class.FindField("statAllFound")!).AsInt().Should().Be(2);
        handler.GetScriptField(handler.Class.FindField("cvarDefInt")!).AsInt().Should().Be(11);
        handler.GetScriptField(handler.Class.FindField("cvarAfterReset")!).AsInt().Should().Be(11);

        // 6. Screen drawing API (Clear, DrawLine, DrawThickLine, SetClipRect/ClearClipRect, DTA_*, Shape2DTransform) + BaseStatusBar
        var drawer = new MockScreenDrawer();
        rt.RenderOverlay(drawer, new ZScriptVec3(0, 0, 0), 0, 0, 0, 0.5, world.Player);

        drawer.ClearCalls.Should().ContainSingle(c => c.R == 50 && c.B == 50 && c.Color == 0xFF334455u);
        drawer.LineCalls.Should().HaveCount(2);
        drawer.LineCalls[1].Thick.Should().Be(4.0);
        drawer.ClipRectCalls.Should().ContainSingle(c => c.X == 10 && c.Y == 20 && c.W == 300 && c.H == 200);
        drawer.ClearClipCount.Should().Be(1);
        drawer.TextCalls.Should().Contain(t => t.Text == "Wave7UI" && t.Opts.FlipX && t.Opts.DestWidth == 120 && t.Opts.HasColor && t.Opts.Color == 0xFFAABBCCu);
        drawer.TextCalls.Should().Contain(t => t.Text == "HP:0042");
        drawer.ShapeCalls.Should().ContainSingle(s => s.Shape.Transform != null);
        drawer.DimCalls.Should().NotBeEmpty("BaseStatusBar.Fill emits Dim call");
        rt.StatusBarObject!.GetScriptField(rt.StatusBarObject.Class.FindField("formatted")!).AsString().Should().Be("HP:0042");
        rt.StatusBarObject.GetScriptField(rt.StatusBarObject.Class.FindField("hpRead")!).AsInt().Should().Be(world.Player.Health);
    }

    [Fact(DisplayName = "Wave 7: Serialization v3 preserves cyclic object graphs, Names, TextureIds, Sector/Line refs, GlobalFreeze, StatusBar, static fields & v2 compat")]
    public void Wave7SerializationV3CyclicGraphNamesRefsAndV2Compat()
    {
        const string zscript = """
            version "4.14"

            class GraphNode : Object
            {
                String label;
                GraphNode next;
                Name tag;
            }

            class PersistToken : Inventory
            {
                int charges;
                Default { Inventory.MaxAmount 25; }
            }

            class PersistStatusBar : BaseStatusBar
            {
                int customCounter;
            }

            class PersistHandler : EventHandler
            {
                static int sharedCounter;
                GraphNode head;
                Name savedName;
                TextureId savedTex;
                Sector savedSec;
                Line savedLine;

                void SetupState()
                {
                    sharedCounter = 9001;
                    let a = new("GraphNode");
                    let b = new("GraphNode");
                    a.label = "Alpha";
                    a.tag = 'FireTag';
                    b.label = "Beta";
                    b.tag = 'IceTag';
                    a.next = b;
                    b.next = a; // cycle!
                    head = a;
                    savedName = 'SpecialDamage';
                    savedTex = TexMan.CheckForTexture("STBAR", 0);
                    if (level.Sectors.Size() > 0) savedSec = level.Sectors[0];
                    if (level.Lines.Size() > 0) savedLine = level.Lines[0];
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(Wave7SerializationV3CyclicGraphNamesRefsAndV2Compat),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("PersistHandler");
                archives.GameInfo.StatusBarClass = "PersistStatusBar";
                archives.Definitions.AddZScriptSource(zscript, "wave7_ser.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt1 = world.ZScriptRuntime!;
        rt1.Program.HasErrors.Should().BeFalse(string.Join("\n", rt1.Program.Diagnostics));

        var h1 = rt1.Events.FindHandler("PersistHandler")!;
        rt1.Vm.InvokeMethod(h1.Class.FindMethod("SetupState")!, h1, ReadOnlySpan<ZScriptValue>.Empty);

        rt1.GlobalFreeze = true;
        rt1.StatusBarObject!.SetScriptField(rt1.StatusBarObject.Class.FindField("customCounter")!, ZScriptValue.FromInt(777));
        rt1.GiveScriptInventory(world.Player, "PersistToken", 9).Should().BeTrue();
        var tok1 = rt1.FindScriptInventory(world.Player, "PersistToken")!;
        tok1.SetScriptField(tok1.Class.FindField("charges")!, ZScriptValue.FromInt(42));

        byte[] savedV3 = ZScriptSerializer.Save(rt1);
        savedV3.Should().NotBeEmpty();

        // Wipe player's live script inventory and load into a brand-new ZScriptWorldRuntime
        world.Player.ScriptInventory?.Clear();
        var rt2 = new ZScriptWorldRuntime(world, rt1.Program);
        ZScriptSerializer.Load(rt2, savedV3);

        // Verify GlobalFreeze, custom StatusBar, static fields
        rt2.GlobalFreeze.Should().BeTrue();
        rt2.StatusBarObject!.GetScriptField(rt2.StatusBarObject.Class.FindField("customCounter")!).AsInt().Should().Be(777);
        var sharedField = rt2.Program.FindClass("PersistHandler")!.FindField("sharedCounter")!;
        rt2.Vm.GetStaticField(sharedField).AsInt().Should().Be(9001);

        // Verify cyclic plain ZScriptObject graph, Name fields, TextureId, Sector & Line native refs
        var h2 = rt2.Events.FindHandler("PersistHandler")!;
        var nodeA = h2.GetScriptField(h2.Class.FindField("head")!).RefVal as ZScriptObject;
        nodeA.Should().NotBeNull();
        nodeA!.GetScriptField(nodeA.Class.FindField("label")!).AsString().Should().Be("Alpha");
        rt2.Program.Names.GetString(nodeA.GetScriptField(nodeA.Class.FindField("tag")!).AsInt()).Should().Be("FireTag");
        var nodeB = nodeA.GetScriptField(nodeA.Class.FindField("next")!).RefVal as ZScriptObject;
        nodeB.Should().NotBeNull();
        nodeB!.GetScriptField(nodeB.Class.FindField("label")!).AsString().Should().Be("Beta");
        nodeB.GetScriptField(nodeB.Class.FindField("next")!).RefVal.Should().BeSameAs(nodeA, "cyclic object reference identity must survive v3 round-trip");

        int savedNameId = h2.GetScriptField(h2.Class.FindField("savedName")!).AsInt();
        rt2.Program.Names.GetString(savedNameId).Should().Be("SpecialDamage");

        var savedTexObj = h2.GetScriptField(h2.Class.FindField("savedTex")!).RefVal as ZScriptObject;
        savedTexObj.Should().NotBeNull();
        int texIdx = savedTexObj!.NativeHost is int ti ? ti : 0;
        rt2.TryGetTextureInfo(texIdx, out string restoredTexName, out _, out _).Should().BeTrue();
        restoredTexName.Should().BeEquivalentTo("STBAR");

        var savedSecObj = h2.GetScriptField(h2.Class.FindField("savedSec")!).RefVal as ZScriptObject;
        savedSecObj?.NativeHost.Should().BeSameAs(world.Sectors[0]);
        var savedLineObj = h2.GetScriptField(h2.Class.FindField("savedLine")!).RefVal as ZScriptObject;
        savedLineObj?.NativeHost.Should().BeSameAs(world.Lines[0]);

        // Verify attached inventory Amount, MaxAmount, custom field, and safe Destroy() (does NOT destroy owner!)
        ZScriptWorldRuntime.CountScriptInventory(world.Player, "PersistToken").Should().Be(9);
        var tok2 = rt2.FindScriptInventory(world.Player, "PersistToken")!;
        tok2.NativeHost.Should().BeOfType<ZScriptAttachedInventory>();
        ((ZScriptAttachedInventory)tok2.NativeHost!).MaxAmount.Should().Be(25);
        tok2.GetScriptField(tok2.Class.FindField("charges")!).AsInt().Should().Be(42);
        rt2.Vm.InvokeMethod(tok2.Class.FindMethod("Destroy")!, tok2, ReadOnlySpan<ZScriptValue>.Empty);
        world.Player.IsDisposed.Should().BeFalse("destroying restored attached inventory must never destroy its owner");
        ZScriptWorldRuntime.CountScriptInventory(world.Player, "PersistToken").Should().Be(0);

        // Verify v2 backward-compatible load wraps restored attached inventory in ZScriptAttachedInventory
        byte[] syntheticV2;
        using (var ms = new System.IO.MemoryStream())
        using (var bw = new System.IO.BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x54535A48u); // Magic "HZST"
            bw.Write((ushort)2);   // FormatVersion 2
            bw.Write(0);           // thinkers
            bw.Write(0);           // handlers
            bw.Write(0);           // entities
            bw.Write(1);           // 1 attached ScriptInventory item (v2 layout without Amount/MaxAmount)
            bw.Write(world.Player.Id);
            bw.Write(55);
            bw.Write("PersistToken");
            bw.Write(1);           // 1 field
            bw.Write("charges");
            bw.Write((byte)1);     // Tag.Int
            bw.Write(123L);
            bw.Write(0);           // weapons
            bw.Flush();
            syntheticV2 = ms.ToArray();
        }

        world.Player.ScriptInventory?.Clear();
        var rtV2 = new ZScriptWorldRuntime(world, rt1.Program);
        ZScriptSerializer.Load(rtV2, syntheticV2);
        var v2Item = rtV2.FindScriptInventory(world.Player, "PersistToken")!;
        v2Item.Should().NotBeNull();
        v2Item.NativeHost.Should().BeOfType<ZScriptAttachedInventory>("v2 load must wrap attached inventory in ZScriptAttachedInventory");
        v2Item.GetScriptField(v2Item.Class.FindField("charges")!).AsInt().Should().Be(123);
    }

    [Fact(DisplayName = "General-purpose MENUDEF custom ZScript widgets, SBARINFO resolution, and FONTDEFS glyph mapping")]
    public void GeneralPurposeMenuDefSBarInfoAndFontDefsWorkForArbitraryMods()
    {
        const string menuDefText = """
            OptionMenu "MyArbitraryModMenu"
            {
                Title "Arbitrary Mod Settings"
                MyCustomOption "Enable Effect", "Toggles the custom effect", "mymod_enable", "OnOff"
                MyCustomSlider "Effect Strength", "Controls intensity", "mymod_strength", 0.0, 10.0, 0.5
                MyCustomScaleSlider "Zoom Scale", "mymod_zoom", 0, 5, 1, "Off"
                MyCustomControl "Trigger Ability", "Press to activate", "mymod_trigger"
                MyCustomColorPicker "Beam Color", "Select color", "mymod_color"
                MyCustomSubmenu "Advanced", "Open advanced menu", "MyAdvancedMenu"
                MyCustomCommand "Reset All", "mymod_reset"
            }
            """;

        var menuDef = new MenuDefDefinition();
        menuDef.Parse(menuDefText);
        menuDef.OptionMenus.Should().ContainKey("MyArbitraryModMenu");
        var items = menuDef.OptionMenus["MyArbitraryModMenu"].Items;
        items.Should().HaveCount(7);

        items[0].Kind.Should().Be(MenuDefItemKind.Option);
        items[0].CommandOrCVar.Should().Be("mymod_enable");
        items[0].OptionValuesName.Should().Be("OnOff");
        items[0].Tooltip.Should().Be("Toggles the custom effect");

        items[1].Kind.Should().Be(MenuDefItemKind.Slider);
        items[1].CommandOrCVar.Should().Be("mymod_strength");
        items[1].Min.Should().Be(0.0);
        items[1].Max.Should().Be(10.0);
        items[1].Step.Should().Be(0.5);
        items[1].Tooltip.Should().Be("Controls intensity");

        items[2].Kind.Should().Be(MenuDefItemKind.Slider);
        items[2].CommandOrCVar.Should().Be("mymod_zoom");
        items[2].ZeroLabel.Should().Be("Off");

        items[3].Kind.Should().Be(MenuDefItemKind.Control);
        items[3].CommandOrCVar.Should().Be("mymod_trigger");
        items[3].Tooltip.Should().Be("Press to activate");

        items[4].Kind.Should().Be(MenuDefItemKind.ColorPicker);
        items[4].CommandOrCVar.Should().Be("mymod_color");
        items[4].Tooltip.Should().Be("Select color");

        items[5].Kind.Should().Be(MenuDefItemKind.Submenu);
        items[5].CommandOrCVar.Should().Be("MyAdvancedMenu");
        items[5].Tooltip.Should().Be("Open advanced menu");

        items[6].Kind.Should().Be(MenuDefItemKind.Command);
        items[6].CommandOrCVar.Should().Be("mymod_reset");

        const string sbarInfoText = """
            resolution 800, 600;
            statusbar fullscreen
            {
                drawimage "STBAR", 0, 0, none, 800, 600, forcescale;
            }
            """;

        var sbar = new SBarInfoDefinition();
        sbar.Parse(sbarInfoText);
        sbar.ResolutionWidth.Should().Be(800);
        sbar.ResolutionHeight.Should().Be(600);
        sbar.HasFullscreen.Should().BeTrue();
    }

    [Fact(DisplayName = "General-purpose ZScript DynamicLight menu CVar refresh and Actor reference field tracking")]
    public void GeneralPurposeDynamicLightLiveCVarRefreshAndActorRefTracking()
    {
        const string zscript = """
            version "4.14"

            class GenericModTorch : SpotLight
            {
                Actor holder;
                int activateCount;

                void SyncFromCVar()
                {
                    let c = CVar.FindCVar("generic_torch_intensity");
                    if (c != null)
                        args[3] = c.GetInt();
                }

                override void Activate(Actor activator)
                {
                    activateCount++;
                    SyncFromCVar();
                    Super.Activate(activator);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(GeneralPurposeDynamicLightLiveCVarRefreshAndActorRefTracking),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.MenuDef.Parse("""
                    OptionMenu "GenericTorchMenu"
                    {
                        Slider "Torch Intensity", "generic_torch_intensity", 32, 512, 16
                    }
                    """);
                archives.Definitions.CVarInfo.Parse("user int generic_torch_intensity = 128;");
                archives.Definitions.AddZScriptSource(zscript, "generic_torch.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        try
        {
            var torchDef = world.EntityManager.DefinitionComposer.GetByName("GenericModTorch")!;
            torchDef.IsSpotlight.Should().BeTrue();
            torchDef.IsDynamicLight.Should().BeTrue();
            torchDef.ScriptActorRefFields.Should().NotBeNull();
            torchDef.ScriptActorRefFields!.Should().Contain(f => f.Name.Equals("holder", StringComparison.OrdinalIgnoreCase));

            var torchEnt = world.EntityManager.Create(torchDef, world.Player.Position, 0, 0, 0, default);
            world.EntityManager.DynamicLights.Should().Contain(torchEnt);
            var torchObj = rt.GetOrWrapEntity(torchEnt);
            torchObj.SetScriptField(torchObj.Class.FindField("holder")!, ZScriptValue.FromRef(rt.GetOrWrapEntity(world.Player)));

            // Activate initially at default 128
            rt.ActivateEntity(torchEnt, world.Player);
            torchEnt.Args.Arg3.Should().Be(128);
            torchObj.GetScriptField(torchObj.Class.FindField("activateCount")!).AsInt().Should().Be(1);

            // Changing the arbitrary menu CVar must re-invoke GenericModTorch.Activate(null) automatically
            var cvar = rt.GetCVar("generic_torch_intensity")!;
            cvar.SetInt(384);
            torchEnt.Args.Arg3.Should().Be(384);
            torchObj.GetScriptField(torchObj.Class.FindField("activateCount")!).AsInt().Should().Be(2);
        }
        finally
        {
            world.ArchiveCollection.Definitions.MenuDef.OptionMenus.Remove("GenericTorchMenu");
            world.ArchiveCollection.Definitions.CVarInfo.Entries.Remove("generic_torch_intensity");
        }
    }

    [Fact(DisplayName = "General-purpose MAPINFO GameInfo.PlayerClasses spawns ZScript PlayerPawn without replaces")]
    public void GeneralPurposeMapInfoPlayerClassSpawnsZScriptPlayerPawn()
    {
        const string zscript = """
            version "4.14"

            class CustomHeroToken : Inventory
            {
                Default { Inventory.MaxAmount 10; }
            }

            class CustomZScriptHero : DoomPlayer
            {
                Default
                {
                    Player.ViewHeight 48;
                    Player.StartItem "CustomHeroToken", 3;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(GeneralPurposeMapInfoPlayerClassSpawnsZScriptPlayerPawn),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.PlayerClasses.Clear();
                archives.GameInfo.PlayerClasses.Add("CustomZScriptHero");
                archives.Definitions.AddZScriptSource(zscript, "generic_hero.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        try
        {
            // Verify EntityManager.CreatePlayer spawned world.Player directly from MAPINFO GameInfo.PlayerClasses
            // without requiring `replaces DoomPlayer`
            world.Player.Definition.Name.Should().Be("CustomZScriptHero");
            world.Player.Definition.Properties.Player.ViewHeight.Should().Be(48);
            world.Player.Inventory.Amount("CustomHeroToken").Should().Be(3);
        }
        finally
        {
            world.GameInfo.PlayerClasses.Clear();
        }
    }
}
