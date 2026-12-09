using System;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Resources.IWad;
using Helion.World.Cheats;
using Helion.World.Entities;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Xunit;

namespace Helion.Tests.Unit.GameAction;

[Collection("GameActions")]
public class PlaytestBotAiming
{
    private static SinglePlayerWorld LoadLosWorld()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/los.zip", "los.WAD", "MAP01",
            nameof(PlaytestBotAiming),
            w =>
            {
                w.Config.Game.AutoAim.Set(false);
                w.CheatManager.ActivateCheat(w.Player, CheatType.God);
            },
            IWadType.Doom2,
            cacheWorld: false);

        // Remove stock los.WAD sight markers so each test controls its exact single target
        for (var e = world.EntityManager.Head; e != null;)
        {
            var next = e.Next;
            if (!e.IsDisposed && !e.IsPlayer)
                e.Dispose();
            e = next;
        }

        return world;
    }

    private static void EquipWeaponOnly(SinglePlayerWorld world, string weaponName, string ammoName, int ammoAmount)
    {
        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        player.Inventory.Clear();
        var ammoDef = composer.GetByName(ammoName)!;
        player.GiveItem(ammoDef, null, pickupFlash: false, amount: ammoAmount);

        var weaponDef = composer.GetByName(weaponName)!;
        player.GiveWeapon(weaponDef, giveDefaultAmmo: false, autoSwitch: false);
        var w = player.Inventory.Weapons.GetWeapon(weaponName)!;
        player.ChangeWeapon(w);
        for (int i = 0; i < 40; i++)
        {
            world.Tick();
            if (ReferenceEquals(player.Weapon, w) && player.Weapon.ReadyState && player.PendingWeapon == null)
                break;
        }
    }

    private static Entity SpawnPinnedMonster(SinglePlayerWorld world, string actorName, Vec2D pos)
    {
        var def = world.EntityManager.DefinitionComposer.GetByName(actorName)!;
        var entity = world.EntityManager.Create(def, new Vec3D(pos.X, pos.Y, 0), 0.0, -Math.PI / 2.0, 0, default);
        GameActions.SetEntityPosition(world, entity, pos);
        entity.Velocity = Vec3D.Zero;
        return entity;
    }

    private static void StepBotPinned(SinglePlayerWorld world, PlaytestBot bot, Vec2D playerPin, Entity target, Vec2D targetPin)
    {
        var player = world.Player;
        var cmd = new TickCommand();
        bot.FillTickCommand(world, player, cmd);
        // Zero horizontal movement commands so we isolate aiming & firing geometry from walking/peeking
        cmd.ForwardMoveSpeed = 0;
        cmd.SideMoveSpeed = 0;
        world.SetTickCommand(player, cmd);
        world.Tick();

        GameActions.SetEntityPosition(world, player, playerPin);
        player.Velocity = Vec3D.Zero;
        if (!target.IsDisposed && !target.IsDead())
        {
            GameActions.SetEntityPosition(world, target, targetPin);
            target.Velocity = Vec3D.Zero;
        }
    }

    [Fact(DisplayName = "PlaytestBot occluded aiming targets exposed head over waist-high ledge without auto-aim")]
    public void OccludedAiming_LowerLedge_TargetsExposedHeadAndDamagesEnemy()
    {
        using var world = LoadLosWorld();
        var barrier = GameActions.GetSectorByTag(world, 3);
        barrier.Floor.SetZ(39);
        barrier.Ceiling.SetZ(128);

        var playerPin = new Vec2D(-96, -320);
        var targetPin = new Vec2D(-96, -128);
        GameActions.SetEntityPosition(world, world.Player, playerPin);
        world.Player.AngleRadians = Math.PI / 2.0;
        world.Player.PitchRadians = 0;
        EquipWeaponOnly(world, "Chaingun", "Clip", 100);

        var baron = SpawnPinnedMonster(world, "BaronOfHell", targetPin);
        int startHealth = baron.Health;

        var bot = new PlaytestBot();
        bool sawPartialHeadAim = false;
        double maxAimZ = double.NegativeInfinity;
        double maxPitch = double.NegativeInfinity;

        for (int t = 0; t < 45; t++)
        {
            StepBotPinned(world, bot, playerPin, baron, targetPin);
            if (bot.CurrentTargetHasClearShot)
            {
                maxAimZ = Math.Max(maxAimZ, bot.CurrentAimPoint.Z);
                maxPitch = Math.Max(maxPitch, world.Player.PitchRadians);
                if (bot.CurrentAimIsPartialOcclusion && bot.CurrentAimPoint.Z > baron.Position.Z + baron.Height * 0.70)
                    sawPartialHeadAim = true;
            }
        }

        sawPartialHeadAim.Should().BeTrue(
            $"bot should shift aim up onto Baron's exposed head over the 39u ledge (maxAimZ={maxAimZ:F1}, maxPitch={maxPitch:F3})");
        maxPitch.Should().BeGreaterThan(0.04, "bot should pitch upward from muzzle to clear the 39u ledge");
        baron.Health.Should().BeLessThan(startHealth, "hitscan shots aimed at the exposed head should clear the ledge and damage the enemy");
    }

    [Fact(DisplayName = "PlaytestBot occluded aiming targets exposed legs under low ceiling overhang without auto-aim")]
    public void OccludedAiming_LowCeiling_TargetsExposedLegsAndDamagesEnemy()
    {
        using var world = LoadLosWorld();
        var overhang = GameActions.GetSectorByTag(world, 3);
        overhang.Floor.SetZ(0);
        overhang.Ceiling.SetZ(30);

        var playerPin = new Vec2D(-96, -320);
        var targetPin = new Vec2D(-96, -128);
        GameActions.SetEntityPosition(world, world.Player, playerPin);
        world.Player.AngleRadians = Math.PI / 2.0;
        world.Player.PitchRadians = 0;
        EquipWeaponOnly(world, "Chaingun", "Clip", 100);

        var baron = SpawnPinnedMonster(world, "BaronOfHell", targetPin);
        int startHealth = baron.Health;

        var bot = new PlaytestBot();
        bool sawPartialLegAim = false;
        double minAimZ = double.PositiveInfinity;
        double minPitch = double.PositiveInfinity;

        for (int t = 0; t < 45; t++)
        {
            StepBotPinned(world, bot, playerPin, baron, targetPin);
            if (bot.CurrentTargetHasClearShot)
            {
                minAimZ = Math.Min(minAimZ, bot.CurrentAimPoint.Z);
                minPitch = Math.Min(minPitch, world.Player.PitchRadians);
                if (bot.CurrentAimIsPartialOcclusion && bot.CurrentAimPoint.Z < baron.Position.Z + baron.Height * 0.35)
                    sawPartialLegAim = true;
            }
        }

        sawPartialLegAim.Should().BeTrue(
            $"bot should shift aim down onto Baron's exposed legs under the 30u ceiling overhang (minAimZ={minAimZ:F1}, minPitch={minPitch:F3})");
        minPitch.Should().BeLessThan(-0.04, "bot should pitch downward from muzzle to shoot under the 30u overhang");
        baron.Health.Should().BeLessThan(startHealth, "hitscan shots aimed at the exposed legs should pass under the overhang and damage the enemy");
    }

    [Fact(DisplayName = "PlaytestBot occluded aiming detects and shoots wide enemy exposed flank around pillar")]
    public void OccludedAiming_HorizontalPillar_TargetsWideEnemyFlank()
    {
        using var world = LoadLosWorld();

        // One-sided wall in los.WAD blocks straight North from (-368, -320) to (-416, -64)
        // while leaving the SpiderMastermind's (Radius=128) right flank exposed past the corner.
        var playerPin = new Vec2D(-368, -320);
        var targetPin = new Vec2D(-416, -64);
        GameActions.SetEntityPosition(world, world.Player, playerPin);
        world.Player.AngleRadians = Math.PI / 2.0;
        world.Player.PitchRadians = 0;
        EquipWeaponOnly(world, "Chaingun", "Clip", 100);

        var spider = SpawnPinnedMonster(world, "SpiderMastermind", targetPin);
        int startHealth = spider.Health;
        world.CheckLineOfSight(world.Player, spider).Should().BeFalse(
            "SpiderMastermind center XY should be occluded behind the one-sided wall");

        var bot = new PlaytestBot();
        bool sawFlankAim = false;
        double maxAimX = double.NegativeInfinity;

        for (int t = 0; t < 50; t++)
        {
            StepBotPinned(world, bot, playerPin, spider, targetPin);
            if (bot.CurrentTargetHasClearShot)
            {
                maxAimX = Math.Max(maxAimX, bot.CurrentAimPoint.X);
                if (bot.CurrentAimIsPartialOcclusion && bot.CurrentAimPoint.X > spider.Position.X + 25.0)
                    sawFlankAim = true;
            }
        }

        sawFlankAim.Should().BeTrue(
            $"bot should aim laterally onto SpiderMastermind's exposed right flank past the wall (maxAimX={maxAimX:F1}, centerX={spider.Position.X:F1})");
        spider.Health.Should().BeLessThan(startHealth, "bullets aimed at the exposed flank should damage the SpiderMastermind instead of hitting the wall");
    }

    [Fact(DisplayName = "PlaytestBot holds fire and conserves bullets and cells when muzzle or projectile corridor is occluded")]
    public void OccludedAiming_MuzzleBlockedAndTightProjectileCorridor_HoldsFireAndConservesAmmo()
    {
        // Part A: Eye height (42u) can see top of Imp (56u) over 45u ledge, but muzzle (32u) cannot clear it!
        using (var world = LoadLosWorld())
        {
            var barrier = GameActions.GetSectorByTag(world, 3);
            barrier.Floor.SetZ(45);
            barrier.Ceiling.SetZ(128);

            var playerPin = new Vec2D(-96, -320);
            var targetPin = new Vec2D(-96, -128);
            GameActions.SetEntityPosition(world, world.Player, playerPin);
            world.Player.AngleRadians = Math.PI / 2.0;
            world.Player.PitchRadians = 0;
            EquipWeaponOnly(world, "Chaingun", "Clip", 100);

            var imp = SpawnPinnedMonster(world, "DoomImp", targetPin);
            world.CheckLineOfSight(world.Player, imp).Should().BeTrue(
                "player eye height should still see the Imp over the 45u parapet");

            var bot = new PlaytestBot();
            for (int t = 0; t < 25; t++)
            {
                StepBotPinned(world, bot, playerPin, imp, targetPin);
                bot.CurrentTargetHasClearShot.Should().BeFalse("muzzle at Z=32 cannot clear the 45u parapet to hit the 56u Imp");
            }

            world.Player.Inventory.Amount("Clip").Should().Be(100,
                "bot must hold fire and waste zero bullets when muzzle shot is occluded by the parapet");
        }

        // Part B: 6u vertical slit [29, 35] lets hitscan pass but blocks PlasmaBall (Height=8) vertical corridor whiskers!
        using (var world = LoadLosWorld())
        {
            var slit = GameActions.GetSectorByTag(world, 3);
            slit.Floor.SetZ(29);
            slit.Ceiling.SetZ(35);

            var playerPin = new Vec2D(-96, -320);
            var targetPin = new Vec2D(-96, -128);
            GameActions.SetEntityPosition(world, world.Player, playerPin);
            world.Player.AngleRadians = Math.PI / 2.0;
            world.Player.PitchRadians = 0;
            EquipWeaponOnly(world, "PlasmaRifle", "Cell", 100);

            var imp = SpawnPinnedMonster(world, "DoomImp", targetPin);
            var bot = new PlaytestBot();
            for (int t = 0; t < 25; t++)
            {
                StepBotPinned(world, bot, playerPin, imp, targetPin);
                bot.CurrentTargetHasClearShot.Should().BeFalse("PlasmaBall vertical corridor cannot clear a 6u slit [29, 35]");
            }

            world.Player.Inventory.Amount("Cell").Should().Be(100,
                "bot must hold fire and conserve plasma cells when the projectile corridor clips tight cover");
        }
    }

    [Fact(DisplayName = "PendingWeapon is preserved against FireWeapon out-of-ammo auto-switch and PlaytestBot weapon switching")]
    public void PendingWeapon_NotOverwrittenByFireWeaponOrPlaytestBot()
    {
        using var world = LoadLosWorld();
        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        player.Inventory.Clear();
        player.GiveItem(composer.GetByName("Shell")!, null, pickupFlash: false, amount: 20);
        player.GiveWeapon(composer.GetByName("Shotgun")!, giveDefaultAmmo: false, autoSwitch: false);
        player.GiveWeapon(composer.GetByName("Chainsaw")!, giveDefaultAmmo: false, autoSwitch: false);
        player.GiveWeapon(composer.GetByName("PlasmaRifle")!, giveDefaultAmmo: false, autoSwitch: false);

        var plasma = player.Inventory.Weapons.GetWeapon("PlasmaRifle")!;
        var chainsaw = player.Inventory.Weapons.GetWeapon("Chainsaw")!;

        // Put PlasmaRifle in hand with 0 cells and simulate script-queued PendingWeapon = Chainsaw (like A_SelectWeapon("GloryFist"))
        player.Weapon = plasma;
        player.AnimationWeapon = plasma;
        plasma.ReadyToFire = true;
        player.PendingWeapon = chainsaw;

        // FireWeapon with 0 cells must NOT overwrite PendingWeapon with Shotgun!
        player.FireWeapon().Should().BeFalse();
        player.PendingWeapon.Should().BeSameAs(chainsaw, "FireWeapon must not overwrite an already-pending weapon switch");

        // PlaytestBot.Tick must NOT emit weapon-slot switches while PendingWeapon is active!
        var bot = new PlaytestBot();
        var cmd = new TickCommand();
        bot.FillTickCommand(world, player, cmd);
        cmd.Has(TickCommands.WeaponSlot1).Should().BeFalse();
        cmd.Has(TickCommands.WeaponSlot2).Should().BeFalse();
        cmd.Has(TickCommands.WeaponSlot3).Should().BeFalse();
        cmd.Has(TickCommands.WeaponSlot4).Should().BeFalse();
        cmd.Has(TickCommands.WeaponSlot5).Should().BeFalse();
        cmd.Has(TickCommands.WeaponSlot6).Should().BeFalse();
        cmd.Has(TickCommands.WeaponSlot7).Should().BeFalse();
        cmd.Has(TickCommands.NextWeapon).Should().BeFalse();
        player.PendingWeapon.Should().BeSameAs(chainsaw);
    }

    [Fact(DisplayName = "PlaytestBot camera interpolates across sub-tick frames and visually damps rotational jitter without altering gameplay angles")]
    public void PlaytestBot_CameraInterpolationAndVisualSmoothing_SmoothsJitterWithoutAffectingGameplayAngles()
    {
        using var world = LoadLosWorld();
        var player = world.Player;

        // Default human low-latency setting: mouse.interpolate = false!
        world.Config.Mouse.Interpolate.Set(false);
        world.Config.Render.MaxFPS.Set(0);
        world.PlaytestBot = new PlaytestBot();

        player.AngleRadians = 1.0;
        player.PitchRadians = 0.0;
        player.ResetInterpolation();
        world.Tick();

        // 1. Sub-tick high-FPS interpolation during a steady bot turn (cmd.MouseAngle / cmd.MousePitch)
        var cmd = new TickCommand();
        cmd.MouseAngle = 0.20;
        cmd.MousePitch = 0.08;
        world.SetTickCommand(player, cmd);
        world.Tick();

        var cam0 = player.GetCamera(0.0);
        float yaw0 = cam0.YawRadians;
        float pitch0 = cam0.PitchRadians;
        float yaw25 = player.GetCamera(0.25).YawRadians;
        float yaw50 = player.GetCamera(0.50).YawRadians;
        var cam75 = player.GetCamera(0.75);
        float yaw75 = cam75.YawRadians;

        // Re-check idempotency: second GetCamera call at exact same (Gametick, t) must return identical orientation
        var cam75Again = player.GetCamera(0.75);
        cam75Again.YawRadians.Should().Be(yaw75, "duplicate GetCamera calls within the same render frame (world + HUD) must be idempotent");
        cam75Again.PitchRadians.Should().Be(cam75.PitchRadians);
        (yaw25 - yaw0).Should().BeGreaterThan(0.005f, "bot camera yaw must smoothly interpolate across sub-tick frames even when mouse.interpolate is false");
        (yaw50 - yaw25).Should().BeGreaterThan(0.01f);
        (yaw75 - yaw50).Should().BeGreaterThan(0.01f);
        (cam75Again.PitchRadians - pitch0).Should().BeGreaterThan(0.005f, "bot camera pitch must smoothly interpolate across sub-tick frames");

        // Sustained deliberate turn: One-Euro speed adaptation must keep visual lag tight
        for (int s = 0; s < 4; s++)
        {
            cmd.Clear();
            cmd.MouseAngle = 0.20;
            world.SetTickCommand(player, cmd);
            world.Tick();
            foreach (double frac in new[] { 0.25, 0.50, 0.75, 1.0 })
                _ = player.GetCamera(frac);
        }
        Math.Abs(player.GetCamera(1.0).YawRadians - (float)Helion.Util.MathHelper.GetPositiveAngle(player.AngleRadians)).Should().BeLessThan(0.12f,
            "deliberate sustained turns must track tightly without sluggish lag");

        // 2. Alternating tick-to-tick micro-jitter (+0.16 / -0.16 rad) is visually attenuated while gameplay AngleRadians stays exact
        player.AngleRadians = 1.5;
        player.PitchRadians = 0.0;
        player.ResetInterpolation();
        world.Tick();
        _ = player.GetCamera(0.0);

        double rawMin = double.MaxValue, rawMax = double.MinValue;
        double visMin = double.MaxValue, visMax = double.MinValue;
        for (int i = 0; i < 16; i++)
        {
            double delta = (i & 1) == 0 ? 0.16 : -0.16;
            double expectedGameplayYaw = player.AngleRadians + delta;
            cmd.Clear();
            cmd.MouseAngle = delta;
            world.SetTickCommand(player, cmd);
            world.Tick();

            // Gameplay angle must remain 100% exact (zero movement/aiming/steering impairment)
            double normActual = Helion.Util.MathHelper.GetPositiveAngle(player.AngleRadians);
            double normExpected = Helion.Util.MathHelper.GetPositiveAngle(expectedGameplayYaw);
            normActual.Should().BeApproximately(normExpected, 1e-6);

            if (i >= 4)
            {
                rawMin = Math.Min(rawMin, normActual);
                rawMax = Math.Max(rawMax, normActual);
            }

            foreach (double frac in new[] { 0.25, 0.50, 0.75, 1.0 })
            {
                double visYaw = player.GetCamera(frac).YawRadians;
                if (i >= 4)
                {
                    visMin = Math.Min(visMin, visYaw);
                    visMax = Math.Max(visMax, visYaw);
                }
            }
        }

        double rawSwing = rawMax - rawMin;
        double visSwing = visMax - visMin;
        rawSwing.Should().BeApproximately(0.16, 1e-3);
        visSwing.Should().BeLessThan(rawSwing * 0.55, $"visual One-Euro camera filter must attenuate high-frequency rotational jitter (raw={rawSwing:F3}, vis={visSwing:F3})");

        // 3. Large target-switch angle jump (> 45 deg) snaps cleanly without swimming
        cmd.Clear();
        cmd.MouseAngle = 1.1; // ~63 deg jump
        world.SetTickCommand(player, cmd);
        world.Tick();
        float snappedYaw = player.GetCamera(1.0).YawRadians;
        float expectedSnappedYaw = (float)Helion.Util.MathHelper.GetPositiveAngle(player.AngleRadians);
        Math.Abs(snappedYaw - expectedSnappedYaw).Should().BeLessThan(0.02f, "large target-to-target angle jumps must snap cleanly without lag");
    }

    [Fact(DisplayName = "PlaytestBot persists session upgrade state and exports autosave & stats telemetry for checkpoint resume")]
    public void PlaytestBot_SessionPersistenceAndAutoSaveTelemetry_RoundTripCleanly()
    {
        string tempAssistDir = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "helion_bot_session_test_" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempAssistDir);
        try
        {
            // 1. Seed a bot_session.json (simulating a saved checkpoint's session state) and verify cold-start hydration
            string sessionPath = System.IO.Path.Combine(tempAssistDir, "bot_session.json");
            const string seededSession = """
                {
                  "version": 1,
                  "totalPurchases": 7,
                  "lastPurchasedLabel": "Doom Blade Upgrade (5 Power Nodes)",
                  "ownsBladeUpgrade": true,
                  "ownsShoulderEquipment": true,
                  "ownsHookEquipment": true,
                  "ownsDashUpgrade": true,
                  "purchasedStoreCommands": ["buy_blade", "buy_dash", "buy_magnet"],
                  "disabledStoreMenus": ["P2Wmenu"],
                  "unlockedAltKeywords": ["pistol"],
                  "unlockedAmmoKeywords": ["shotgun"],
                  "altTransformedWeapons": ["DualPistol"]
                }
                """;
            System.IO.File.WriteAllText(sessionPath, seededSession);

            using var world = LoadLosWorld();
            var player = world.Player;
            var bot = new PlaytestBot { AssistDirectory = tempAssistDir };
            world.PlaytestBot = bot;

            var cmd = new TickCommand();
            bot.FillTickCommand(world, player, cmd);
            world.SetTickCommand(player, cmd);
            world.Tick();

            bot.ModPurchasesCount.Should().Be(7);
            bot.LastPurchasedItem.Should().Be("Doom Blade Upgrade (5 Power Nodes)");
            bot.OwnedStoreUpgradesCount.Should().Be(3);
            bot.OwnsBladeUpgrade.Should().BeTrue();
            bot.OwnsShoulderEquipment.Should().BeTrue();
            bot.OwnsHookEquipment.Should().BeTrue();
            bot.OwnsDashUpgrade.Should().BeTrue();

            // 2. NotifySaveCompleted immediately flushes lastSaveFile/lastSaveMap + full run metrics into bot_state.json
            bot.NotifySaveCompleted("autosave0.hsg", world.MapName);
            bot.FillTickCommand(world, player, cmd);
            world.SetTickCommand(player, cmd);
            world.Tick();

            string statePath = System.IO.Path.Combine(tempAssistDir, "bot_state.json");
            System.IO.File.Exists(statePath).Should().BeTrue("PlaytestBot must flush bot_state.json immediately upon autosave completion");
            using (var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(statePath)))
            {
                var root = doc.RootElement;
                root.GetProperty("lastSaveFile").GetString().Should().Be("autosave0.hsg");
                root.GetProperty("lastSaveMap").GetString().Should().Be(world.MapName);
                root.GetProperty("levelSeconds").GetDouble().Should().BeGreaterThanOrEqualTo(0.0);
                root.GetProperty("weaponsCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
                root.GetProperty("ammoTotal").GetInt32().Should().BeGreaterThanOrEqualTo(0);
                root.GetProperty("upgradesOwned").GetInt32().Should().Be(3);
                root.GetProperty("purchases").GetInt32().Should().Be(7);
                root.GetProperty("deaths").GetInt32().Should().Be(0);
            }

            // 3. Re-save session to a second file and verify a fresh PlaytestBot restores every field identically
            string roundTripPath = System.IO.Path.Combine(tempAssistDir, "roundtrip_session.json");
            bot.SaveSessionState(roundTripPath);
            var restoredBot = new PlaytestBot();
            restoredBot.TryLoadSessionState(roundTripPath).Should().BeTrue();
            restoredBot.ModPurchasesCount.Should().Be(7);
            restoredBot.LastPurchasedItem.Should().Be("Doom Blade Upgrade (5 Power Nodes)");
            restoredBot.OwnedStoreUpgradesCount.Should().Be(3);
            restoredBot.OwnsBladeUpgrade.Should().BeTrue();
            restoredBot.OwnsShoulderEquipment.Should().BeTrue();
            restoredBot.OwnsHookEquipment.Should().BeTrue();
            restoredBot.OwnsDashUpgrade.Should().BeTrue();
        }
        finally
        {
            if (System.IO.Directory.Exists(tempAssistDir))
                System.IO.Directory.Delete(tempAssistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "PlaytestBot nudges and collects pickups stacked on the exact player start tile instead of deadlocking at zero distance")]
    public void ZeroDistanceStackedPickup_NudgesAndCollectsImmediately()
    {
        using var world = LoadLosWorld();
        var player = world.Player;
        var chaingunDef = world.EntityManager.DefinitionComposer.GetByName("Chaingun")!;
        chaingunDef.Should().NotBeNull();

        // Spawn a weapon pickup at the exact same (X, Y, Z) as the player (common slaughtermap start-tile stack)
        var stackedWeapon = world.EntityManager.Create(chaingunDef, player.Position, 0.0, 0.0, 0, default)!;
        stackedWeapon.Should().NotBeNull();
        player.Inventory.Weapons.OwnsWeapon(chaingunDef).Should().BeFalse();

        var bot = new PlaytestBot();
        for (int t = 0; t < 10 && !stackedWeapon.IsDisposed; t++)
        {
            var cmd = new TickCommand();
            bot.FillTickCommand(world, player, cmd);
            world.SetTickCommand(player, cmd);
            world.Tick();
        }

        stackedWeapon.IsDisposed.Should().BeTrue(
            "PlaytestBot must nudge out of zero-distance overlap so PhysicsManager triggers Touch on start-tile pickups");
        player.Inventory.Weapons.OwnsWeapon(chaingunDef).Should().BeTrue();
    }
}
