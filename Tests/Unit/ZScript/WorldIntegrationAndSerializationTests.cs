using System;
using System.Collections.Generic;
using System.Linq;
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
            server noarchive int zs_runtime_only = 3;
            server int zs_server_archived = 1;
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
        config.TryGetSavedCVarValue("zs_runtime_only", out _).Should().BeFalse("unexposed noarchive server CVars should not be persisted to user config");
        rt.GetCVar("zs_server_archived")!.SetInt(4);
        config.TryGetSavedCVarValue("zs_server_archived", out string savedServerArchived).Should().BeTrue("archived server CVars should persist to user config per ZDoom CVARINFO semantics");
        savedServerArchived.Should().Be("4");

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

    [Fact(DisplayName = "Server CVars persist across save slots and map transitions without reverting menu preferences")]
    public void ServerCVarsPersistAcrossSaveSlotsAndMapTransitionsWithoutOverwritingMenuOptions()
    {
        const string cvarInfo = """
            server int zs_mode = 0;
            server noarchive int zs_jumps = 0;
            server int zs_menu_pref = 100;
            user bool zs_user_pref = false;
            """;

        const string menuDef = """
            OptionMenu "GenericCVarTestMenu"
            {
                Title "Test"
                Slider "Menu Pref", "zs_menu_pref", 0, 500, 10
            }
            """;

        const string modScript = """
            version "4.14"
            class DummyCVarMarker : Actor {}
            """;

        var config = WorldAllocator.CreateConfig();
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ServerCVarsPersistAcrossSaveSlotsAndMapTransitionsWithoutOverwritingMenuOptions),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(cvarInfo);
                archives.Definitions.MenuDef.Parse(menuDef);
                archives.Definitions.AddZScriptSource(modScript, "cvar_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            },
            config: config);

        var rt = world.ZScriptRuntime!;
        rt.GetCVar("zs_jumps")!.SetInt(1);
        rt.GetCVar("zs_menu_pref")!.SetInt(150);
        rt.GetCVar("zs_user_pref")!.SetBool(true);

        // Save Slot A with zs_mode = 0 (default), zs_jumps = 1, zs_menu_pref = 150
        byte[] slotABytes = Helion.World.Save.SaveGame.SerializeWorldModel(world.ToWorldModel());

        // Advance gameplay state and save Slot B with zs_mode = 2, zs_jumps = 3
        rt.GetCVar("zs_mode")!.SetInt(2);
        rt.GetCVar("zs_jumps")!.SetInt(3);
        config.TryGetSavedCVarValue("zs_mode", out string archivedMode).Should().BeTrue();
        archivedMode.Should().Be("2");
        config.TryGetSavedCVarValue("zs_jumps", out _).Should().BeFalse("noarchive server CVars must not be written to user config");
        world.ArchiveCollection.Definitions.CVarInfo.Entries["zs_mode"].DefaultValue.Should().Be("0", "CVARINFO DefaultValue must remain immutable");
        world.ArchiveCollection.Definitions.CVarInfo.Entries["zs_jumps"].DefaultValue.Should().Be("0", "CVARINFO DefaultValue must remain immutable");

        byte[] slotBBytes = Helion.World.Save.SaveGame.SerializeWorldModel(world.ToWorldModel());

        // User later changes menu option zs_menu_pref = 420 in config
        rt.GetCVar("zs_menu_pref")!.SetInt(420);
        config.TryGetSavedCVarValue("zs_menu_pref", out string savedPref).Should().BeTrue();
        savedPref.Should().Be("420");

        var slotAModel = System.Text.Json.JsonSerializer.Deserialize(
            slotABytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
        var slotBModel = System.Text.Json.JsonSerializer.Deserialize(
            slotBBytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

        slotAModel.ServerCVars.Should().NotBeNull();
        slotAModel.ServerCVars!["zs_mode"].Should().Be("0");
        slotAModel.ServerCVars["zs_jumps"].Should().Be("1");
        slotAModel.ServerCVars.Should().NotContainKey("zs_menu_pref", "menu preference CVars should not be overwritten by savegames");
        slotAModel.ServerCVars.Should().NotContainKey("zs_user_pref", "user CVars should not be saved in savegames");

        slotBModel.ServerCVars!["zs_mode"].Should().Be("2");
        slotBModel.ServerCVars["zs_jumps"].Should().Be("3");

        // Reload Slot A while config still has zs_mode = 2 and zs_menu_pref = 420
        var worldA = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ServerCVarsPersistAcrossSaveSlotsAndMapTransitionsWithoutOverwritingMenuOptions) + "_SlotA",
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            worldModel: slotAModel,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(cvarInfo);
                archives.Definitions.MenuDef.Parse(menuDef);
                archives.Definitions.AddZScriptSource(modScript, "cvar_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            },
            config: config);

        worldA.ZScriptRuntime!.GetCVar("zs_mode")!.IntValue.Should().Be(0, "Slot A must restore its saved server CVar value over a newer config value");
        worldA.ZScriptRuntime.GetCVar("zs_jumps")!.IntValue.Should().Be(1, "Slot A must restore its saved noarchive server CVar");
        worldA.ZScriptRuntime.GetCVar("zs_menu_pref")!.IntValue.Should().Be(420, "reloading an older save must preserve the user's current menu preference");
        worldA.ZScriptRuntime.GetCVar("zs_user_pref")!.BoolValue.Should().BeTrue();
        config.TryGetSavedCVarValue("zs_mode", out string configModeAfterLoadA).Should().BeTrue();
        configModeAfterLoadA.Should().Be("2", "loading an older save must not mutate user config until changed");

        // Reload Slot B with a completely fresh config (simulating fresh restart without config entry)
        var freshConfig = WorldAllocator.CreateConfig();
        var worldB = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ServerCVarsPersistAcrossSaveSlotsAndMapTransitionsWithoutOverwritingMenuOptions) + "_SlotB",
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            worldModel: slotBModel,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse(cvarInfo);
                archives.Definitions.MenuDef.Parse(menuDef);
                archives.Definitions.AddZScriptSource(modScript, "cvar_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            },
            config: freshConfig);

        worldB.ZScriptRuntime!.GetCVar("zs_mode")!.IntValue.Should().Be(2);
        worldB.ZScriptRuntime.GetCVar("zs_jumps")!.IntValue.Should().Be(3);
    }

    [Fact(DisplayName = "Falling zero-XY missiles collide vertically in MoveZ, honor NoExplodeFloor/Ripper, and rail puffs use center cross-section and VSpeed")]
    public void FallingMissileCollidesInMoveZ_AndRailPuffHonorsCenterHitAndVSpeed()
    {
        const string zscript = """
            version "4.14"

            class TestArmorBonus : Inventory
            {
                Default
                {
                    Radius 8;
                    Height 8;
                }
                States
                {
                Spawn:
                    BON2 A -1;
                    Stop;
                }
            }

            class TestFallingFire : Actor
            {
                Default
                {
                    Radius 4;
                    Height 20;
                    Projectile;
                    DamageType "Fire";
                    Damage 1;
                    +NOEXPLODEFLOOR;
                    +BLOODLESSIMPACT;
                }
                States
                {
                Spawn:
                    TNT1 A 2;
                    TNT1 A 0 A_LowGravity();
                    TNT1 A 40;
                    Stop;
                Death:
                    TNT1 A 1;
                    Stop;
                }
            }

            class TestFallingRipperFire : TestFallingFire
            {
                Default
                {
                    +RIPPER;
                }
            }

            class TestRailIncendiaryPuff : BulletPuff
            {
                Default
                {
                    +ALWAYSPUFF;
                    Radius 1;
                    Height 1;
                    VSpeed 0;
                }
                States
                {
                Spawn:
                    TNT1 A 1;
                    TNT1 A 1 A_SpawnItem("TestFallingFire");
                    TNT1 A 4;
                    Stop;
                }
            }

            class TestBurnTarget : Actor
            {
                Default
                {
                    Health 500;
                    Radius 24;
                    Height 64;
                    Mass 500;
                    PainChance 0;
                    PainChance "Fire", 256;
                    Monster;
                }
                States
                {
                Spawn:
                    POSS A -1;
                    Stop;
                Pain.Fire:
                    POSS G 3 A_SpawnItemEx("TestArmorBonus", 0, 0, 0, 0, 0, 0, 0, SXF_NOCHECKPOSITION);
                    POSS G 20;
                    Goto Spawn;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(FallingMissileCollidesInMoveZ_AndRailPuffHonorsCenterHitAndVSpeed),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "falling_missile.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var player = world.Player;
        var startPos = player.Position;
        player.AngleRadians = 0;
        player.PitchRadians = 0;

        // 1. Rail hitscan with +ALWAYSPUFF and VSpeed 0 must place puff at actor's center cross-section with Velocity.Z == 0,
        //    then spawned TestFallingFire must collide in MoveZ despite knockback and trigger Pain.Fire -> TestArmorBonus.
        var targetDef = world.EntityManager.DefinitionComposer.GetByExactName("TestBurnTarget")!;
        var targetPos = startPos + new Vec3D(160, 0, 0);
        var target = world.EntityManager.Create(targetDef, targetPos, 0, Math.PI, 0, default)!;
        var puffDef = world.EntityManager.DefinitionComposer.GetByExactName("TestRailIncendiaryPuff")!;

        for (int i = 0; i < 7; i++)
            world.FireHitscan(player, 0, 0, 512, 18, HitScanOptions.DrawRail | HitScanOptions.PassThroughEntities,
                customPuff: puffDef, noRandomPuffZ: true);

        Entity? actorHitPuff = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && e.Definition.Name.Equals("TestRailIncendiaryPuff", StringComparison.OrdinalIgnoreCase))
            {
                e.Velocity.Z.Should().Be(0.0, "puff declaring VSpeed 0 must not be forced to Velocity.Z = 1");
                if (Math.Abs(e.Position.X - targetPos.X) <= 1.0)
                    actorHitPuff = e;
            }
        }

        actorHitPuff.Should().NotBeNull(
            "rail attack with +ALWAYSPUFF must spawn a puff at the actor's center cross-section (matching Doom/ZDoom P_RailAttack)");

        bool sawArmorBonus = false;
        bool sawPainFire = false;
        int painFireFrame = target.Definition.States.Labels["Pain.Fire"];
        for (int t = 0; t < 25; t++)
        {
            world.Tick();
            if (target.FrameState.FrameIndex == painFireFrame)
                sawPainFire = true;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals("TestArmorBonus", StringComparison.OrdinalIgnoreCase))
                    sawArmorBonus = true;
            }
        }

        sawPainFire.Should().BeTrue("falling TestFallingFire must collide with target in MoveZ and trigger Pain.Fire");
        sawArmorBonus.Should().BeTrue("Pain.Fire state must spawn TestArmorBonus");
        world.EntityManager.Destroy(target);

        // 2. TestFallingFire over empty floor must fall onto the floor and keep burning (+NoExplodeFloor).
        var fireDef = world.EntityManager.DefinitionComposer.GetByExactName("TestFallingFire")!;
        var floorFire = world.EntityManager.Create(fireDef, startPos + new Vec3D(128, 64, 24), 0, 0, 0, default)!;
        floorFire.SetOwner(player);
        for (int t = 0; t < 25; t++)
            world.Tick();
        floorFire.IsDisposed.Should().BeFalse("+NoExplodeFloor missile landing on open floor must stay alive");
        floorFire.OnGround.Should().BeTrue("A_LowGravity must pull TestFallingFire down to the floor");
        world.EntityManager.Destroy(floorFire);

        // 3. +RIPPER falling projectile must NOT explode on the target in MoveZ.
        var target2 = world.EntityManager.Create(targetDef, targetPos, 0, Math.PI, 0, default)!;
        var ripperDef = world.EntityManager.DefinitionComposer.GetByExactName("TestFallingRipperFire")!;
        var ripperFire = world.EntityManager.Create(ripperDef, targetPos + new Vec3D(0, 0, 32), 0, 0, 0, default)!;
        ripperFire.SetOwner(player);
        for (int t = 0; t < 15; t++)
            world.Tick();
        ripperFire.IsDisposed.Should().BeFalse("+RIPPER falling missile must not detonate on actor overlap in MoveZ");
        world.EntityManager.Destroy(ripperFire);
        world.EntityManager.Destroy(target2);
    }

    [Fact(DisplayName = "Per-world CorpseQueue, NoDelay self-destruct, and TickEntities safe cursor prevent use-after-free crashes under pooled entity reuse")]
    public void CorpseQueueAndNoDelaySelfDestructDoNotCrashOnPooledEntityReuse()
    {
        const string zscript = """
            version "4.14"

            class TestCorpseGib : Actor
            {
                Default
                {
                    +CORPSE;
                    +NOINTERACTION;
                    Radius 4;
                    Height 4;
                }
                States
                {
                Spawn:
                    TNT1 A 0 NoDelay A_QueueCorpse();
                    TNT1 A 2;
                    TNT1 A 1 A_FadeOut(1.0);
                    Wait;
                }
            }

            class TestSelfDestructNoDelay : Actor
            {
                Default
                {
                    +NOINTERACTION;
                    Radius 4;
                    Height 4;
                }
                States
                {
                Spawn:
                    TNT1 A 0 NoDelay A_FadeOut(1.0);
                    Stop;
                }
            }

            class TestGibBurst : Actor
            {
                Default
                {
                    +NOINTERACTION;
                }
                States
                {
                Spawn:
                    TNT1 AAAAAAAA 0 NoDelay A_SpawnItemEx("TestCorpseGib", 0, 0, 0, 0, 0, 0, 0, SXF_NOCHECKPOSITION);
                    TNT1 A 0 A_SpawnItemEx("TestSelfDestructNoDelay", 0, 0, 0, 0, 0, 0, 0, SXF_NOCHECKPOSITION);
                    Stop;
                }
            }

            class TestTickSentinel : Actor
            {
                int tickCounter;
                Default
                {
                    +NOINTERACTION;
                }
                override void Tick()
                {
                    Super.Tick();
                    tickCounter++;
                }
                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CorpseQueueAndNoDelaySelfDestructDoNotCrashOnPooledEntityReuse),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "corpse_queue_uaf.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var pos = world.Player.Position + new Vec3D(96, 0, 16);
        var sentinelDef = world.EntityManager.DefinitionComposer.GetByExactName("TestTickSentinel")!;
        var burstDef = world.EntityManager.DefinitionComposer.GetByExactName("TestGibBurst")!;

        // Place sentinel at the tail of the entity list so any broken TickEntities cursor truncation is caught.
        var sentinel = world.EntityManager.Create(sentinelDef, pos, 0, 0, 0, default)!;
        int totalTicks = 0;

        // Spawn 25 bursts (200+ TestCorpseGib + 25 NoDelay self-destructors) across multiple DataCache pool recycling cycles
        // exceeding CorpseQueueLimit = 64 repeatedly. Previously crashed with NullReferenceException in FinishCreatingEntity / ZD_SpawnItemEx.
        for (int wave = 0; wave < 25; wave++)
        {
            world.EntityManager.Create(burstDef, pos, 0, 0, 0, default);
            for (int t = 0; t < 4; t++)
            {
                world.Tick();
                totalTicks++;
            }
        }

        sentinel.IsDisposed.Should().BeFalse();
        var sentinelObj = world.ZScriptRuntime!.GetOrWrapEntity(sentinel)!;
        sentinelObj.GetScriptField(sentinelObj.Class.FindField("tickCounter")!).AsInt().Should().Be(totalTicks,
            "destroying queued corpses during TickEntities must never truncate or double-tick remaining entities");
    }

    [Fact(DisplayName = "Overlapping AimReflect shield walls reflect rockets cleanly without same-tick MoveZ reversal or sibling trapping")]
    public void OverlappingAimReflectShieldReflectsRocketsBackWithoutTrapping()
    {
        const string zscript = """
            version "4.14"

            class TestTallShooter : Actor
            {
                Default
                {
                    Health 4000;
                    Radius 40;
                    Height 110;
                    +SOLID;
                    +SHOOTABLE;
                    +NOGRAVITY;
                }
                States
                {
                Spawn:
                    POSS A -1;
                    Stop;
                }
            }

            class TestReflectBlock : Actor
            {
                Default
                {
                    Radius 10;
                    Height 64;
                    +SHOOTABLE;
                    +NOGRAVITY;
                    +NODAMAGE;
                    +REFLECTIVE;
                    +AIMREFLECT;
                    +GHOST;
                }
                States
                {
                Spawn:
                    TNT1 A 2;
                    Stop;
                }
            }

            class TestEnemyReflector : Actor
            {
                Default
                {
                    Health 1000;
                    Radius 24;
                    Height 64;
                    +SOLID;
                    +SHOOTABLE;
                    +NOGRAVITY;
                    +REFLECTIVE;
                }
                States
                {
                Spawn:
                    POSS A -1;
                    Stop;
                }
            }

            class TestReflectRocket : Actor
            {
                Default
                {
                    Radius 11;
                    Height 8;
                    Speed 20;
                    Damage 20;
                    Projectile;
                }
                States
                {
                Spawn:
                    MISL A 1 Bright;
                    Loop;
                Death:
                    MISL B 4 Bright;
                    Stop;
                }
            }

            class TestFastReflectRocket : FastProjectile
            {
                Default
                {
                    Radius 11;
                    Height 8;
                    Speed 60;
                    Damage 20;
                    Projectile;
                }
                States
                {
                Spawn:
                    MISL A 1 Bright;
                    Loop;
                Death:
                    MISL B 4 Bright;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(OverlappingAimReflectShieldReflectsRocketsBackWithoutTrapping),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "reflective_shield.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var origin = world.Player.Position;
        var shooterDef = world.EntityManager.DefinitionComposer.GetByExactName("TestTallShooter")!;
        var blockDef = world.EntityManager.DefinitionComposer.GetByExactName("TestReflectBlock")!;
        var enemyReflDef = world.EntityManager.DefinitionComposer.GetByExactName("TestEnemyReflector")!;
        var rocketDef = world.EntityManager.DefinitionComposer.GetByExactName("TestReflectRocket")!;
        var fastRocketDef = world.EntityManager.DefinitionComposer.GetByExactName("TestFastReflectRocket")!;

        void SpawnShieldWall(Vec3D center, double angleRad)
        {
            double ca = Math.Cos(angleRad);
            double sa = Math.Sin(angleRad);
            for (int yofs = -32; yofs <= 32; yofs += 8)
            {
                Vec3D pos = new(center.X + ca * 48 + sa * yofs, center.Y + sa * 48 - ca * yofs, center.Z + 16);
                world.EntityManager.Create(blockDef, pos, 0, angleRad, 0, default);
            }
        }

        // 1. Cardinal heading: Tall shooter (CenterPoint.Z = 55) shoots rocket at Z = 32 into overlapping
        //    +REFLECTIVE +AIMREFLECT shield wall respawned every tick while advancing forward.
        var shooter = world.EntityManager.Create(shooterDef, origin + new Vec3D(240, 0, 0), 0, Math.PI, 0, default)!;
        int startHealth = shooter.Health;
        var rocket = world.EntityManager.Create(rocketDef, origin + new Vec3D(180, 0, 32), 0, Math.PI, 0, default)!;
        rocket.SetOwner(shooter);
        rocket.Velocity = new Vec3D(-20, 0, 0);

        bool reflectedOutward = false;
        for (int t = 0; t < 35; t++)
        {
            // Advance shield center slightly each tick to verify respawning overlapping blocks never re-trap the rocket.
            SpawnShieldWall(origin + new Vec3D(Math.Min(t * 2.0, 20.0), 0, 0), 0.0);
            world.Tick();
            if (!rocket.IsDisposed && rocket.Velocity.X > 10.0)
                reflectedOutward = true;
            if (shooter.Health < startHealth)
                break;
        }

        reflectedOutward.Should().BeTrue("rocket hitting AimReflect shield must reverse outward toward shooter without same-tick MoveZ reversal");
        shooter.Health.Should().BeLessThan(startHealth, "reflected rocket must escape overlapping respawning shield blocks and damage the shooter");

        // 2. Angled (35 deg staircase) shield wall + FastProjectile reflection.
        int healthBeforeFast = shooter.Health;
        double angledRad = 35.0 * Math.PI / 180.0;
        var fastRocket = world.EntityManager.Create(fastRocketDef, origin + new Vec3D(180, 0, 32), 0, Math.PI, 0, default)!;
        fastRocket.SetOwner(shooter);
        fastRocket.Velocity = new Vec3D(-60, 0, 0);

        for (int t = 0; t < 20; t++)
        {
            SpawnShieldWall(origin, angledRad);
            world.Tick();
            if (shooter.Health < healthBeforeFast)
                break;
        }

        shooter.Health.Should().BeLessThan(healthBeforeFast, "FastProjectile hitting angled overlapping AimReflect shield must reflect cleanly back to shooter");
        world.EntityManager.Destroy(shooter);

        // 3. Distinct reflective actor classes still bounce projectiles back and forth.
        var enemyReflector = world.EntityManager.Create(enemyReflDef, origin + new Vec3D(160, 0, 0), 0, Math.PI, 0, default)!;
        var pingRocket = world.EntityManager.Create(rocketDef, origin + new Vec3D(110, 0, 32), 0, Math.PI, 0, default)!;
        pingRocket.SetOwner(enemyReflector);
        pingRocket.Velocity = new Vec3D(-20, 0, 0);

        bool sawForward = false;
        bool sawReturnBounce = false;
        for (int t = 0; t < 30; t++)
        {
            SpawnShieldWall(origin, 0.0);
            world.Tick();
            if (!pingRocket.IsDisposed)
            {
                if (pingRocket.Velocity.X > 10.0)
                    sawForward = true;
                else if (sawForward && pingRocket.Velocity.X < -10.0)
                    sawReturnBounce = true;
            }
        }

        sawForward.Should().BeTrue("shield must reflect incoming rocket toward enemy reflector");
        sawReturnBounce.Should().BeTrue("distinct enemy reflective actor must still reflect the rocket back");
    }

    [Fact(DisplayName = "PROP_INSTANTWEAPONSWITCH (CF_INSTANTWEAPSWITCH) enters Ready state once without clobbering token-consuming Ready jumps")]
    public void InstantWeaponSwitch_DoesNotInvokeReadyStateTwice()
    {
        const string zscript = """
            version "4.14"

            class TestWaveToken : Inventory
            {
                Default
                {
                    Inventory.Amount 1;
                    Inventory.MaxAmount 1;
                }
            }

            class TestWaveShot : FastProjectile
            {
                Default
                {
                    Radius 10;
                    Height 8;
                    Speed 40;
                    Damage 10;
                    Projectile;
                }
                States
                {
                Spawn:
                    MISL A 4 Bright;
                    Stop;
                }
            }

            class TestInstantAbilityWeapon : Weapon
            {
                States
                {
                Select:
                    TNT1 A 1 A_Raise;
                    Wait;
                Deselect:
                    TNT1 A 1 A_Lower;
                    Wait;
                Ready:
                    TNT1 A 0 A_JumpIfInventory("TestWaveToken", 1, "ReadyUp");
                    TNT1 A 1 A_WeaponReady;
                    Loop;
                ReadyUp:
                    TNT1 A 0 A_TakeInventory("TestWaveToken", 1);
                    TNT1 A 2;
                    TNT1 A 0 A_FireProjectile("TestWaveShot", 0, false);
                    TNT1 A 1 A_WeaponReady;
                    Goto Ready;
                Fire:
                    TNT1 A 1;
                    Goto Ready;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(InstantWeaponSwitch_DoesNotInvokeReadyStateTwice),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "instant_switch.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var player = world.Player;
        world.GiveInventory(player, "TestWaveToken", 1);
        player.Inventory.CheckInventory("TestWaveToken").Should().Be(1);

        // Enable PROP_INSTANTWEAPONSWITCH (CF_INSTANTWEAPSWITCH = 1024), give weapon, and switch to it.
        player.ScriptCheatsMask |= 1024;
        var weaponDef = world.EntityManager.DefinitionComposer.GetByExactName("TestInstantAbilityWeapon")!;
        player.GiveWeapon(weaponDef, autoSwitch: false).Should().BeTrue();
        var abilityWeapon = player.Inventory.Weapons.GetWeapon("TestInstantAbilityWeapon")!;

        player.ChangeWeapon(abilityWeapon).Should().BeTrue();
        player.WeaponOffset.Y.Should().Be(Helion.Util.Constants.WeaponTop);
        player.PrevWeaponOffset.Y.Should().Be(Helion.Util.Constants.WeaponTop, "instant weapon switch must snap PrevWeaponOffset.Y to avoid rise flicker");
        player.Inventory.CheckInventory("TestWaveToken").Should().Be(0, "ReadyUp must consume the token on first entry");

        // Tick forward so ReadyUp reaches A_FireProjectile; if Ready had been called twice, the second entry
        // would have seen TestWaveToken == 0 and overwritten ReadyUp back to the normal Ready loop.
        bool spawnedShot = false;
        for (int t = 0; t < 10; t++)
        {
            world.Tick();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals("TestWaveShot", StringComparison.OrdinalIgnoreCase))
                    spawnedShot = true;
            }
        }

        spawnedShot.Should().BeTrue("PROP_INSTANTWEAPONSWITCH must not re-invoke SetReadyState() after A_Raise already entered Ready/ReadyUp");
    }

    [Fact(DisplayName = "Native ZScript inventory stubs never shadow Player.Inventory and finite TakeScriptInventory never wipes native ammo")]
    public void NativeInventoryGiveTakeAndLegacySave_DoNotCreateShadowOrWipePlayerAmmo()
    {
        const string zscript = """
            version "4.14"

            class CustomPersistToken : Inventory
            {
                int charges;
                Default
                {
                    Inventory.MaxAmount 25;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(NativeInventoryGiveTakeAndLegacySave_DoNotCreateShadowOrWipePlayerAmmo),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "native_inv_sync.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));
        var player = world.Player;

        // 1. GiveScriptInventory on built-in native inventory classes (RocketAmmo, Clip, Cell)
        // must NOT create shadow ZScriptAttachedInventory entries on Player.ScriptInventory,
        // while custom scripted Inventory subclasses still attach normally.
        world.GiveInventory(player, "Backpack", 1);
        world.GiveInventory(player, "RocketAmmo", 50);
        rt.GiveScriptInventory(player, "RocketAmmo", 2, includeNativePlayerInventory: false);
        rt.GiveScriptInventory(player, "RocketAmmo", 2, includeNativePlayerInventory: true);
        rt.GiveScriptInventory(player, "Clip", 10, includeNativePlayerInventory: false);
        rt.GiveScriptInventory(player, "Cell", 5, includeNativePlayerInventory: false);
        rt.GiveScriptInventory(player, "CustomPersistToken", 5, includeNativePlayerInventory: true).Should().BeTrue();

        player.ScriptInventory.Should().NotBeNull();
        player.ScriptInventory!.Should().NotContain(
            o => o.Class.IsNative && o.NativeHost is ZScriptAttachedInventory,
            "native built-in inventory stubs are owned by Player.Inventory and must not be shadowed in ScriptInventory");
        player.ScriptInventory!.Should().ContainSingle(o => o.Class.Name == "CustomPersistToken");

        int rocketsNow = player.Inventory.CheckInventory("RocketAmmo");
        rocketsNow.Should().BeGreaterThanOrEqualTo(50);

        // FindScriptInventory reflects real Player.Inventory amount & capacity via live ZScriptPlayerAmmoProxy
        var foundRockets = rt.FindScriptInventory(player, "RocketAmmo");
        foundRockets.Should().NotBeNull();
        foundRockets!.NativeHost.Should().BeOfType<ZScriptPlayerAmmoProxy>();
        ((ZScriptPlayerAmmoProxy)foundRockets.NativeHost!).Amount.Should().Be(rocketsNow);

        // 2. Even if a stale low-amount ScriptInventory entry exists (e.g. legacy state or desynced counter),
        // finite TakeScriptInventory must NEVER wipe Player.Inventory to 0 via RemoveScriptInventory(int.MaxValue).
        var rocketCls = rt.Program.FindClass("RocketAmmo")!;
        var staleShadow = rocketCls.CreateInstance(rt.Thinkers.AllocateObjectId(), new ZScriptAttachedInventory(player, 1, 1));
        player.ScriptInventory!.Add(staleShadow);

        // includeNativePlayerInventory: false (ACS / DECORATE path where caller already decremented Player.Inventory)
        rt.TakeScriptInventory(player, "RocketAmmo", 2, includeNativePlayerInventory: false).Should().BeTrue();
        player.Inventory.CheckInventory("RocketAmmo").Should().Be(rocketsNow,
            "TakeScriptInventory(includeNativePlayerInventory: false) must never wipe Player.Inventory when a script entry depletes");
        staleShadow.IsDestroyed.Should().BeTrue();

        // includeNativePlayerInventory: true (ZScript path): deducts only the requested amount (2), never wipes all rockets
        var staleShadow2 = rocketCls.CreateInstance(rt.Thinkers.AllocateObjectId(), new ZScriptAttachedInventory(player, 1, 1));
        player.ScriptInventory!.Add(staleShadow2);
        rt.TakeScriptInventory(player, "RocketAmmo", 2, includeNativePlayerInventory: true).Should().BeTrue();
        player.Inventory.CheckInventory("RocketAmmo").Should().Be(rocketsNow - 2,
            "TakeScriptInventory(includeNativePlayerInventory: true) must deduct only the requested amount");
        staleShadow2.IsDestroyed.Should().BeTrue();

        // 3. Legacy v3 savegame backward compatibility: loading a save that contains serialized native shadow
        // entries (RocketAmmo) alongside real scripted items (CustomPersistToken) drops the legacy shadow
        // cleanly while preserving stream alignment and restoring CustomPersistToken intact.
        byte[] legacyV3;
        using (var ms = new System.IO.MemoryStream())
        using (var bw = new System.IO.BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x54535A48u); // Magic "HZST"
            bw.Write((ushort)3);   // FormatVersion 3
            bw.Write(0);           // thinkers
            bw.Write(0);           // handlers
            bw.Write(0);           // entities
            bw.Write(2);           // 2 attached ScriptInventory items: 1 legacy native shadow + 1 real scripted token
            // Item 1: legacy native RocketAmmo shadow (amt=1, max=1)
            bw.Write(player.Id);
            bw.Write(101);
            bw.Write("RocketAmmo");
            bw.Write(1);           // amount
            bw.Write(1);           // maxAmount
            bw.Write(false);       // keepDepleted
            bw.Write(0);           // 0 custom fields
            // Item 2: real scripted CustomPersistToken (amt=5, max=25, charges=77)
            bw.Write(player.Id);
            bw.Write(102);
            bw.Write("CustomPersistToken");
            bw.Write(5);           // amount
            bw.Write(25);          // maxAmount
            bw.Write(false);       // keepDepleted
            bw.Write(1);           // 1 field
            bw.Write("charges");
            bw.Write((byte)1);     // Tag.Int
            bw.Write(77L);
            bw.Write(0);           // weapons
            bw.Write(0);           // plain objects
            bw.Write(false);       // GlobalFreeze
            bw.Write(false);       // customStatusBar
            bw.Write(0);           // static fields
            bw.Flush();
            legacyV3 = ms.ToArray();
        }

        player.ScriptInventory!.Clear();
        var rtLoaded = new ZScriptWorldRuntime(world, rt.Program);
        ZScriptSerializer.Load(rtLoaded, legacyV3);

        player.ScriptInventory!.Should().NotContain(o => o.Class.IsNative && o.NativeHost is ZScriptAttachedInventory,
            "ZScriptSerializer.Load must drop legacy native shadow entries on Players");
        var restoredTok = rtLoaded.FindScriptInventory(player, "CustomPersistToken");
        restoredTok.Should().NotBeNull();
        ((ZScriptAttachedInventory)restoredTok!.NativeHost!).Amount.Should().Be(5);
        restoredTok.GetScriptField(restoredTok.Class.FindField("charges")!).AsInt().Should().Be(77);
    }

    [Fact(DisplayName = "ZScript fast native fields, live CVar cache updates, and escape-tracked transient WorldThingSpawned wrappers preserve exact semantics")]
    public void ZScriptFastNativeFieldsCVarCacheAndTransientEventWrapperEscapeSafety()
    {
        const string cvarInfo = """
            server int perf_test_mode = 1;
            server bool perf_test_flag = true;
            server float perf_test_scale = 2.5;
            """;

        const string zscript = """
            version "4.14"

            class TestSpinPlugin : Inventory
            {
                int sawSpecial;
                int sawDropped;
                int sawMode;
                int sawFlag;
                double sawScale;
                double sawAngle;

                override void DoEffect()
                {
                    Super.DoEffect();
                    if (!Owner) return;
                    sawSpecial = Owner.bSPECIAL ? 1 : 0;
                    sawDropped = Owner.bDROPPED ? 1 : 0;
                    sawMode = perf_test_mode;
                    sawFlag = perf_test_flag ? 1 : 0;
                    sawScale = perf_test_scale;
                    sawAngle = Owner.angle;
                    Owner.A_SetAngle(Owner.angle + 15.0, 1);
                }
            }

            class TestTransientTrackerHandler : EventHandler
            {
                int inspectedCount;
                Array<Actor> captured;

                override void WorldThingSpawned(WorldEvent e)
                {
                    if (!e.Thing) return;
                    inspectedCount++;
                    // Pure read-only inspection on Clips (must NOT retain wrapper!)
                    bool isSpecial = e.Thing.bSPECIAL;
                    if (!isSpecial && e.Thing.bSHOOTABLE)
                    {
                        // Retain reference in Array<Actor> (MUST promote wrapper permanently without aliasing!)
                        captured.Push(e.Thing);
                    }
                }
            }
            """;

        const string decActors = """
            actor TestTransientReadOnlyActor
            {
                +SPECIAL
                States
                {
                Spawn:
                    BON1 A -1
                    Stop
                }
            }
            actor TestTransientEscapingActor
            {
                +SHOOTABLE
                Health 100
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ZScriptFastNativeFieldsCVarCacheAndTransientEventWrapperEscapeSafety),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("TestTransientTrackerHandler");
                archives.Definitions.CVarInfo.Parse(cvarInfo);
                archives.Definitions.Decorate.AddDecorateDefinitions(
                    new InMemoryTextEntry("dec_transient_test.txt", decActors));
                archives.Definitions.AddZScriptSource(zscript, "perf_fast_fields_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        ZScriptObject? handlerObj = null;
        for (int i = 0; i < rt.Events.Handlers.Count; i++)
        {
            if (rt.Events.Handlers[i].Class.Name == "TestTransientTrackerHandler")
            {
                handlerObj = rt.Events.Handlers[i];
                break;
            }
        }
        handlerObj.Should().NotBeNull();
        var inspectedField = handlerObj!.Class.FindField("inspectedCount")!;
        var capturedField = handlerObj.Class.FindField("captured")!;

        // 1. Spawn pure DECORATE actor (special=true, shootable=false): inspected read-only, transient wrapper released cleanly!
        var readOnlyDef = world.EntityManager.DefinitionComposer.GetByName("TestTransientReadOnlyActor")!;
        var clip1 = world.EntityManager.Create(readOnlyDef, world.Player.Position + new Vec3D(128, 0, 0), 0, 0, 0, default)!;
        clip1.ScriptInstance.Should().BeNull("read-only WorldThingSpawned inspection should release transient Actor wrapper");

        // 2. Spawn two pure DECORATE actors (shootable=true, special=false): handler stores BOTH in Array<Actor>,
        //    so escape tracking MUST promote each to its own distinct permanent ScriptInstance with zero aliasing!
        var escapingDef = world.EntityManager.DefinitionComposer.GetByName("TestTransientEscapingActor")!;
        var imp1 = world.EntityManager.Create(escapingDef, world.Player.Position + new Vec3D(192, 0, 0), 0, 0, 0, default)!;
        var imp2 = world.EntityManager.Create(escapingDef, world.Player.Position + new Vec3D(256, 0, 0), 0, 0, 0, default)!;

        imp1.ScriptInstance.Should().NotBeNull("escaped transient wrapper must be promoted permanently");
        imp2.ScriptInstance.Should().NotBeNull("second escaped transient wrapper must also be promoted permanently");
        imp1.ScriptInstance.Should().NotBeSameAs(imp2.ScriptInstance, "promoted wrappers must never alias each other");
        imp1.ScriptInstance!.ObjectId.Should().NotBe(imp2.ScriptInstance!.ObjectId);

        var capturedArr = (ZScriptArray)handlerObj.GetScriptField(capturedField).RefVal!;
        capturedArr.Size.Should().BeGreaterThanOrEqualTo(2);
        ReferenceEquals(capturedArr.Get(capturedArr.Size - 2).RefVal, imp1.ScriptInstance).Should().BeTrue();
        ReferenceEquals(capturedArr.Get(capturedArr.Size - 1).RefVal, imp2.ScriptInstance).Should().BeTrue();
        handlerObj.GetScriptField(inspectedField).AsInt().Should().BeGreaterThanOrEqualTo(3);

        // 3. Attach TestSpinPlugin to clip1 and verify fast GetNativeField paths (Owner, bSPECIAL, bDROPPED, angle, CVars)
        //    including live CVar mutation!
        clip1.Flags.SetDropped(true);
        clip1.AngleRadians = 0.0;
        rt.GiveScriptInventory(clip1, "TestSpinPlugin", 1).Should().BeTrue();
        var plugin = rt.FindScriptInventory(clip1, "TestSpinPlugin")!;
        plugin.Should().NotBeNull();

        rt.TickEntityInventory(clip1);
        plugin.GetScriptField(plugin.Class.FindField("sawSpecial")!).AsInt().Should().Be(1);
        plugin.GetScriptField(plugin.Class.FindField("sawDropped")!).AsInt().Should().Be(1);
        plugin.GetScriptField(plugin.Class.FindField("sawMode")!).AsInt().Should().Be(1);
        plugin.GetScriptField(plugin.Class.FindField("sawFlag")!).AsInt().Should().Be(1);
        plugin.GetScriptField(plugin.Class.FindField("sawScale")!).AsDouble().Should().BeApproximately(2.5, 1e-6);
        (clip1.AngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(15.0, 1e-4);

        // Mutate CVars & actor flags live and verify cached fast paths reflect updates immediately!
        rt.GetCVar("perf_test_mode")!.SetInt(7);
        rt.GetCVar("perf_test_flag")!.SetBool(false);
        rt.GetCVar("perf_test_scale")!.SetFloat(4.25);
        clip1.Flags.SetDropped(false);

        rt.TickEntityInventory(clip1);
        plugin.GetScriptField(plugin.Class.FindField("sawDropped")!).AsInt().Should().Be(0);
        plugin.GetScriptField(plugin.Class.FindField("sawMode")!).AsInt().Should().Be(7);
        plugin.GetScriptField(plugin.Class.FindField("sawFlag")!).AsInt().Should().Be(0);
        plugin.GetScriptField(plugin.Class.FindField("sawScale")!).AsDouble().Should().BeApproximately(4.25, 1e-6);
        plugin.GetScriptField(plugin.Class.FindField("sawAngle")!).AsDouble().Should().BeApproximately(15.0, 1e-4);
        (clip1.AngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(30.0, 1e-4);
    }

    [Fact(DisplayName = "SBARINFO visor overlay respects StatusBarCoverage.Face, viewHeight above status bar, and LastRenderedVisorOverlay")]
    public void SBarInfoVisorOverlayRespectsFaceCoverageAndViewHeight()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(SBarInfoVisorOverlayRespectsFaceCoverageAndViewHeight),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.CVarInfo.Parse("server int test_visor = 0;");
                archives.Definitions.SBarInfo.Parse("""
                    statusbar fullscreen, fullscreenoffsets
                    {
                        ifCVarInt test_visor, 1
                        {
                            drawimage "VISORIMG", 0, 0, none, 640, 360, forcescale;
                            drawmugshot 5, 90, 320;
                        }
                    }
                    """);
            });

        // 1. Built-in SBARDEF Face coverage detection (Detailed/Full have Face; Minimal does not)
        var sbarDef = world.ArchiveCollection.Definitions.StatusBarDefinition;
        var fullLayout = sbarDef.StatusBars.Find(s => s.Name.Equals("Full", StringComparison.OrdinalIgnoreCase));
        sbarDef.TryGetLayoutByProtectedName("Detailed", out var detailedLayout).Should().BeTrue();
        var noFaceLayout = new Helion.Resources.Definitions.StatusBar.StatusBarLayoutDef
        {
            Name = "NoFace",
            FullscreenRender = true,
            Children = []
        };
        fullLayout.Should().NotBeNull();
        detailedLayout.Should().NotBeNull();
        (Helion.Layer.Worlds.StatusBar.StatusBarRenderer.GetCoverage(fullLayout!) & Helion.Layer.Worlds.StatusBar.StatusBarCoverage.Face)
            .Should().NotBe(Helion.Layer.Worlds.StatusBar.StatusBarCoverage.None);
        (Helion.Layer.Worlds.StatusBar.StatusBarRenderer.GetCoverage(detailedLayout!) & Helion.Layer.Worlds.StatusBar.StatusBarCoverage.Face)
            .Should().NotBe(Helion.Layer.Worlds.StatusBar.StatusBarCoverage.None);
        (Helion.Layer.Worlds.StatusBar.StatusBarRenderer.GetCoverage(noFaceLayout) & Helion.Layer.Worlds.StatusBar.StatusBarCoverage.Face)
            .Should().Be(Helion.Layer.Worlds.StatusBar.StatusBarCoverage.None);

        var sbar = world.ArchiveCollection.Definitions.SBarInfo;
        var rt = world.ZScriptRuntime!;

        // 2. When test_visor = 0, RenderVisorOnly draws nothing and LastRenderedVisorOverlay is false
        var hudOff = new ZDoomHudSystemTests.CapturingHudContextProxy(world.ArchiveCollection, 1280, 720, synthesizeMissingTextures: true);
        hudOff.SetTextureOverride("VISORIMG", (1280, 720), (0, 0));
        sbar.RenderVisorOnly(hudOff, world, world.Player, hudScale: 2.0, includeMugShot: true);
        sbar.LastRenderedVisorOverlay.Should().BeFalse();
        hudOff.ImageDraws.Should().BeEmpty();

        // 3. When test_visor = 1 with includeMugShot: false and viewHeight: 604 (above classic STBAR),
        //    only the visor image is drawn, sized to 1280x604 (not behind STBAR), and LastRenderedVisorOverlay is true
        rt.SetOrCreateCVar("test_visor", Helion.Resources.Definitions.ZDoom.CVarInfoType.Int, "1");
        var hudClassic = new ZDoomHudSystemTests.CapturingHudContextProxy(world.ArchiveCollection, 1280, 720, synthesizeMissingTextures: true);
        hudClassic.SetTextureOverride("VISORIMG", (1280, 720), (0, 0));
        sbar.RenderVisorOnly(hudClassic, world, world.Player, hudScale: 2.0, includeMugShot: false, viewHeight: 604);
        sbar.LastRenderedVisorOverlay.Should().BeTrue();
        hudClassic.ImageDraws.Should().HaveCount(1, "duplicate mugshot must be suppressed when status bar already draws Face");
        hudClassic.ImageDraws[0].Image.Should().Be("VISORIMG");
        hudClassic.ImageDraws[0].Box.Min.Should().Be(new Helion.Geometry.Vectors.Vec2I(0, 0));
        hudClassic.ImageDraws[0].Box.Max.Should().Be(new Helion.Geometry.Vectors.Vec2I(1280, 604));

        // 4. When includeMugShot: true and no bottom bar (viewHeight: 720), both visor (1280x720) and mugshot render
        var hudNoFace = new ZDoomHudSystemTests.CapturingHudContextProxy(world.ArchiveCollection, 1280, 720, synthesizeMissingTextures: true);
        hudNoFace.SetTextureOverride("VISORIMG", (1280, 720), (0, 0));
        sbar.RenderVisorOnly(hudNoFace, world, world.Player, hudScale: 2.0, includeMugShot: true, viewHeight: 720);
        sbar.LastRenderedVisorOverlay.Should().BeTrue();
        hudNoFace.ImageDraws.Should().HaveCount(2);
        hudNoFace.ImageDraws[0].Box.Max.Should().Be(new Helion.Geometry.Vectors.Vec2I(1280, 720));
    }

    [Fact(DisplayName = "ZDoom A_FireBullets, A_RailAttack, and A_CustomRailgun default to 8192 range while vanilla A_FirePistol stays 2048")]
    public void ZDoomHitscanAndRailgunDefaultTo8192WhileVanillaStays2048()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_hitscan_range_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        string wadName = $"longrange_{Guid.NewGuid():N}.wad";
        string zipPath = System.IO.Path.Combine(tempDir, "longrange.zip");
        string extractedWadPath = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), wadName);
        Helion.World.Impl.SinglePlayer.SinglePlayerWorld? world = null;

        try
        {
            const string decorate = """
                actor LongBulletGun : Weapon
                {
                    Weapon.AmmoUse 0
                    Weapon.AmmoUse2 0
                    States
                    {
                    Ready:
                        PISG A 1 A_WeaponReady
                        Loop
                    Select:
                        PISG A 1 A_Raise
                        Loop
                    Deselect:
                        PISG A 1 A_Lower
                        Loop
                    Fire:
                        PISG A 4 A_FireBullets(0, 0, 1, 20, "BulletPuff", 2)
                        Goto Ready
                    AltFire:
                        PISG A 4 A_FireBullets(0, 0, 1, 20, "BulletPuff", 2, 1024)
                        Goto Ready
                    }
                }

                actor LongRailGun : Weapon
                {
                    Weapon.AmmoUse 0
                    Weapon.AmmoUse2 0
                    States
                    {
                    Ready:
                        PISG A 1 A_WeaponReady
                        Loop
                    Select:
                        PISG A 1 A_Raise
                        Loop
                    Deselect:
                        PISG A 1 A_Lower
                        Loop
                    Fire:
                        PISG A 4 A_RailAttack(25, 0, 0, "", "", 1, 0, "BulletPuff", 0, 0, 0)
                        Goto Ready
                    AltFire:
                        PISG A 4 A_RailAttack(25, 0, 0, "", "", 1, 0, "BulletPuff", 0, 0, 1024)
                        Goto Ready
                    }
                }

                actor LongMonsterRail
                {
                    Height 56
                    Radius 20
                    States
                    {
                    Spawn:
                        POSS A 1
                        POSS A 1 A_CustomRailgun(30, 0, "", "", 1, 0, 0, "BulletPuff", 0, 0, 0)
                        POSS A -1
                        Stop
                    }
                }
                """;

            WriteSingleRoomUdmfZip(zipPath, wadName, width: 6000, halfHeight: 256, decorate: decorate);

            world = WorldAllocator.LoadMap(
                zipPath,
                wadName,
                "MAP01",
                nameof(ZDoomHitscanAndRailgunDefaultTo8192WhileVanillaStays2048),
                _ => { },
                IWadType.Doom2,
                cacheWorld: false);

            var player = world.Player;
            GameActions.SetEntityPosition(world, player, new Vec2D(128, 0));
            player.AngleRadians = 0;
            player.PitchRadians = 0;

            var target = world.EntityManager.Create("Cyberdemon", new Vec3D(3200, 0, 0))!;
            target.Should().NotBeNull();

            // 1. Vanilla Pistol (A_FirePistol) stays capped at 2048 units (misses at 3072, hits at 1472).
            int hpBefore = target.Health;
            var pistolFire = player.Weapon!.Definition.States.Labels["Fire"];
            player.Weapon.FrameState.SetFrameIndex(player, pistolFire);
            for (int t = 0; t < 8; t++)
                world.Tick();
            target.Health.Should().Be(hpBefore, "vanilla A_FirePistol must stay capped at 2048 units");

            GameActions.SetEntityPosition(world, target, new Vec2D(1600, 0));
            hpBefore = target.Health;
            player.Weapon.FrameState.SetFrameIndex(player, pistolFire);
            for (int t = 0; t < 8; t++)
                world.Tick();
            target.Health.Should().BeLessThan(hpBefore, "vanilla A_FirePistol must hit within 2048 units");

            // Move target back to 3200 (3072 units away) for ZDoom 8192-range tests.
            GameActions.SetEntityPosition(world, target, new Vec2D(3200, 0));
            target.Velocity = Vec3D.Zero;
            GameActions.SetEntityPosition(world, player, new Vec2D(128, 0));
            player.AngleRadians = 0;
            player.PitchRadians = 0;

            // 2. ZDoom A_FireBullets defaults to 8192 and hits at 3072 units, while explicit range=1024 misses.
            var bulletGunDef = world.EntityManager.DefinitionComposer.GetByExactName("LongBulletGun")!;
            player.GiveWeapon(bulletGunDef, null, giveDefaultAmmo: false, autoSwitch: false);
            var bulletGun = player.Inventory.Weapons.GetWeapon("LongBulletGun")!;
            player.Weapon = bulletGun;
            player.PendingWeapon = null;

            hpBefore = target.Health;
            bulletGun.FrameState.SetFrameIndex(player, bulletGunDef.States.Labels["Fire"]);
            world.Tick();
            target.Health.Should().Be(hpBefore - 20, "A_FireBullets with default range must hit distant enemies beyond 2048 units");

            GameActions.SetEntityPosition(world, target, new Vec2D(3200, 0));
            target.Velocity = Vec3D.Zero;
            hpBefore = target.Health;
            bulletGun.FrameState.SetFrameIndex(player, bulletGunDef.States.Labels["AltFire"]);
            world.Tick();
            target.Health.Should().Be(hpBefore, "A_FireBullets must still honor explicit shorter range arguments");

            // 3. ZDoom A_RailAttack with range=0 defaults to 8192 and hits at 3072 units, while explicit range=1024 misses.
            var railGunDef = world.EntityManager.DefinitionComposer.GetByExactName("LongRailGun")!;
            player.GiveWeapon(railGunDef, null, giveDefaultAmmo: false, autoSwitch: false);
            var railGun = player.Inventory.Weapons.GetWeapon("LongRailGun")!;
            player.Weapon = railGun;
            player.PendingWeapon = null;

            GameActions.SetEntityPosition(world, target, new Vec2D(3200, 0));
            target.Velocity = Vec3D.Zero;
            hpBefore = target.Health;
            railGun.FrameState.SetFrameIndex(player, railGunDef.States.Labels["Fire"]);
            world.Tick();
            target.Health.Should().Be(hpBefore - 25, "A_RailAttack with range=0 must default to 8192 units and hit at 3072 units");

            GameActions.SetEntityPosition(world, target, new Vec2D(3200, 0));
            target.Velocity = Vec3D.Zero;
            hpBefore = target.Health;
            railGun.FrameState.SetFrameIndex(player, railGunDef.States.Labels["AltFire"]);
            world.Tick();
            target.Health.Should().Be(hpBefore, "A_RailAttack must still honor explicit shorter range arguments");

            // 4. ZDoom A_CustomRailgun with range=0 also defaults to 8192 and hits at 3072 units.
            GameActions.SetEntityPosition(world, target, new Vec2D(3200, 0));
            target.Velocity = Vec3D.Zero;
            hpBefore = target.Health;
            var railTurret = world.EntityManager.Create("LongMonsterRail", new Vec3D(128, 64, 0))!;
            railTurret.AngleRadians = railTurret.Position.Angle(target.Position);
            railTurret.SetTarget(target);
            world.Tick();
            world.Tick();
            target.Health.Should().Be(hpBefore - 30, "A_CustomRailgun with range=0 must default to 8192 units");
        }
        finally
        {
            var archives = world?.ArchiveCollection;
            world?.Dispose();
            archives?.Dispose();
            if (System.IO.File.Exists(extractedWadPath))
                System.IO.File.Delete(extractedWadPath);
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, true);
        }
    }

    private static void WriteSingleRoomUdmfZip(string zipPath, string wadEntryName, int width, int halfHeight, string decorate)
    {
        string textmap = $$"""
            namespace = "zdoom";
            vertex { x = 0.0; y = {{-halfHeight}}.0; }
            vertex { x = 0.0; y = {{halfHeight}}.0; }
            vertex { x = {{width}}.0; y = {{halfHeight}}.0; }
            vertex { x = {{width}}.0; y = {{-halfHeight}}.0; }
            sector { heightfloor = 0; heightceiling = 128; texturefloor = "FLOOR4_8"; textureceiling = "CEIL3_5"; lightlevel = 192; }
            sidedef { sector = 0; texturemiddle = "STARTAN2"; }
            sidedef { sector = 0; texturemiddle = "STARTAN2"; }
            sidedef { sector = 0; texturemiddle = "STARTAN2"; }
            sidedef { sector = 0; texturemiddle = "STARTAN2"; }
            linedef { v1 = 0; v2 = 1; sidefront = 0; blocking = true; }
            linedef { v1 = 1; v2 = 2; sidefront = 1; blocking = true; }
            linedef { v1 = 2; v2 = 3; sidefront = 2; blocking = true; }
            linedef { v1 = 3; v2 = 0; sidefront = 3; blocking = true; }
            thing { x = 128.0; y = 0.0; angle = 0; type = 1; skill1 = true; skill2 = true; skill3 = true; skill4 = true; skill5 = true; single = true; }
            """;

        byte[] textmapBytes = System.Text.Encoding.UTF8.GetBytes(textmap);
        byte[] decorateBytes = System.Text.Encoding.UTF8.GetBytes(decorate);
        using var wadStream = new System.IO.MemoryStream();
        using (var bw = new System.IO.BinaryWriter(wadStream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            int decorateOffset = 12 + textmapBytes.Length;
            int dirOffset = decorateOffset + decorateBytes.Length;
            bw.Write(System.Text.Encoding.ASCII.GetBytes("PWAD"));
            bw.Write(4);
            bw.Write(dirOffset);
            bw.Write(textmapBytes);
            bw.Write(decorateBytes);

            WriteLumpEntry(bw, 12, 0, "MAP01");
            WriteLumpEntry(bw, 12, textmapBytes.Length, "TEXTMAP");
            WriteLumpEntry(bw, decorateOffset, 0, "ENDMAP");
            WriteLumpEntry(bw, decorateOffset, decorateBytes.Length, "DECORATE");
        }

        using var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create);
        var entry = zip.CreateEntry(wadEntryName);
        using var entryStream = entry.Open();
        wadStream.Position = 0;
        wadStream.CopyTo(entryStream);

        static void WriteLumpEntry(System.IO.BinaryWriter bw, int pos, int size, string name)
        {
            bw.Write(pos);
            bw.Write(size);
            byte[] nameBytes = new byte[8];
            System.Text.Encoding.ASCII.GetBytes(name, 0, Math.Min(name.Length, 8), nameBytes, 0);
            bw.Write(nameBytes);
        }
    }

    [Fact(DisplayName = "Charging LostSoul killed synchronously during Skullfly slam finishes Death instead of resetting to Spawn/See as an invulnerable corpse")]
    public void ChargingLostSoulKilledDuringSlamFinishesDeath()
    {
        const string decorate = """
            ACTOR SlamInstantBomb
            {
                Health 1
                Radius 20
                Height 56
                +SOLID
                +SHOOTABLE
                States
                {
                Spawn:
                    BAR1 A -1
                    Stop
                Death:
                    TNT1 A 0 A_Explode(128, 128)
                    Stop
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ChargingLostSoulKilledDuringSlamFinishesDeath),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.Decorate.AddDecorateDefinitions(new InMemoryTextEntry("DECORATE", decorate));
            });

        var soulDef = world.EntityManager.DefinitionComposer.GetByName("LostSoul")!;
        var bombDef = world.EntityManager.DefinitionComposer.GetByName("SlamInstantBomb")!;
        var playerPos = world.Player.Position;
        var soul = world.EntityManager.Create(soulDef, new Vec3D(playerPos.X + 64, playerPos.Y, playerPos.Z), 0, 0, 0, default)!;
        var bomb = world.EntityManager.Create(bombDef, new Vec3D(playerPos.X + 104, playerPos.Y, playerPos.Z), 0, 0, 0, default)!;

        soul.Health = 1;
        soul.SetTarget(bomb);
        soul.Flags.SetSkullfly();
        soul.Velocity = new Vec3D(20, 0, 0);

        for (int t = 0; t < 70; t++)
            world.Tick();

        bomb.IsDead().Should().BeTrue("charging LostSoul must kill the 1 HP blocking target on slam");
        soul.IsDead().Should().BeTrue("0-tic A_Explode on blocking target's Death must kill the charging LostSoul synchronously during Entity.Hit()");
        soul.Flags.Solid().Should().BeFalse("dead LostSoul must not remain SOLID after slam death");
        soul.IsDisposed.Should().BeTrue("dead LostSoul must complete its Death state and dispose instead of returning to Spawn/See");
    }

    [Fact(DisplayName = "Post-entity interpolated angle/pitch rotation wakes TickWheel entities cleanly without PrevAngle/PrevPitch sawtooth jitter and re-parks when settled")]
    public void PostEntitySmoothRotation_WakesTickWheelAndAvoidsSawtoothJitter()
    {
        const string zscript = """
            version "4.10"
            class SmoothRotBenchThinker : Thinker
            {
                Actor targetActor;
                int ticksLeft;
                double curYaw;
                double curPitch;

                override void Tick()
                {
                    Super.Tick();
                    if (!targetActor || targetActor.bDestroyed)
                        return;

                    targetActor.bInterpolateAngles = true;
                    if (ticksLeft > 0)
                    {
                        curYaw += 9.0;
                        curPitch += 3.0;
                        ticksLeft--;
                    }
                    targetActor.A_SetAngle(curYaw, SPF_INTERPOLATE);
                    targetActor.A_SetPitch(curPitch, SPF_INTERPOLATE);
                }
            }

            class SmoothRotBenchHandler : EventHandler
            {
                override void WorldLoaded(WorldEvent e)
                {
                    let t = new("SmoothRotBenchThinker");
                    t.ChangeStatNum(Thinker.STAT_BOT + 1);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PostEntitySmoothRotation_WakesTickWheelAndAvoidsSawtoothJitter),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "smoothrotbench.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.GameInfo.EventHandlers.Add("SmoothRotBenchHandler");
            });

        // Populate enough entities so EntityCount >= TickWheelEntityThreshold (256)
        var colDef = world.EntityManager.DefinitionComposer.GetByName("ShortGreenColumn")!;
        var impDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        for (int i = 0; i < 270; i++)
            world.EntityManager.Create(colDef, new Vec3D(world.Player.Position.X + 200 + (i % 16) * 4, world.Player.Position.Y + (i / 16) * 4, world.Player.Position.Z), 0, 0, 0, default);

        var imp = world.EntityManager.Create(impDef, new Vec3D(world.Player.Position.X + 128, world.Player.Position.Y, world.Player.Position.Z), 0, 0, 0, default)!;
        // Put imp on an 8-tic frame so CanScheduleInTickWheel would park it for 7 ticks
        imp.FrameState.SetTics(10);
        imp.AngleRadians = 0;
        imp.PrevAngleRadians = 0;
        imp.PitchRadians = 0;
        imp.PrevPitchRadians = 0;

        var rt = world.ZScriptRuntime!;
        ZScriptThinker thinker = null!;
        for (int i = 0; i < rt.Thinkers.Thinkers.Count; i++)
        {
            if (rt.Thinkers.Thinkers[i].Class.Name == "SmoothRotBenchThinker")
            {
                thinker = rt.Thinkers.Thinkers[i];
                break;
            }
        }
        thinker.Should().NotBeNull();
        thinker.SetScriptField(thinker.Class.FindField("targetActor")!, ZScriptValue.FromRef(rt.GetOrWrapEntity(imp)));
        thinker.SetScriptField(thinker.Class.FindField("ticksLeft")!, ZScriptValue.FromInt(6));

        double expectedYawDeg = 0;
        double expectedPitchDeg = 0;
        for (int step = 1; step <= 6; step++)
        {
            world.Tick();
            double prevYawDeg = imp.PrevAngleRadians * ZScriptMath.RadToDeg;
            double curYawDeg = imp.AngleRadians * ZScriptMath.RadToDeg;
            double prevPitchDeg = -imp.PrevPitchRadians * ZScriptMath.RadToDeg;
            double curPitchDeg = -imp.PitchRadians * ZScriptMath.RadToDeg;

            ZScriptMath.DeltaAngle(expectedYawDeg, prevYawDeg).Should().BeApproximately(0.0, 1e-6,
                $"tick {step}: PrevAngleRadians must equal previous tick's final AngleRadians (no sawtooth snap-back)");
            ZScriptMath.DeltaAngle(expectedYawDeg + 9.0, curYawDeg).Should().BeApproximately(0.0, 1e-6,
                $"tick {step}: AngleRadians must advance +9 deg");
            prevPitchDeg.Should().BeApproximately(expectedPitchDeg, 1e-6,
                $"tick {step}: PrevPitchRadians must equal previous tick's final PitchRadians");
            curPitchDeg.Should().BeApproximately(expectedPitchDeg + 3.0, 1e-6,
                $"tick {step}: PitchRadians must advance +3 deg");

            expectedYawDeg += 9.0;
            expectedPitchDeg += 3.0;
        }

        // One settle tick: Entity.Tick() advances PrevAngle/PrevPitch to final values, and A_SetAngle/A_SetPitch
        // with unchanged angle must NOT keep waking the entity out of TickWheel.
        world.Tick();
        ZScriptMath.DeltaAngle(expectedYawDeg, imp.PrevAngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(0.0, 1e-6);
        ZScriptMath.DeltaAngle(expectedYawDeg, imp.AngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(0.0, 1e-6);
        (-imp.PrevPitchRadians * ZScriptMath.RadToDeg).Should().BeApproximately(expectedPitchDeg, 1e-6);
        (-imp.PitchRadians * ZScriptMath.RadToDeg).Should().BeApproximately(expectedPitchDeg, 1e-6);
        imp.IsTickActive.Should().BeFalse("once smooth rotation finishes on a multi-tic frame, entity should re-park in TickWheel");

        // Verify TurnTowardsMovementDirection near 360 deg wraps to 0 deg (MoveDir.East) instead of overshooting to +45 deg
        imp.SetMoveDirection(Entity.MoveDir.East);
        imp.AngleRadians = 351.0 * ZScriptMath.DegToRad;
        imp.TurnTowardsMovementDirection();
        ZScriptMath.DeltaAngle(0.0, imp.AngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(0.0, 1e-6,
            "351 deg turning toward MoveDir.East (0 deg) must snap cleanly to 0 deg without overshooting to +45 deg");

        // Verify ResetInterpolation syncs PrevAngle/PrevPitch/PrevRoll to prevent post-teleport spin whip
        imp.AngleRadians = Math.PI;
        imp.PitchRadians = 0.25;
        imp.RollRadians = -0.3;
        imp.ResetInterpolation();
        imp.PrevAngleRadians.Should().Be(imp.AngleRadians);
        imp.PrevPitchRadians.Should().Be(imp.PitchRadians);
        imp.PrevRollRadians.Should().Be(imp.RollRadians);

        // Verify repeated +9 deg A_SetAngle calls wrap cleanly modulo 360 without floating-point drift
        var wrappedImp = rt.GetOrWrapEntity(imp);
        var setAngleMethod = wrappedImp.Class.FindMethod("A_SetAngle")!;
        imp.AngleRadians = 0;
        for (int i = 0; i < 100; i++)
        {
            double nextDeg = imp.AngleRadians * ZScriptMath.RadToDeg + 9.0;
            rt.Vm.InvokeMethod(setAngleMethod, wrappedImp, [ZScriptValue.FromFloat(nextDeg), ZScriptValue.FromInt(1)]);
        }
        // 100 * 9 = 900 deg -> 180 deg exact
        (imp.AngleRadians * ZScriptMath.RadToDeg).Should().Be(180.0, "A_SetAngle must normalize modulo 360 so accumulated +9 deg steps stay exact");

        // Verify O(1) EntityFrame.ContainsInSequence matches See sequence frames and rejects non-contiguous Spawn/Missile frames
        var seeFrame = WorldStatic.Frames[imp.Definition.SeeState!.Value];
        var spawnFrame = WorldStatic.Frames[imp.Definition.SpawnState!.Value];
        seeFrame.ContainsInSequence(seeFrame, WorldStatic.Frames).Should().BeTrue();
        seeFrame.ContainsInSequence(seeFrame.NextFrame, WorldStatic.Frames).Should().BeTrue();
        seeFrame.ContainsInSequence(spawnFrame, WorldStatic.Frames).Should().BeFalse();
        spawnFrame.ContainsInSequence(seeFrame, WorldStatic.Frames).Should().BeFalse();
    }

    [Fact(DisplayName = "DECORATE CountInv/CheckInventory pointer args, A_JumpIfHealthLower pointer arg, and EntityModel.Master save/load + legacy recovery")]
    public void DecorateMasterCompanionCountInvHealthLowerAndSaveLoad()
    {
        const string dec = """
            Actor TestTurretMode : Inventory
            {
                Inventory.MaxAmount 2
            }

            Actor TestTurretBoss
            {
                Monster
                Health 1000
                Radius 32
                Height 64
                States
                {
                Spawn:
                    TNT1 A 0
                    TNT1 A 0 A_SpawnItemEx("TestTurretCompanion", 0, 0, 0, 0, 0, 0, 0, SXF_SETMASTER)
                    TNT1 A 0 A_SetInventory("TestTurretMode", 0)
                    POSS A -1
                    Stop
                }
            }

            Actor TestTurretCompanion
            {
                +NOINTERACTION
                +NOCLIP
                +NOGRAVITY
                +NOBLOCKMAP
                Projectile
                Radius 2
                Height 0
                States
                {
                Spawn:
                    TNT1 A 0
                    TNT1 A 0 A_JumpIf(!AAPTR_Master, "Death")
                    TNT1 A 0 A_JumpIfHealthLower(1, "Death", AAPTR_Master)
                    TNT1 A 0 {
                        A_WARP(AAPTR_Master, 0, 0, 0, 0, WARPF_NOCHECKPOSITION);
                        A_TransferPointer(AAPTR_MASTER, AAPTR_DEFAULT, AAPTR_TARGET, AAPTR_TARGET);
                        A_FaceTarget;
                    }
                    TNT1 A 0 A_JumpIf(CountInv("TestTurretMode", AAPTR_Master) == 0, "Invis")
                    TNT1 A 0 A_JumpIf(CountInv("TestTurretMode", AAPTR_Master) == 1, "Firing")
                    SPOS B 1
                    Loop
                Firing:
                    SPOS A 1 BRIGHT
                    Goto Spawn
                Invis:
                    TNT1 A 1
                    Goto Spawn
                Death:
                    TNT1 A 0
                    Stop
                }
            }

            Actor TestRegularProjectile
            {
                Projectile
                +NOGRAVITY
                Radius 4
                Height 4
                States
                {
                Spawn:
                    BAL1 A -1
                    Stop
                }
            }
            """;

        void LoadDecorate(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            archives.Definitions.Decorate.AddDecorateDefinitions(
                new InMemoryTextEntry("dec_master_companion_test.txt", dec));
        }

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(DecorateMasterCompanionCountInvHealthLowerAndSaveLoad),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        static Entity? FindByName(Helion.World.Impl.SinglePlayer.SinglePlayerWorld w, string name)
        {
            for (var e = w.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            return null;
        }

        var bossDef = world.EntityManager.DefinitionComposer.GetByName("TestTurretBoss")!;
        var projDef = world.EntityManager.DefinitionComposer.GetByName("TestRegularProjectile")!;
        var startPos = world.Player.Position + new Vec3D(128, 0, 0);
        var boss = world.EntityManager.Create(bossDef, startPos, 0, 0, 0, default)!;
        boss.SetTarget(world.Player);

        var regularProj = world.EntityManager.Create(projDef, startPos + new Vec3D(32, 0, 0), 0, 0, 0, default)!;
        regularProj.SetOwner(boss);

        // Tick a couple times so boss spawns TestTurretCompanion and companion enters Invis (mode 0)
        world.Tick();
        world.Tick();

        var companion = FindByName(world, "TestTurretCompanion");
        companion.Should().NotBeNull();
        companion!.Master().Should().BeSameAs(boss);
        companion.FrameState.Frame.Sprite.Should().Be("TNT1");

        // Verify both compiled and interpreted CountInv / CheckInventory with AAPTR_Master
        var modeDef = world.EntityManager.DefinitionComposer.GetByName("TestTurretMode")!;
        var compiledCount = Helion.World.Entities.Definition.States.FrameArgs.CompileExpression("CountInv(\"TestTurretMode\", AAPTR_Master)");
        var compiledCheck2 = Helion.World.Entities.Definition.States.FrameArgs.CompileExpression("CheckInventory(\"TestTurretMode\", 2, AAPTR_Master)");
        compiledCount(companion).Should().Be(0.0);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("CountInv(\"TestTurretMode\", AAPTR_Master)", companion).Should().Be(0.0);
        compiledCheck2(companion).Should().Be(0.0);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("CheckInventory(\"TestTurretMode\", 2, AAPTR_Master)", companion).Should().Be(0.0);

        // Mode 1 -> Firing (SPOS A BRIGHT) + warp onto moved boss + face boss's target
        var movedPos1 = startPos + new Vec3D(64, 48, 0);
        boss.UnlinkFromWorld();
        boss.Position = movedPos1;
        world.Link(boss);
        boss.GiveActorInventory(modeDef, "TestTurretMode", 1);

        world.Tick();
        world.Tick();
        compiledCount(companion).Should().Be(1.0);
        compiledCheck2(companion).Should().Be(0.0);
        companion.Position.X.Should().BeApproximately(movedPos1.X, 0.01);
        companion.Position.Y.Should().BeApproximately(movedPos1.Y, 0.01);
        companion.Target().Should().BeSameAs(world.Player);
        companion.FrameState.Frame.Sprite.Should().Be("SPOS");
        companion.FrameState.Frame.Frame.Should().Be(0); // 'A'

        // Mode 2 -> SPOS B
        boss.GiveActorInventory(modeDef, "TestTurretMode", 1);
        world.Tick();
        world.Tick();
        compiledCount(companion).Should().Be(2.0);
        compiledCheck2(companion).Should().Be(1.0);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("CheckInventory(\"TestTurretMode\", 2, AAPTR_Master)", companion).Should().Be(1.0);
        companion.FrameState.Frame.Sprite.Should().Be("SPOS");
        companion.FrameState.Frame.Frame.Should().Be(1); // 'B'

        // 1. Modern save/load round-trip via real JSON serialization must preserve Master pointer verbatim
        var savedModel = world.ToWorldModel();
        savedModel.HasMasterPointers.Should().BeTrue();
        byte[] jsonBytes = Helion.World.Save.SaveGame.SerializeWorldModel(savedModel);
        var loadedModel = System.Text.Json.JsonSerializer.Deserialize(jsonBytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
        loadedModel.HasMasterPointers.Should().BeTrue();

        var reloadedWorld = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(DecorateMasterCompanionCountInvHealthLowerAndSaveLoad) + "_reload",
            _ => { },
            IWadType.Doom2,
            worldModel: loadedModel,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        var reloadedBoss = FindByName(reloadedWorld, "TestTurretBoss")!;
        var reloadedCompanion = FindByName(reloadedWorld, "TestTurretCompanion")!;
        var reloadedProj = FindByName(reloadedWorld, "TestRegularProjectile")!;
        reloadedCompanion.Master().Should().BeSameAs(reloadedBoss);
        reloadedProj.Master().Should().BeNull();

        var movedPos2 = movedPos1 + new Vec3D(40, -32, 0);
        reloadedBoss.UnlinkFromWorld();
        reloadedBoss.Position = movedPos2;
        reloadedWorld.Link(reloadedBoss);
        reloadedBoss.TakeActorInventory("TestTurretMode", 1);
        reloadedWorld.Tick();
        reloadedWorld.Tick();
        reloadedCompanion.Position.X.Should().BeApproximately(movedPos2.X, 0.01);
        reloadedCompanion.Position.Y.Should().BeApproximately(movedPos2.Y, 0.01);
        reloadedCompanion.FrameState.Frame.Sprite.Should().Be("SPOS");
        reloadedCompanion.FrameState.Frame.Frame.Should().Be(0);

        // 2. Legacy savegame recovery (pre-EntityModel.Master save where HasMasterPointers == false and Master == null):
        //    Companion recovers Master from Owner and warps back onto Boss; regular projectile stays Master == null.
        var legacyModel = System.Text.Json.JsonSerializer.Deserialize(jsonBytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
        legacyModel.HasMasterPointers = false;
        for (int i = 0; i < legacyModel.Entities.Count; i++)
            legacyModel.Entities[i].Master = null;

        var legacyWorld = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(DecorateMasterCompanionCountInvHealthLowerAndSaveLoad) + "_legacy",
            _ => { },
            IWadType.Doom2,
            worldModel: legacyModel,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        var legacyBoss = FindByName(legacyWorld, "TestTurretBoss")!;
        var legacyCompanion = FindByName(legacyWorld, "TestTurretCompanion")!;
        var legacyProj = FindByName(legacyWorld, "TestRegularProjectile")!;
        legacyCompanion.Master().Should().BeSameAs(legacyBoss,
            "legacy savegames without EntityModel.Master must recover Master from Owner for actors referencing AAPTR_MASTER");
        legacyProj.Master().Should().BeNull(
            "legacy savegame Master recovery must not assign Master to unrelated projectiles");

        // 3. Killing master causes A_JumpIfHealthLower(1, "Death", AAPTR_Master) to jump to Death and destroy companion
        legacyBoss.Health = 0;
        legacyWorld.Tick();
        legacyWorld.Tick();
        legacyCompanion.IsDisposed.Should().BeTrue(
            "A_JumpIfHealthLower(1, \"Death\", AAPTR_Master) must read Master's health and destroy companion when Master dies");
    }

    [Fact(DisplayName = "ZScript: Actor.GetAge() and SpawnTime advance without Super.Tick() and round-trip across save/load")]
    public void ActorGetAgeAndSpawnTimeAdvanceWithoutSuperTickAndPersist()
    {
        const string zscript = """
            version "4.10"

            class LightActorBase : Actor
            {
                override void Tick()
                {
                    if (isFrozen())
                        return;
                    if (!CheckNoDelay())
                        return;
                    if (tics != -1)
                    {
                        if (tics > 0) tics--;
                        while (!tics)
                        {
                            if (!SetState(CurState.NextState))
                                return;
                        }
                    }
                }
            }

            class LightCloudActor : LightActorBase
            {
                int observedSpawnTime;
                int lastAge;
                int fastGrowTicks;

                Default
                {
                    +NOINTERACTION;
                    +NOGRAVITY;
                    Scale 0.05;
                }

                override void PostBeginPlay()
                {
                    observedSpawnTime = SpawnTime;
                    lastAge = GetAge();
                }

                override void Tick()
                {
                    Super.Tick();
                    int age = GetAge();
                    lastAge = age;
                    if (age < 3)
                    {
                        scale *= 1.8;
                        fastGrowTicks++;
                    }
                    else
                    {
                        scale *= 1.02;
                    }
                }

                States
                {
                Spawn:
                    TROO A 40;
                    Stop;
                }
            }
            """;

        void LoadScript(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            archives.Definitions.AddZScriptSource(zscript, "light_actor_age_test.zs");
            archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
        }

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ActorGetAgeAndSpawnTimeAdvanceWithoutSuperTickAndPersist),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadScript);

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // Advance world time before spawning so SpawnTime is non-zero.
        for (int i = 0; i < 10; i++)
            world.Tick();

        int spawnTotalTime = world.GlobalData.TotalTime;
        spawnTotalTime.Should().Be(10);

        var cloud = world.EntityManager.Create("LightCloudActor", new Vec3D(128, 128, 0))!;
        cloud.ScriptSpawnTime.Should().Be(spawnTotalTime);
        cloud.GetScriptAge().Should().Be(0);

        var inst = cloud.ScriptInstance!;
        inst.GetScriptField(inst.Class.FindField("observedSpawnTime")!).AsInt().Should().Be(spawnTotalTime);
        inst.GetScriptField(inst.Class.FindField("lastAge")!).AsInt().Should().Be(0);

        // Tick 15 times (spanning both interpreter and JIT warmup thresholds):
        // GetAge() must advance each tic even though LightActorBase.Tick() never calls Actor.Tick().
        for (int i = 0; i < 15; i++)
            world.Tick();

        cloud.IsDisposed.Should().BeFalse();
        cloud.GetScriptAge().Should().Be(15);
        inst.GetScriptField(inst.Class.FindField("lastAge")!).AsInt().Should().Be(14,
            "during the 15th Tick() before world GlobalData.TotalTime increments, GetAge() must be 14");
        inst.GetScriptField(inst.Class.FindField("fastGrowTicks")!).AsInt().Should().Be(3,
            "age < 3 must only fire for ages 0, 1, and 2 (never stuck at 0)");
        cloud.Scale.X.Should().BeInRange(0.25, 0.50,
            "scale must stop 1.8x growth after age 3 instead of exploding exponentially");

        // Verify save/load preserves ScriptSpawnTime so GetAge() continues accurately.
        var savedModel = world.ToWorldModel();
        byte[] jsonBytes = Helion.World.Save.SaveGame.SerializeWorldModel(savedModel);
        var loadedModel = System.Text.Json.JsonSerializer.Deserialize(
            jsonBytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

        var reloadedWorld = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ActorGetAgeAndSpawnTimeAdvanceWithoutSuperTickAndPersist) + "_reload",
            _ => { },
            IWadType.Doom2,
            worldModel: loadedModel,
            cacheWorld: false,
            onBeforeInit: LoadScript);

        Helion.World.Entities.Entity? reloadedCloud = null;
        for (var e = reloadedWorld.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Definition.Name.Equals("LightCloudActor", StringComparison.OrdinalIgnoreCase))
            {
                reloadedCloud = e;
                break;
            }
        }
        reloadedCloud.Should().NotBeNull();
        reloadedCloud!.ScriptSpawnTime.Should().Be(spawnTotalTime);
        reloadedCloud.GetScriptAge().Should().Be(15);

        reloadedWorld.Tick();
        reloadedCloud.GetScriptAge().Should().Be(16);
        reloadedCloud.Scale.X.Should().BeLessThan(0.60);
    }

    [Fact(DisplayName = "Angle ULP guard, offscreen pure-visual coalescing, and definition-indexed ThinkerIterator stay exact")]
    public void PlaysimOptimizationsPreserveExactSemantics()
    {
        const string zscript = """
            version "4.14"

            class OffscreenVisualDust : Actor
            {
                Default
                {
                    +NOBLOCKMAP;
                    +NOGRAVITY;
                    +THRUACTORS;
                    Radius 1;
                    Height 1;
                }
                States
                {
                Spawn:
                    TNT1 ABCDEFGH 4;
                    Stop;
                }
            }

            class IndexedTestTarget : Actor
            {
                Default
                {
                    +NOGRAVITY;
                    Radius 16;
                    Height 16;
                }
                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }

            class IndexedTestHandler : EventHandler
            {
                int CountTargets()
                {
                    int n = 0;
                    let it = ThinkerIterator.Create("IndexedTestTarget");
                    while (it.Next() != null) n++;
                    return n;
                }

                int CountPlayers()
                {
                    int n = 0;
                    let it = ThinkerIterator.Create("PlayerPawn");
                    while (it.Next() != null) n++;
                    return n;
                }
            }
            """;

        void LoadScript(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            archives.GameInfo.EventHandlers.Add("IndexedTestHandler");
            archives.Definitions.AddZScriptSource(zscript, "playsim_opt_test.zs");
            archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
        }

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PlaysimOptimizationsPreserveExactSemantics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadScript);

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // Enable TickWheel even on tiny test map and enable SlowTick so offscreen coalescing runs.
        world.Config.SlowTick.Enabled.Set(true);
        world.EntityManager.TickWheelEntityThreshold = 1;

        // 1. Angle interpolation ULP guard: sub-1e-12 deg<->rad roundtrip noise must not dirty AngleRadians.
        var targetDef = world.EntityManager.DefinitionComposer.GetByName("IndexedTestTarget")!;
        var e1 = world.EntityManager.Create("IndexedTestTarget", new Vec3D(128, 128, 0))!;
        const double initAngle = 1.2345678901234567;
        e1.SetInterpolatedAngle(initAngle, interpolate: false);
        e1.AngleRadians.Should().Be(initAngle);
        e1.PrevAngleRadians.Should().Be(initAngle);

        e1.SetInterpolatedAngle(initAngle + 2e-15, interpolate: true);
        e1.AngleRadians.Should().Be(initAngle, "sub-1e-12 rad roundtrip noise must not dirty AngleRadians");
        e1.PrevAngleRadians.Should().Be(initAngle);

        e1.SetInterpolatedAngle(initAngle + 0.25, interpolate: true);
        e1.AngleRadians.Should().BeApproximately(initAngle + 0.25, 1e-12);
        e1.PrevAngleRadians.Should().Be(initAngle);

        // 2. Definition-ID-indexed ThinkerIterator matches live counts on spawn, destroy, and zero-count short-circuit.
        var handler = rt.Events.FindHandler("IndexedTestHandler")!;
        var countTargets = handler.Class.FindMethod("CountTargets")!;
        var countPlayers = handler.Class.FindMethod("CountPlayers")!;

        world.EntityManager.GetDefinitionEntityCount(targetDef.Id).Should().Be(1);
        rt.Vm.InvokeMethod(countTargets, handler, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(1);
        rt.Vm.InvokeMethod(countPlayers, handler, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(1);

        var e2 = world.EntityManager.Create("IndexedTestTarget", new Vec3D(160, 128, 0))!;
        world.EntityManager.GetDefinitionEntityCount(targetDef.Id).Should().Be(2);
        rt.Vm.InvokeMethod(countTargets, handler, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(2);

        world.EntityManager.Destroy(e1);
        world.EntityManager.GetDefinitionEntityCount(targetDef.Id).Should().Be(1);
        rt.Vm.InvokeMethod(countTargets, handler, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(1);

        world.EntityManager.Destroy(e2);
        world.EntityManager.GetDefinitionEntityCount(targetDef.Id).Should().Be(0);
        rt.Vm.InvokeMethod(countTargets, handler, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(0);

        // 3. Offscreen pure-visual finite animation coalescing preserves exact 32-tic lifetime (8 frames x 4 tics).
        var dust = world.EntityManager.Create("OffscreenVisualDust", new Vec3D(256, 256, 0))!;
        dust.LastRenderGametick = -100; // offscreen

        // Advance world 31 ticks: dust must remain alive through tick 31 and park in TickWheel with coalesced delay.
        bool sawCoalescedWheel = false;
        for (int t = 1; t <= 31; t++)
        {
            world.Tick();
            dust.IsDisposed.Should().BeFalse($"OffscreenVisualDust (8x4=32 tics) must still be alive on tick {t}");
            if (dust.IsInTickWheel && dust.FrameState.CurrentTick > 4)
                sawCoalescedWheel = true;
        }
        sawCoalescedWheel.Should().BeTrue("offscreen pure-visual finite frames should coalesce into longer TickWheel delays");

        // On tick 32, Stop must execute on the exact expected tick.
        world.Tick();
        dust.IsDisposed.Should().BeTrue("OffscreenVisualDust must still dispose on exact tick 32 with zero lifetime drift");
    }

    [Fact(DisplayName = "Custom Powerup/PowerupGiver subclasses (PowerupType.None) tick down, stack independently, reset without stacking items, save/load, and prune orphaned legacy save items")]
    public void CustomPowerupTimersStackExpireRefreshAndRecoverOrphanedSaves()
    {
        const string decorateText = """
            actor TestCooldownPower : Powerup
            {
                Powerup.Duration 10
            }

            actor TestCooldownGiver : PowerupGiver
            {
                +INVENTORY.AUTOACTIVATE
                +INVENTORY.ALWAYSPICKUP
                Inventory.MaxAmount 0
                Powerup.Type "TestCooldownPower"
            }

            actor TestSecondCooldownPower : Powerup
            {
                Powerup.Duration 25
            }

            actor TestSecondCooldownGiver : PowerupGiver
            {
                +INVENTORY.AUTOACTIVATE
                Inventory.MaxAmount 5
                Powerup.Type "TestSecondCooldownPower"
            }

            actor TestDirectCustomPower : Powerup
            {
                Powerup.Duration 12
            }
            """;

        void LoadDecorate(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            archives.Definitions.Decorate.AddDecorateDefinitions(new InMemoryTextEntry("decorate.txt", decorateText));
            archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
        }

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CustomPowerupTimersStackExpireRefreshAndRecoverOrphanedSaves),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        var player = world.Player;
        var rt = world.ZScriptRuntime!;
        var composer = world.EntityManager.DefinitionComposer;

        var giver1 = composer.GetByName("TestCooldownGiver")!;
        var giver2 = composer.GetByName("TestSecondCooldownGiver")!;
        var directPower = composer.GetByName("TestDirectCustomPower")!;

        // 1. Give two distinct custom PowerupGivers + one direct custom Powerup: all coexist without clobbering each other.
        player.GiveItem(giver1, null, pickupFlash: false).Should().BeTrue();
        player.GiveItem(giver2, null, pickupFlash: false).Should().BeTrue();
        player.GiveItem(directPower, null, pickupFlash: false).Should().BeTrue();

        player.Inventory.Powerups.Should().HaveCount(3);
        player.Inventory.GetPowerup(Helion.World.Entities.Inventories.Powerups.PowerupType.None)
            .Should().BeNull("GetPowerup(PowerupType.None) must never match custom powerups by enum type");
        player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.None)
            .Should().BeFalse();

        rt.FindScriptInventory(player, "TestCooldownPower").Should().NotBeNull();
        rt.FindScriptInventory(player, "TestCooldownGiver").Should().NotBeNull();
        rt.FindScriptInventory(player, "TestSecondCooldownPower").Should().NotBeNull();
        rt.FindScriptInventory(player, "TestDirectCustomPower").Should().NotBeNull();

        // 2. Tick 5 tics, then re-give TestSecondCooldownGiver (MaxAmount=5): timer resets to 25 and Amount stays 1 (never stacks to 2).
        for (int t = 0; t < 5; t++)
            world.Tick();

        player.Inventory.Powerups.Single(p => p.PowerupDefinition.Name == "TestCooldownPower").Ticks.Should().Be(5);
        player.Inventory.Powerups.Single(p => p.PowerupDefinition.Name == "TestSecondCooldownPower").Ticks.Should().Be(20);
        player.Inventory.Powerups.Single(p => p.PowerupDefinition.Name == "TestDirectCustomPower").Ticks.Should().Be(7);

        player.GiveItem(giver2, null, pickupFlash: false).Should().BeTrue();
        player.Inventory.Amount("TestSecondCooldownGiver").Should().Be(1, "re-giving an active PowerupGiver must not stack its Items amount above 1");
        player.Inventory.Powerups.Single(p => p.PowerupDefinition.Name == "TestSecondCooldownPower").Ticks.Should().Be(25);

        // 3. Save mid-cooldown and reload: remaining ticks are preserved accurately.
        var savedModel = world.ToWorldModel();
        var reloaded = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CustomPowerupTimersStackExpireRefreshAndRecoverOrphanedSaves) + "_Reload",
            _ => { },
            IWadType.Doom2,
            worldModel: savedModel,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        var rPlayer = reloaded.Player;
        var rRt = reloaded.ZScriptRuntime!;
        rPlayer.Inventory.Powerups.Should().HaveCount(3);
        rPlayer.Inventory.Powerups.Single(p => p.PowerupDefinition.Name == "TestCooldownPower").Ticks.Should().Be(5);
        rPlayer.Inventory.Powerups.Single(p => p.PowerupDefinition.Name == "TestSecondCooldownPower").Ticks.Should().Be(25);

        // After 5 more ticks, TestCooldownPower + TestCooldownGiver expire while the other two stay active.
        for (int t = 0; t < 5; t++)
            reloaded.Tick();

        rPlayer.Inventory.CheckInventory("TestCooldownPower").Should().Be(0);
        rPlayer.Inventory.CheckInventory("TestCooldownGiver").Should().Be(0);
        rRt.FindScriptInventory(rPlayer, "TestCooldownPower").Should().BeNull();
        rRt.FindScriptInventory(rPlayer, "TestCooldownGiver").Should().BeNull();
        rPlayer.Inventory.CheckInventory("TestDirectCustomPower").Should().Be(1);
        rPlayer.Inventory.CheckInventory("TestSecondCooldownPower").Should().Be(1);

        // After 20 more ticks, all three custom powerups and givers are completely cleared.
        for (int t = 0; t < 20; t++)
            reloaded.Tick();

        rPlayer.Inventory.Powerups.Should().BeEmpty();
        rPlayer.Inventory.CheckInventory("TestDirectCustomPower").Should().Be(0);
        rPlayer.Inventory.CheckInventory("TestSecondCooldownPower").Should().Be(0);
        rPlayer.Inventory.CheckInventory("TestSecondCooldownGiver").Should().Be(0);

        // 4. Legacy save recovery: orphaned PowerupGiver / Powerup in Items with empty Powerups must be pruned on load.
        var legacyModel = reloaded.ToWorldModel();
        legacyModel.Players[0].Inventory.Powerups.Clear();
        legacyModel.Players[0].Inventory.Items.Add(new Helion.Models.InventoryItemModel { Name = "TestCooldownGiver", Amount = 1 });
        legacyModel.Players[0].Inventory.Items.Add(new Helion.Models.InventoryItemModel { Name = "TestDirectCustomPower", Amount = 1 });

        var recovered = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CustomPowerupTimersStackExpireRefreshAndRecoverOrphanedSaves) + "_Legacy",
            _ => { },
            IWadType.Doom2,
            worldModel: legacyModel,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        recovered.Player.Inventory.CheckInventory("TestCooldownGiver").Should().Be(0,
            "legacy savegames with an orphaned PowerupGiver and no active PowerupBase must clear it on load");
        recovered.Player.Inventory.CheckInventory("TestDirectCustomPower").Should().Be(0,
            "legacy savegames with an orphaned Powerup and no active PowerupBase must clear it on load");
    }

    [Fact(DisplayName = "ZScript: LineTracer, LineTrace, SetOrigin, A_FireProjectile, A_ThrowGrenade, and rail floor puffs preserve downward aiming")]
    public void DownwardAimingLineTracerSetOriginFireProjectileAndThrowGrenade()
    {
        const string zscript = """
            version "4.10"

            class TestDownwardTracer : LineTracer
            {
                override ETraceStatus TraceCallback()
                {
                    return TRACE_Stop;
                }
            }

            class TestDownwardProbe : Actor
            {
                int lastHitType;
                double lastHitX;
                double lastHitY;
                double lastHitZ;
                double lastDist;

                Default
                {
                    +NOINTERACTION;
                    +NOGRAVITY;
                    Radius 1;
                    Height 2;
                }

                void RunTrace(double dirX, double dirY, double dirZ, double maxDist)
                {
                    let tr = new("TestDownwardTracer");
                    tr.Trace(pos, CurSector, (dirX, dirY, dirZ), maxDist, 0, 0xFFFFFFFF, true);
                    lastHitType = tr.Results.HitType;
                    lastHitX = tr.Results.HitPos.X;
                    lastHitY = tr.Results.HitPos.Y;
                    lastHitZ = tr.Results.HitPos.Z;
                    lastDist = tr.Results.Distance;
                }

                void MoveViaSetOrigin(double nx, double ny, double nz)
                {
                    SetOrigin((nx, ny, nz), true);
                }

                States
                {
                Spawn:
                    TNT1 A -1;
                    Stop;
                }
            }

            class TestDownwardProj : Actor
            {
                Default
                {
                    Projectile;
                    Speed 100;
                    Radius 2;
                    Height 4;
                    +NOGRAVITY;
                }

                States
                {
                Spawn:
                    BAL1 A -1;
                    Stop;
                }
            }

            class TestThrownGrenadeActor : Actor
            {
                Default
                {
                    Projectile;
                    Speed 12;
                    Radius 4;
                    Height 4;
                    -NOGRAVITY;
                }

                States
                {
                Spawn:
                    BAL1 A -1;
                    Stop;
                }
            }

            class TestRailFloorPuff : Actor
            {
                Default
                {
                    +NOBLOCKMAP;
                    +NOGRAVITY;
                    +PUFFONACTORS;
                }

                States
                {
                Spawn:
                    PUFF A 20;
                    Stop;
                }
            }

            class TestAimWeapon : Weapon
            {
                Actor lastModernProj1;
                Actor lastModernProj2;

                action void FireModernDown()
                {
                    Actor p1, p2;
                    [p1, p2] = A_FireProjectile("TestDownwardProj", 0, false, 0, 0, FPF_NOAUTOAIM, 10.0);
                    invoker.lastModernProj1 = p1;
                    invoker.lastModernProj2 = p2;
                }

                action void FireLegacyUp()
                {
                    A_FireCustomMissile("TestDownwardProj", 0, false, 0, 0, FPF_NOAUTOAIM, 10.0);
                }

                action void FireGrenadeDown()
                {
                    A_ThrowGrenade("TestThrownGrenadeActor", 0, 12, 0, 0);
                }

                action void FireFloorRail()
                {
                    A_RailAttack(0, 0, false, "None", "None", RGF_SILENT | RGF_NOPIERCING, 0, "TestRailFloorPuff", 0, 0, 1024);
                }

                States
                {
                Ready:
                    PISG A 1 A_WeaponReady;
                    Loop;
                Deselect:
                    PISG A 1 A_Lower;
                    Loop;
                Select:
                    PISG A 1 A_Raise;
                    Loop;
                Fire:
                    PISG A 1 FireModernDown();
                    Goto Ready;
                AltFire:
                    PISG A 1 FireLegacyUp();
                    Goto Ready;
                }
            }
            """;

        void LoadScript(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            archives.Definitions.AddZScriptSource(zscript, "downward_aim_test.zs");
            archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
        }

        var world = WorldAllocator.LoadMap(
            "Resources/dropoff.zip",
            "dropoff.WAD",
            "MAP01",
            nameof(DownwardAimingLineTracerSetOriginFireProjectileAndThrowGrenade),
            w => w.Config.Game.AutoAim.Set(false, writeToConfig: false),
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadScript);

        var rt = world.ZScriptRuntime!;
        var player = world.Player;

        // Find a 2-sided linedef separating an elevated ledge (floor=64) from a lower floor (floor=0)
        // with generous open space on the lower side.
        Helion.World.Geometry.Lines.Line? dropLine = null;
        Helion.World.Geometry.Sectors.Sector? ledgeSector = null;
        Helion.World.Geometry.Sectors.Sector? pitSector = null;
        Vec2D ledgePt = Vec2D.Zero;
        Vec2D pitPt = Vec2D.Zero;
        Vec2D edgeMid = Vec2D.Zero;
        double lookAngle = 0;

        foreach (var line in world.Lines)
        {
            if (line.Back == null || line.Front.Sector == line.Back.Sector)
                continue;
            var sFront = line.Front.Sector;
            var sBack = line.Back.Sector;
            if (Math.Abs(sFront.Floor.Z - sBack.Floor.Z) < 32)
                continue;

            bool frontIsHigher = sFront.Floor.Z > sBack.Floor.Z;
            var high = frontIsHigher ? sFront : sBack;
            var low = frontIsHigher ? sBack : sFront;

            var mid = (line.Segment.Start + line.Segment.End) * 0.5;
            var delta = line.Segment.Delta;
            double segLen = delta.Length();
            if (segLen < 64)
                continue;

            // Front side of a Doom linedef lies to the right of (Start -> End).
            var frontNorm = new Vec2D(delta.Y / segLen, -delta.X / segLen);
            var intoPit = frontIsHigher ? -frontNorm : frontNorm;
            var candidateLedge = mid - intoPit * 48.0;
            var candidatePit = mid + intoPit * 128.0;
            var candidateFarPit = mid + intoPit * 320.0;

            if (world.ToSubsector(candidateLedge.X, candidateLedge.Y).Sector == high &&
                world.ToSubsector(candidatePit.X, candidatePit.Y).Sector == low &&
                world.ToSubsector(candidateFarPit.X, candidateFarPit.Y).Sector == low)
            {
                dropLine = line;
                ledgeSector = high;
                pitSector = low;
                ledgePt = candidateLedge;
                pitPt = candidatePit;
                edgeMid = mid;
                lookAngle = Math.Atan2(intoPit.Y, intoPit.X);
                break;
            }
        }

        dropLine.Should().NotBeNull("dropoff.WAD must contain an open ledge-to-pit 2-sided linedef");
        ledgeSector!.Floor.SetZ(64);
        ledgeSector.Ceiling.SetZ(512);
        pitSector!.Floor.SetZ(-400);
        pitSector.Ceiling.SetZ(512);

        // Place player on the elevated ledge (floor = 64) facing out over the deep pit (floor = -400)
        player.UnlinkFromWorld();
        player.Position = new Vec3D(ledgePt.X, ledgePt.Y, 64);
        player.PrevPosition = player.Position;
        world.Link(player);
        player.Sector.Should().BeSameAs(ledgeSector);
        player.AngleRadians = lookAngle;

        static Helion.ZScript.Runtime.ZScriptValue GetField(Helion.ZScript.Runtime.ZScriptObject obj, string name) =>
            obj.GetScriptField(obj.Class.FindField(name)!);

        var probeDef = world.EntityManager.DefinitionComposer.GetByName("TestDownwardProbe")!;

        // 1. LineTracer.Trace starting inside the pit (Z = -20, below player.Sector.Floor.Z = 64) must use
        //    its own CurSector (pitSector, floor = -400) and NOT falsely collide with player.Sector.Floor.Z = 64.
        var pitProbe = world.EntityManager.Create(probeDef, new Vec3D(pitPt.X, pitPt.Y, -20), 0, lookAngle, 0, default)!;
        pitProbe.Sector.Should().BeSameAs(pitSector);
        var pitProbeObj = rt.GetOrWrapEntity(pitProbe);
        var runTraceMethod = pitProbeObj.Class.FindMethod("RunTrace")!;
        double pitchDown30 = -30.0 * Math.PI / 180.0;
        var dir30 = Vec3D.UnitSphere(lookAngle, pitchDown30);
        rt.Vm.InvokeMethod(runTraceMethod, pitProbeObj, [
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(dir30.X),
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(dir30.Y),
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(dir30.Z),
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(160.0)
        ]);
        GetField(pitProbeObj, "lastHitType").AsInt().Should().Be(0,
            "LineTracer.Trace inside a deep lower sector must not collide with world.Player.Sector.Floor.Z");
        GetField(pitProbeObj, "lastHitZ").AsDouble().Should().BeApproximately(-20.0 + dir30.Z * 160.0, 1.0);

        // 2. LineTracer.Trace crossing a 2-sided linedef at steep -60 deg must hit the pit floor at exact
        //    horizDist = (startZ - floorZ) / tan(60 deg) (verifying both final-sector floor hit and steep pitch).
        var edgeStartPt = edgeMid - (pitPt - edgeMid).Unit() * 16.0;
        var ledgeProbe = world.EntityManager.Create(probeDef, new Vec3D(edgeStartPt.X, edgeStartPt.Y, 120), 0, lookAngle, 0, default)!;
        var ledgeProbeObj = rt.GetOrWrapEntity(ledgeProbe);
        double pitchDown60 = -60.0 * Math.PI / 180.0;
        var dir60 = Vec3D.UnitSphere(lookAngle, pitchDown60);
        rt.Vm.InvokeMethod(runTraceMethod, ledgeProbeObj, [
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(dir60.X),
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(dir60.Y),
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(dir60.Z),
            Helion.ZScript.Runtime.ZScriptValue.FromFloat(800.0)
        ]);
        GetField(ledgeProbeObj, "lastHitType").AsInt().Should().Be(1,
            "steep downward trace crossing a 2-sided linedef into a lower sector must report TRACE_HitFloor");
        double hitX = GetField(ledgeProbeObj, "lastHitX").AsDouble();
        double hitY = GetField(ledgeProbeObj, "lastHitY").AsDouble();
        double hitZ = GetField(ledgeProbeObj, "lastHitZ").AsDouble();
        hitZ.Should().BeApproximately(-400.0, 2.0);
        double expectedHoriz = (120.0 - (-400.0)) / Math.Tan(60.0 * Math.PI / 180.0);
        edgeStartPt.Distance(new Vec2D(hitX, hitY)).Should().BeApproximately(expectedHoriz, 3.0,
            "ExecuteWorldTrace must use 2D horizDist and exact tanPitch so steep -60 deg rays do not suffer 1/cos(pitch) distortion");

        // 3. Actor.SetOrigin on a downward-moving projectile landing on the ledge/pit linedef seam must NOT
        //    clamp Position.Z up to HighestFloorZ (64) or zero Velocity.Z.
        var projDef = world.EntityManager.DefinitionComposer.GetByName("TestDownwardProj")!;
        var movingProj = world.EntityManager.Create(projDef, new Vec3D(pitPt.X, pitPt.Y, -50), 0, lookAngle, 0, default)!;
        var expectedVel = Vec3D.UnitSphere(lookAngle, -15.0 * Math.PI / 180.0) * 320.0;
        movingProj.Velocity = expectedVel;
        world.PhysicsManager.SetOriginFast(movingProj, new Vec3D(edgeMid.X, edgeMid.Y, -50.0), moving: true);
        movingProj.Position.Z.Should().BeApproximately(-50.0, 0.01,
            "SetOrigin must match GZDoom AActor::SetOrigin and never clamp Position.Z up to an adjacent sector's HighestFloorZ");
        movingProj.Velocity.Z.Should().BeApproximately(expectedVel.Z, 0.01,
            "SetOrigin must never zero Velocity.Z when crossing a raised sector seam");

        // 4. A_FireProjectile returns [proj, proj], sets projectile.PitchRadians, and treats +pitch as DOWN,
        //    while legacy A_FireCustomMissile treats +pitch as UP.
        var wepDef = world.EntityManager.DefinitionComposer.GetByName("TestAimWeapon")!;
        player.GiveItem(wepDef, null);
        var aimWep = player.Inventory.Weapons.GetWeapon("TestAimWeapon")!;
        player.Weapon = aimWep;
        player.AnimationWeapon = aimWep;
        player.PendingWeapon = null;
        aimWep.FrameState.SetState(player, aimWep.Definition, "Ready", warn: false);

        player.PitchRadians = -20.0 * Math.PI / 180.0;
        var playerObj = rt.GetOrWrapEntity(player);
        var wepObj = rt.FindScriptInventory(player, "TestAimWeapon")!;
        wepObj.Should().NotBeNull();

        // Modern A_FireProjectile(..., pitch: +10.0) -> -20 - 10 = -30 deg
        rt.Vm.InvokeMethod(wepObj.Class.FindMethod("FireModernDown")!, playerObj, [], invoker: wepObj);
        var p1Obj = GetField(wepObj, "lastModernProj1").RefVal as Helion.ZScript.Runtime.ZScriptObject;
        var p2Obj = GetField(wepObj, "lastModernProj2").RefVal as Helion.ZScript.Runtime.ZScriptObject;
        p1Obj.Should().NotBeNull();
        p2Obj.Should().NotBeNull("PB_FireBullets relies on the second return value (p2) of A_FireProjectile");
        var modernProj = (Entity)p2Obj!.NativeHost!;
        modernProj.PitchRadians.Should().BeApproximately(-30.0 * Math.PI / 180.0, 0.01,
            "FireProjectile must initialize projectile.PitchRadians and A_FireProjectile +pitch must aim downward");
        double modernVelPitch = Math.Atan2(modernProj.Velocity.Z, modernProj.Velocity.XY.Length());
        modernVelPitch.Should().BeApproximately(-30.0 * Math.PI / 180.0, 0.01);
        world.EntityManager.Destroy(modernProj);

        // Legacy A_FireCustomMissile(..., pitch: +10.0) -> -20 + 10 = -10 deg
        rt.Vm.InvokeMethod(wepObj.Class.FindMethod("FireLegacyUp")!, playerObj, [], invoker: wepObj);
        Entity? legacyProj = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition == projDef && e != movingProj)
                legacyProj = e;
        legacyProj.Should().NotBeNull();
        double legacyVelPitch = Math.Atan2(legacyProj!.Velocity.Z, legacyProj.Velocity.XY.Length());
        legacyVelPitch.Should().BeApproximately(-10.0 * Math.PI / 180.0, 0.01,
            "legacy A_FireCustomMissile +pitch must continue to aim upward");

        // 5. A_ThrowGrenade respects player downward pitch instead of throwing horizontally.
        player.PitchRadians = -35.0 * Math.PI / 180.0;
        rt.Vm.InvokeMethod(wepObj.Class.FindMethod("FireGrenadeDown")!, playerObj, [], invoker: wepObj);
        Entity? grenade = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition.Name == "TestThrownGrenadeActor")
                grenade = e;
        grenade.Should().NotBeNull();
        grenade!.Velocity.Z.Should().BeLessThan(-5.0,
            "A_ThrowGrenade must incorporate the thrower's downward pitch");

        // 6. A_RailAttack hitting the current sector's floor (no linedef crossed) still spawns its custom puff.
        player.PitchRadians = -65.0 * Math.PI / 180.0;
        rt.Vm.InvokeMethod(wepObj.Class.FindMethod("FireFloorRail")!, playerObj, [], invoker: wepObj);
        Entity? floorPuff = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.Definition.Name == "TestRailFloorPuff")
                floorPuff = e;
        floorPuff.Should().NotBeNull("A_RailAttack hitting a sector floor with no crossed linedef must spawn its custom puff");
        floorPuff!.Position.Z.Should().BeApproximately(64.0, 4.0);
    }

    [Fact(DisplayName = "ZScript: Stationary damaging FastProjectile puff spawned by 0-damage A_RailAttack collides and deals damage like GZDoom")]
    public void StationaryDamagingFastProjectileRailPuffCollidesAndDealsDamageLikeGZDoom()
    {
        const string decorate = """
            Actor TestFastPuff : FastProjectile
            {
                Radius 10
                Height 2
                Speed 200
                Damage 30
                DamageType "Blackhole"
                -NOBLOCKMAP
                +ALWAYSPUFF
                States
                {
                Spawn:
                    BAL1 A 2
                XDeath:
                    BAL1 B 4
                    Stop
                Death:
                    BAL1 C 4
                    Stop
                }
            }

            Actor TestNoBloodTarget
            {
                Health 1000
                Radius 20
                Height 56
                +SOLID
                +SHOOTABLE
                +NOBLOOD
                States
                {
                Spawn:
                    TROO A -1
                    Stop
                }
            }

            Actor TestFastPuffRailWeapon : Weapon
            {
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady
                    Loop
                Deselect:
                    PISG A 1 A_Lower
                    Loop
                Select:
                    PISG A 1 A_Raise
                    Loop
                Fire:
                    PISG A 1 A_RailAttack(0, 0, 0, "None", "None", RGF_SILENT | RGF_NOPIERCING | RGF_EXPLICITANGLE, 0, "TestFastPuff", 0, 0, 2000)
                    PISG B 8
                    Goto Ready
                }
            }
            """;

        void LoadDecorate(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            archives.Definitions.Decorate.AddDecorateDefinitions(
                new InMemoryTextEntry("fast_puff_rail_test.dec", decorate));
        }

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(StationaryDamagingFastProjectileRailPuffCollidesAndDealsDamageLikeGZDoom),
            w => w.Config.Game.AutoAim.Set(false, writeToConfig: false),
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        var wepDef = composer.GetByName("TestFastPuffRailWeapon")!;
        player.GiveItem(wepDef, null);
        var wep = player.Inventory.Weapons.GetWeapon("TestFastPuffRailWeapon")!;
        player.Weapon = wep;
        player.AnimationWeapon = wep;
        player.PendingWeapon = null;
        wep.FrameState.SetState(player, wep.Definition, "Ready", warn: false);

        // 1. Bleeding target (BaronOfHell, 1000 HP) directly ahead of player
        var baronDef = composer.GetByName("BaronOfHell")!;
        Vec3D targetPos = player.Position + new Vec3D(Math.Cos(player.AngleRadians) * 192, Math.Sin(player.AngleRadians) * 192, 0);
        var baron = world.EntityManager.Create(baronDef, targetPos, 0, player.AngleRadians + Math.PI, 0, default)!;
        baron.Flags.SetDormant(); // keep stationary for aiming, then clear dormant before firing
        baron.Flags.ClearDormant();
        baron.Health = 1000;
        int playerHpBefore = player.Health;

        player.PitchRadians = 0;
        player.TickCommand.Clear();
        player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
        world.Tick();

        // Advance 6 ticks so FastProjectile.Tick runs MinVel collision, explodes once, and finishes XDeath
        int hpAfterTick2 = 0;
        for (int t = 0; t < 6; t++)
        {
            player.TickCommand.Clear();
            world.Tick();
            if (t == 1)
                hpAfterTick2 = baron.Health;
        }

        int dealtToBaron = 1000 - baron.Health;
        dealtToBaron.Should().BeInRange(30, 240,
            "0-damage A_RailAttack spawning a Damage 30 FastProjectile puff must deal 30*(1..8) damage on contact like GZDoom");
        baron.Health.Should().Be(hpAfterTick2,
            "FastProjectile puff must clear MF_MISSILE on impact and deal damage only once");
        player.Health.Should().Be(playerHpBefore, "puff must credit shooter as owner and never harm the player");

        world.EntityManager.Destroy(baron);

        // 2. Non-bleeding (+NOBLOOD) shootable target
        var noBloodDef = composer.GetByName("TestNoBloodTarget")!;
        var noBlood = world.EntityManager.Create(noBloodDef, targetPos, 0, 0, 0, default)!;
        noBlood.Health = 1000;

        for (int t = 0; t < 6; t++)
        {
            player.TickCommand.Clear();
            world.Tick();
        }
        player.TickCommand.Clear();
        player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
        world.Tick();
        for (int t = 0; t < 6; t++)
        {
            player.TickCommand.Clear();
            world.Tick();
        }

        int dealtToNoBlood = 1000 - noBlood.Health;
        dealtToNoBlood.Should().BeInRange(30, 240,
            "0-damage A_RailAttack with a FastProjectile puff must also damage +NOBLOOD targets");
    }

    [Fact(DisplayName = "A_RailAttack honors spawnclass trail, color=none suppression, duration, and RGF_NOPIERCING endpoint")]
    public void RailAttackTrailHonorsSpawnClassColorNoneDurationAndNoPiercingEndpoint()
    {
        const string decorate = """
            Actor TestRailTrailDot
            {
                RenderStyle Add
                Alpha 0.05
                XScale 0.25
                YScale 0.25
                States
                {
                Spawn:
                    TNT1 A 0
                    Goto Death
                Death:
                    TNT1 A 0
                    BAL1 A 1 BRIGHT
                    Stop
                }
            }

            Actor TestRailWeaponNone : Weapon
            {
                Weapon.SlotNumber 4
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady
                    Loop
                Fire:
                    PISG A 1 A_RailAttack(10, 0, 0, none, none, RGF_SILENT|RGF_NOPIERCING, 0, "BulletPuff", 0, 0, 1024, 0, 1, 1.0, none, 0)
                    PISG A 4
                    Goto Ready
                Select:
                    PISG A 1 A_Raise
                    Loop
                Deselect:
                    PISG A 1 A_Lower
                    Loop
                }
            }

            Actor TestRailWeaponSpawnClass : Weapon
            {
                Weapon.SlotNumber 5
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady
                    Loop
                Fire:
                    PISG A 1 A_RailAttack(10, -5, 0, none, none, RGF_SILENT|RGF_NOPIERCING|RGF_EXPLICITANGLE, 0, "BulletPuff", 0, 0, 1024, 0, 1, 1.0, "TestRailTrailDot", 0)
                    PISG A 4
                    Goto Ready
                Select:
                    PISG A 1 A_Raise
                    Loop
                Deselect:
                    PISG A 1 A_Lower
                    Loop
                }
            }

            Actor TestRailWeaponColored : Weapon
            {
                Weapon.SlotNumber 6
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady
                    Loop
                Fire:
                    PISG A 1 A_RailAttack(10, 0, 0, "Red", "Yellow", RGF_SILENT|RGF_NOPIERCING, 0, "BulletPuff", 0, 0, 1024, 10, 1, 1.0, none, 0)
                    PISG A 4
                    Goto Ready
                Select:
                    PISG A 1 A_Raise
                    Loop
                Deselect:
                    PISG A 1 A_Lower
                    Loop
                }
            }
            """;

        void LoadDecorate(Helion.Resources.Archives.Collection.ArchiveCollection archives)
        {
            var spriteImg = new Helion.Graphics.Image(16, 16, Helion.Graphics.ImageType.Argb, (8, 8), Helion.Resources.ResourceNamespace.Sprites);
            spriteImg.Fill(Helion.Graphics.Color.Red);
            archives.ImageRetriever.Add("BAL1A0", Helion.Resources.ResourceNamespace.Sprites, spriteImg);
            archives.Definitions.Decorate.AddDecorateDefinitions(
                new InMemoryTextEntry("rail_trail_test.dec", decorate));
        }

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(RailAttackTrailHonorsSpawnClassColorNoneDurationAndNoPiercingEndpoint),
            w => w.Config.Game.AutoAim.Set(false, writeToConfig: false),
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: LoadDecorate);

        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        void Equip(string name)
        {
            var def = composer.GetByName(name)!;
            player.GiveItem(def, null);
            var wep = player.Inventory.Weapons.GetWeapon(name)!;
            player.Weapon = wep;
            player.AnimationWeapon = wep;
            player.PendingWeapon = null;
            wep.FrameState.SetState(player, wep.Definition, "Ready", warn: false);
        }

        // Place a Baron 160 units ahead so RGF_NOPIERCING rails stop on the Baron.
        var baronDef = composer.GetByName("BaronOfHell")!;
        Vec3D targetPos = player.Position + new Vec3D(Math.Cos(player.AngleRadians) * 160, Math.Sin(player.AngleRadians) * 160, 0);
        var baron = world.EntityManager.Create(baronDef, targetPos, 0, player.AngleRadians + Math.PI, 0, default)!;
        baron.Health = 1000;
        player.PitchRadians = 0;

        // 1. color1=none, color2=none, spawnclass=none -> deals damage, draws neither GL tracer nor particles.
        Equip("TestRailWeaponNone");
        player.TickCommand.Clear();
        player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
        world.Tick();

        baron.Health.Should().BeLessThan(1000, "invisible rail attack must still hit and damage target");
        player.Tracers.Tracers.Count.Should().Be(0, "none/none/none must not draw a fallback blue GL rail line");
        world.Particles.ActiveParticles.Length.Should().Be(0, "none/none/none must not spawn trail particles");

        // 2. color1=none, color2=none, spawnclass=TestRailTrailDot -> spawns BAL1A0 particles stopping at Baron, no GL line.
        Equip("TestRailWeaponSpawnClass");
        player.TickCommand.Clear();
        player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
        world.Tick();

        player.Tracers.Tracers.Count.Should().Be(0, "spawnclass rail must suppress the fallback GL rail line");
        var particles = world.Particles.ActiveParticles;
        particles.Length.Should().BeGreaterThan(5, "spawnclass trail must emit textured particles along the ray");
        double maxDistFromPlayer = 0;
        double minDistFromPlayer = double.MaxValue;
        for (int i = 0; i < particles.Length; i++)
        {
            particles[i].TextureName.Should().Be("BAL1A0");
            particles[i].UseSpriteOffsets.Should().BeTrue(
                "rail spawnclass trail particles must preserve actor sprite offsets (e.g. CPSQB0's (0,0) offset matching ChexRifle's spawnofs_xy=-5)");
            double d = player.Position.XY.Distance(new Vec2D(particles[i].Position.X, particles[i].Position.Y));
            if (d > maxDistFromPlayer) maxDistFromPlayer = d;
            if (d < minDistFromPlayer) minDistFromPlayer = d;
        }
        minDistFromPlayer.Should().BeGreaterThanOrEqualTo(player.Radius - 1.0,
            "player rail trail must start forward of the player camera rather than clipping beside the player");
        maxDistFromPlayer.Should().BeLessThanOrEqualTo(160.0 + baron.Radius + 4.0,
            "RGF_NOPIERCING rail trail must stop at the hit Baron rather than continuing past it");

        // Lifetime is 1 tic: particles expire on next tick.
        player.TickCommand.Clear();
        world.Tick();
        world.Particles.ActiveParticles.Length.Should().Be(0, "1-tic spawnclass trail particles must expire on the next tick");

        // 3. Explicit color + duration=10 -> emits GL rail tracer with Ticks==10 stopping at Baron and starting forward of player.
        Equip("TestRailWeaponColored");
        player.TickCommand.Clear();
        player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
        world.Tick();

        player.Tracers.Tracers.Count.Should().Be(1);
        var tracer = player.Tracers.Tracers.First!.Value;
        tracer.Ticks.Should().Be(10, "explicit rail duration must be honored instead of hardcoded 35 tics");
        tracer.Segs.Count.Should().Be(1);
        double tracerStartDist = player.Position.XY.Distance(tracer.Segs[0].Start.XY);
        double tracerEndDist = player.Position.XY.Distance(tracer.Segs[0].End.XY);
        tracerStartDist.Should().BeGreaterThanOrEqualTo(player.Radius - 1.0);
        tracerEndDist.Should().BeLessThanOrEqualTo(160.0 + baron.Radius + 4.0);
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
