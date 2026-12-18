using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Geometry.Vectors;
using Helion.Layer.Worlds;
using Helion.Maps.Bsp.Zdbsp;
using Helion.Resources;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Resources.Models;
using Helion.Tests.Unit.GameAction;
using Helion.Tests.Unit.ZScript;
using Helion.Util;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler;
using Helion.ZScript.Runtime;
using NLog;
using NLog.Config;
using NLog.Targets;
using Xunit;
using Xunit.Abstractions;

namespace Helion.Tests.Unit.ZDoom;

[Collection("GameActions")]
public class ProjectBrutalityCompatibilityTests(ITestOutputHelper output)
{
    private sealed class RecordingScreenDrawer : IZScriptScreenDrawer
    {
        public int Width => 1280;
        public int Height => 720;
        public int DrawCalls { get; private set; }

        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height) => DrawCalls++;
        public void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255) => DrawCalls++;
        public void DrawText(string fontName, int translationColor, double x, double y, string text) => DrawCalls++;
        public void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options) => DrawCalls++;
        public void DrawTexture(int textureIndex, double x, double y) => DrawCalls++;
        public void DrawTexture(int textureIndex, double x, double y, in ZScriptDrawOptions options) => DrawCalls++;
        public void DrawShape(int textureIndex, ZScriptShape2D shape, in ZScriptDrawOptions options) => DrawCalls++;
    }

    private static bool TryLoadProjectBrutalityMap(
        string mapName,
        out ArchiveCollection? archives,
        out GlobalData? globalData,
        out SinglePlayerWorld? world)
    {
        archives = null;
        globalData = null;
        world = null;

        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pbPath == null || doom2Path == null)
            return false;

        var config = WorldAllocator.CreateConfig();
        archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };

        archives.Load([pbPath], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
        var map = archives.FindMap(mapName) ?? throw new Exception($"Failed to load {mapName}");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, mapName, out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        globalData = new GlobalData();
        world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(12345), unitTest: true)
            ?? throw new Exception($"Failed to create {mapName} world");
        world.Start(null);
        world.Finalize(false);
        return true;
    }

    [Fact(DisplayName = "Wavefront OBJ parser parses quads, normals, UVs, multi-material surfaces, and GZDoom Y-up -> Z-up axes")]
    public void ObjModelParserParsesUnitCubeAndQuadsCleanly()
    {
        const string obj = """
            # Test unit cube
            o UnitCube
            v 0.5 0.5 -0.5
            v 0.5 -0.5 -0.5
            v 0.5 0.5 0.5
            v 0.5 -0.5 0.5
            v -0.5 0.5 -0.5
            v -0.5 -0.5 -0.5
            v -0.5 0.5 0.5
            v -0.5 -0.5 0.5
            vn 0 1 0
            vn 0 0 1
            vt 1.0 0.0
            vt 1.0 1.0
            vt 0.0 1.0
            vt 0.0 0.0
            usemtl UNKNA0
            f 1/1/1 5/2/1 7/3/1 3/4/1
            f 4/1/2 3/2/2 7/3/2 8/4/2
            """;

        var model = ObjModelParser.Parse(Encoding.UTF8.GetBytes(obj), "unitcube.obj");
        model.Should().NotBeNull();
        model!.FrameCount.Should().Be(1);
        model.Surfaces.Should().HaveCount(1);
        model.Surfaces[0].DefaultSkin.Should().Be("UNKNA0");
        var frame = model.Surfaces[0].GetFrame(0);
        // 2 quads -> 4 triangles -> 12 indices
        frame.Indices.Should().HaveCount(12);
        frame.Vertices.Length.Should().BeGreaterThanOrEqualTo(6);
        // Verify Y-up -> Z-up mapping: v=(0.5, 0.5, -0.5) -> (0.5, 0.5, 0.5)
        model.BoundsMax.Z.Should().BeApproximately(0.5f, 1e-4f);
        model.BoundsMin.Z.Should().BeApproximately(-0.5f, 1e-4f);
    }

    [Fact(DisplayName = "TRNSLATE parser parses index ranges, desaturated float RGB ranges, and comments")]
    public void TrnslateDefinitionParsesNamedAndDesaturatedTranslations()
    {
        const string lump = """
            // Named translations
            Green = "0:255=%[0,0,0]:[0,1,0]"
            FreezeDeath = "0:255=%[0,0,0]:[0.5,0.8,0.95]"
            PB_TRNSLATE_BloodGreen = "168:191=112:127", "16:47=123:127"
            darkenwep = "0:255=%[0.1,0.1,0.1]:[0.15,0.15,0.15]"//"commented"
            """;

        var trnslate = new TrnslateDefinition();
        trnslate.Parse(lump);

        trnslate.Translations.Should().ContainKey("Green");
        trnslate.Translations.Should().ContainKey("FreezeDeath");
        trnslate.Translations.Should().ContainKey("PB_TRNSLATE_BloodGreen");
        trnslate.Translations["PB_TRNSLATE_BloodGreen"].Should().Equal("168:191=112:127", "16:47=123:127");
        trnslate.Translations.Should().ContainKey("darkenwep");
        trnslate.Translations["darkenwep"].Should().Equal("0:255=%[0.1,0.1,0.1]:[0.15,0.15,0.15]");
    }

    [Fact(DisplayName = "Project Brutality 0.4.1 DECORATE parses all included actor files cleanly")]
    public void ProjectBrutalityDecorateParsesAllFilesCleanly()
    {
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        if (pbPath == null)
            return;

        using var pk3 = new Helion.Resources.Archives.PK3(new EntryPath(pbPath), new IndexGenerator());
        var rootDecorate = pk3.Entries.FirstOrDefault(e => e.Path.FullPath.Equals("DECORATE", StringComparison.OrdinalIgnoreCase));
        rootDecorate.Should().NotBeNull("Root DECORATE entry must exist after single-root unwrapping");

        var byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in pk3.Entries)
            byPath[e.Path.FullPath.Replace('\\', '/')] = e;

        var memoryTarget = new MemoryTarget("pb041_dec") { Layout = "${level:uppercase=true}|${message}" };
        var oldConfig = LogManager.Configuration;
        var logConfig = oldConfig ?? new LoggingConfiguration();
        logConfig.AddTarget(memoryTarget);
        var rule = new LoggingRule("*", LogLevel.Error, memoryTarget);
        logConfig.LoggingRules.Add(rule);
        LogManager.Configuration = logConfig;

        try
        {
            var parser = new Helion.Resources.Definitions.Decorate.Parser.DecorateParser("DECORATE", includePath =>
            {
                string norm = includePath.Replace('\\', '/').TrimStart('/');
                return byPath.TryGetValue(norm, out var entry) ? entry.ReadDataAsString() : null;
            });

            bool ok = parser.Parse(rootDecorate!.ReadDataAsString());
            output.WriteLine($"DECORATE parse ok={ok}, actors={parser.ActorDefinitions.Count}, errors={memoryTarget.Logs.Count}");
            foreach (var err in memoryTarget.Logs.Take(30))
                output.WriteLine($"  DEC ERR: {err}");

            ok.Should().BeTrue("Project Brutality DECORATE must parse cleanly without aborting");
            parser.ActorDefinitions.Count.Should().BeGreaterThan(3000);
        }
        finally
        {
            if (oldConfig != null)
            {
                oldConfig.LoggingRules.Remove(rule);
                oldConfig.RemoveTarget("pb041_dec");
                LogManager.Configuration = oldConfig;
            }
        }
    }

    [Fact(DisplayName = "Project Brutality 0.4.1 unwraps archive, compiles ZScript with 0 errors, composes DECORATE/ZMAPINFO/MODELS/TRNSLATE, and boots MAP01 cleanly")]
    public void ProjectBrutalityLoadsAllSubsystemsWithZeroZScriptErrorsAndBootsMap01()
    {
        var memoryTarget = new MemoryTarget("pb041_load") { Layout = "${level:uppercase=true}|${logger}|${message}" };
        var oldConfig = LogManager.Configuration;
        var logConfig = oldConfig ?? new LoggingConfiguration();
        logConfig.AddTarget(memoryTarget);
        var rule = new LoggingRule("*", LogLevel.Warn, memoryTarget);
        logConfig.LoggingRules.Add(rule);
        LogManager.Configuration = logConfig;

        ArchiveCollection? archives = null;
        SinglePlayerWorld? world = null;
        try
        {
            if (!TryLoadProjectBrutalityMap("MAP01", out archives, out _, out world))
            {
                output.WriteLine("Skipping: Wads/Project_Brutality-0.4.1.zip or Wads/doom2.wad not present.");
                return;
            }

            // 1. ZScript compilation: 0 errors, full class hierarchy compiled
            var zsProg = archives!.Definitions.ZScriptProgram;
            zsProg.Should().NotBeNull();
            var zsErrors = zsProg!.Diagnostics.Where(d => d.Severity == ZScriptDiagnosticSeverity.Error).ToList();
            if (zsErrors.Count > 0)
            {
                foreach (var err in zsErrors.Take(20))
                    output.WriteLine($"ZScript Error: {err}");
            }
            zsErrors.Should().BeEmpty("Project Brutality 0.4.1 ZScript must compile with zero errors");
            zsProg.Classes.Count.Should().BeGreaterThan(1400);

            // 2. ZMAPINFO GameInfo & DoomEdNums
            var mapInfoDef = archives.Definitions.MapInfoDefinition;
            mapInfoDef.GameDefinition.PlayerClasses.Should().Contain(c => c.Equals("PB_PlayerPrawn", StringComparison.OrdinalIgnoreCase));
            mapInfoDef.GameDefinition.StatusBarClass.Should().BeEquivalentTo("PB_Hud_ZS");
            mapInfoDef.GameDefinition.EventHandlers.Count.Should().BeGreaterThanOrEqualTo(18);
            mapInfoDef.DoomEdNums.Count.Should().BeGreaterThanOrEqualTo(120);
            archives.EntityDefinitionComposer.GetByID(23038)?.Name.Should().BeEquivalentTo("PB_Shotgun");
            archives.EntityDefinitionComposer.GetByID(23062)?.Name.Should().BeEquivalentTo("PB_Zombieman");

            // 3. ZScript-before-DECORATE cross-inheritance (DECORATE actors inheriting from ZScript classes)
            var highCalMag = archives.EntityDefinitionComposer.GetByExactName("PB_HighCalMag");
            highCalMag.Should().NotBeNull("DECORATE actor PB_HighCalMag inheriting from ZScript PB_WeaponAmmo must compose");
            highCalMag!.ScriptClass.Should().NotBeNull();
            var pbShotgun = archives.EntityDefinitionComposer.GetByExactName("PB_Shotgun");
            pbShotgun.Should().NotBeNull();
            pbShotgun!.ScriptClass.Should().NotBeNull();

            // 4. Models (.md3 + .obj) and TRNSLATE named translations
            archives.Models.HasAnyModels.Should().BeTrue("MODELDEF .md3 and .obj models should load");
            archives.Models.ModelFileCount.Should().BeGreaterThan(10);
            archives.Definitions.NamedTranslations.Should().ContainKey("PB_TRNSLATE_BloodGreen");
            archives.Definitions.NamedTranslations.Should().ContainKey("PB_TRNSLATE_BloodBlue");
            archives.Definitions.NamedTranslations.Should().ContainKey("FreezeDeath");

            // 5. Player spawned as PB_PlayerPrawn with weapons and ZScript runtime active
            var player = world!.Player;
            player.Should().NotBeNull();
            player.Definition.Name.Should().BeEquivalentTo("PB_PlayerPrawn");
            world.ZScriptRuntime.Should().NotBeNull();
            world.ZScriptRuntime!.Events.HasHandlers.Should().BeTrue();

            // 6. Tick 260 tics (~7.4s so 208-tic HelmetAnimation completes, drops sae_extcam, and PB_Hud_ZS visor fades in) + render HUD
            var drawer = new RecordingScreenDrawer();
            for (int t = 0; t < 260; t++)
            {
                player.TickCommand.Clear();
                world.Tick();
                if (t % 10 == 0)
                {
                    world.ZScriptRuntime.RenderUnderlay(drawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player);
                    world.ZScriptRuntime.RenderOverlay(drawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player);
                }
            }

            output.WriteLine($"PB MAP01 Boot OK: {zsProg.Classes.Count} ZScript classes, {archives.EntityDefinitionComposer.GetEntityDefinitions().Count} entity defs, {archives.Models.ModelFileCount} 3D models, {archives.Definitions.NamedTranslations.Count} TRNSLATE tables, HUD+Overlay draw calls={drawer.DrawCalls}");
            var ownedWeapons = player.Inventory.Weapons.GetWeaponsInSelectionOrder().Select(w => w.Definition.Name).ToList();
            output.WriteLine($"Player class={player.Definition.Name}, HP={player.Health}, Weapon={player.Weapon?.Definition.Name ?? "none"}, OwnedWeapons=[{string.Join(", ", ownedWeapons)}]");
            if (memoryTarget.Logs.Count > 0)
            {
                output.WriteLine($"Early logs ({memoryTarget.Logs.Count}):");
                foreach (var l in memoryTarget.Logs.Take(15))
                    output.WriteLine($"  EARLY LOG: {l}");
            }

            // 7. Verify PB_Hud_ZS custom status bar layout, directory fonts (PBFONT/PBBOLD), and live HUD text/bars
            world.ZScriptRuntime.HasCustomStatusBar.Should().BeTrue("PB_Hud_ZS should be registered as an active custom ZScript status bar");
            var pbFont = archives.GetFont("PBFONT");
            pbFont.Should().NotBeNull("Unicode directory font fonts/PBFONT/ must load");
            pbFont!.LogicalMaxHeight.Should().BeInRange(16, 28);
            var pbBold = archives.GetFont("PBBOLD");
            pbBold.Should().NotBeNull("Unicode directory font fonts/PBBOLD/ must load");

            var hudProxy = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var hudDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(hudProxy, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(hudDrawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);

            var hudMdark = hudProxy.ImageDraws.FirstOrDefault(d => d.Image.Equals("HUDMDARK", StringComparison.OrdinalIgnoreCase));
            hudMdark.Image.Should().NotBeNull("Top-center visor HUDMDARK must be rendered");
            hudMdark.Box.Min.X.Should().BeLessThan(640);
            hudMdark.Box.Max.X.Should().BeGreaterThan(640, "HUDMDARK must be horizontally centered via default DI_ITEM_HCENTER");

            var barBack1 = hudProxy.ImageDraws.FirstOrDefault(d => d.Image.Equals("BARBACK1", StringComparison.OrdinalIgnoreCase));
            barBack1.Image.Should().NotBeNull("Health bar background BARBACK1 must be visible after helmet boot-up");
            barBack1.Box.Min.Y.Should().BeGreaterThan(550);
            barBack1.Box.Max.X.Should().BeLessThan(500);

            hudProxy.TextDraws.Should().Contain(t => t.Font.Equals("PBFONT", StringComparison.OrdinalIgnoreCase) && t.Text == "100",
                "Health readout must render in PBFONT after PB_Hud_ZS NewGame + Tick fade-in");
            hudProxy.TextDraws.Should().Contain(t => t.Font.Equals("PBFONT", StringComparison.OrdinalIgnoreCase) && t.Origin.X > 800,
                "Right-side ammo HUD readouts must render via GetCurrentAmmo() + BeginHUD auto-alignment");

            var vmAborts = memoryTarget.Logs
                .Where(l => l.Contains("ZScript", StringComparison.OrdinalIgnoreCase) &&
                            l.Contains("abort", StringComparison.OrdinalIgnoreCase) &&
                            !l.Contains("gb_VmAbortHandler", StringComparison.OrdinalIgnoreCase))
                .ToList();
            output.WriteLine($"Total logged warnings/errors during load+105 ticks: {memoryTarget.Logs.Count}, VM aborts: {vmAborts.Count}");
            foreach (var w in memoryTarget.Logs.Take(30))
                output.WriteLine($"  WARN: {w}");
            foreach (var ab in vmAborts.Take(25))
                output.WriteLine($"  VM ABORT: {ab}");

            var errorsOnly = memoryTarget.Logs.Where(l => l.StartsWith("ERROR|", StringComparison.Ordinal)).ToList();
            output.WriteLine($"Total ERROR logs: {errorsOnly.Count}");
            foreach (var err in errorsOnly.Take(25))
                output.WriteLine($"  LOG ERROR: {err}");

            archives.EntityDefinitionComposer.GetEntityDefinitions().Count.Should().BeGreaterThan(5000);
            player.Weapon.Should().NotBeNull("PB_PlayerPrawn should spawn with an active starting weapon");
            vmAborts.Should().BeEmpty("MAP01 boot and 3 seconds of gameplay should have zero ZScript VM aborts");
            errorsOnly.Should().BeEmpty("All PB 0.4.1 lumps (DECORATE/ZScript/TEXTURES/ANIMDEFS/SNDINFO/MODELDEF/TRNSLATE) should parse cleanly with zero ERROR logs");
            memoryTarget.Logs.Should().BeEmpty("Project Brutality 0.4.1 should compile, load, and run MAP01 with zero warnings or errors");
            player.IsDead().Should().BeFalse();

            // 8. Phase 2 gameplay verification: PB monsters, KEYCONF default binds, multi-layer overlays, Kick, Dash, Gearbox wheel
            // 8a. Verify KEYCONF default binds apply G/+User1, F/+User2, Alt/+User3 (coexisting with Strafe), Q/+User4, and R/+Reload
            world.Config.Keys.SetInitialDefaultKeyBindings();
            archives.Definitions.KeyConf.ApplyDefaultBinds(world.Config.Keys, _ => true);
            var effectiveBinds = world.Config.Keys.GetEffectiveKeyMapping();
            effectiveBinds.Should().Contain(b => b.Key == Helion.Window.Input.Key.G && b.Command.Equals("+User1", StringComparison.OrdinalIgnoreCase));
            effectiveBinds.Should().Contain(b => b.Key == Helion.Window.Input.Key.F && b.Command.Equals("+User2", StringComparison.OrdinalIgnoreCase));
            effectiveBinds.Should().Contain(b => b.Key == Helion.Window.Input.Key.AltLeft && b.Command.Equals("+User3", StringComparison.OrdinalIgnoreCase));
            effectiveBinds.Should().Contain(b => b.Key == Helion.Window.Input.Key.Q && b.Command.Equals("+User4", StringComparison.OrdinalIgnoreCase));
            effectiveBinds.Should().Contain(b => b.Key == Helion.Window.Input.Key.R && b.Command.Equals("+Reload", StringComparison.OrdinalIgnoreCase));

            // 8b. Verify MAP01 monsters spawned via PBRandomSpawner (damageable PB enemies exist in the level)
            var pbMonsters = new List<string>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (ent.Flags.CountKill() && !ent.IsDead())
                    pbMonsters.Add(ent.Definition.Name);
            }
            output.WriteLine($"MAP01 live monsters ({pbMonsters.Count}, TotalMonsters={world.LevelStats.TotalMonsters}): [{string.Join(", ", pbMonsters.Take(10))}]");
            pbMonsters.Count.Should().BeGreaterThanOrEqualTo(5, "MAP01 PBRandomSpawners must spawn real PB monsters");

            // 8c. Verify first-person legs overlay (-10) has PSPF_ADDWEAPON cleared and pitch-driven off-screen Y offset (~230)
            var activeWeap = player.AnimationWeapon ?? player.Weapon;
            activeWeap.Should().NotBeNull();
            activeWeap!.Overlays.Should().NotBeNull();
            if (activeWeap.Overlays!.ContainsKey(-10))
            {
                activeWeap.OverlayMeta.Should().ContainKey(-10);
                var legMeta = activeWeap.OverlayMeta![-10];
                (legMeta.Flags & Helion.World.Entities.Inventories.Weapon.PsprFlagAddWeapon).Should().Be(0,
                    "FirstPersonLegsStand (-10) clears PSPF_ADDWEAPON so legs position independently of weapon offset");
                legMeta.Offset.Y.Should().BeGreaterThan(150,
                    "At pitch=0, FirstPersonLegsStand (-10) should be pushed below the 200px virtual screen (~230)");
            }

            // 8d. Trigger Kick (+User4 = BT_USER4 = 0x1000000) and verify DoKick overlay (-999) activates without duplicating layer 1
            player.PendingScriptUserButtons |= 0x1000000;
            bool sawKickOverlay = false;
            for (int t = 0; t < 15; t++)
            {
                world.Tick();
                var w = player.AnimationWeapon ?? player.Weapon;
                if (w?.Overlays != null && w.Overlays.ContainsKey(-999))
                {
                    sawKickOverlay = true;
                    w.Overlays.Should().NotContainKey(1, "PSP_WEAPON (layer 1) must route to FrameState, never duplicate into Overlays[1]");
                    break;
                }
            }
            sawKickOverlay.Should().BeTrue("Pressing +User4 (Kick) must activate DoKick on overlay layer -999");

            // Tick past kick completion
            for (int t = 0; t < 35; t++)
                world.Tick();

            // 8e. Trigger Dash (+User3 = BT_USER3 = 0x800000 via DEDashJump) while holding Forward
            player.ScriptInventory?.Any(i => i.Class.Name.Equals("DEDashJump", StringComparison.OrdinalIgnoreCase))
                .Should().BeTrue("DEDashJumpHandler must grant DEDashJump to the player on PlayerEntered");
            bool sawDash = false;
            for (int t = 0; t < 8; t++)
            {
                player.TickCommand.Add(TickCommands.Forward);
                if (t == 0)
                    player.PendingScriptUserButtons |= 0x800000;
                world.Tick();
                if (player.Inventory.HasItem("PlayerDashed") || player.Velocity.XY.Length() > 18.0)
                    sawDash = true;
            }
            sawDash.Should().BeTrue("Pressing +User3 while moving forward must trigger DEDashJump dash impulse");

            // 8f. Open Gearbox weapon wheel via console event, render UI, verify clean open/close & unfreeze
            var gbHudBefore = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var gbDrawerBefore = new Helion.ZScript.UI.ZScriptHudScreenDrawer(gbHudBefore, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(gbDrawerBefore, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);

            world.ZScriptRuntime.Events.OnConsoleProcess(0, "gb_toggle_weapon_menu", isManual: true);
            for (int t = 0; t < 4; t++)
                world.Tick();

            var gbHudOpen = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var gbDrawerOpen = new Helion.ZScript.UI.ZScriptHudScreenDrawer(gbHudOpen, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(gbDrawerOpen, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);
            output.WriteLine($"Gearbox wheel images before={gbHudBefore.ImageDraws.Count}, open={gbHudOpen.ImageDraws.Count}; open sample=[{string.Join(", ", gbHudOpen.ImageDraws.Select(d => d.Image).Distinct().Where(n => n.StartsWith("gb_", StringComparison.OrdinalIgnoreCase)).Take(10))}]");
            gbHudOpen.ImageDraws.Should().Contain(d => d.Image.StartsWith("gb_", StringComparison.OrdinalIgnoreCase),
                "Opening Gearbox via 'event gb_toggle_weapon_menu' must render Gearbox wheel textures");

            // Close Gearbox via MouseRight (+altAttack) through InputProcess (verifies InputEvent.Type_KeyDown + Bindings.GetAllKeysForCommand)
            bool consumedClose = world.ZScriptRuntime.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.MouseRight, 0);
            consumedClose.Should().BeTrue("Pressing MouseRight (+altAttack) while Gearbox is open must be consumed by gb_EventHandler.InputProcess to close the wheel");
            for (int t = 0; t < 6; t++)
                world.Tick();

            var gbHudClosed = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var gbDrawerClosed = new Helion.ZScript.UI.ZScriptHudScreenDrawer(gbHudClosed, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(gbDrawerClosed, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);
            gbHudClosed.ImageDraws.Should().NotContain(d => d.Image.StartsWith("gb_", StringComparison.OrdinalIgnoreCase),
                "Gearbox wheel must close cleanly after MouseRight InputProcess");

            // 8g. Trigger Quick Melee (+User2 = BT_USER2 = 0x400000) and verify PSP_WEAPON (layer 1) transitions without duplicating Overlays[1]
            player.PendingScriptUserButtons |= 0x400000;
            for (int t = 0; t < 10; t++)
                world.Tick();
            var meleeWeap = player.AnimationWeapon ?? player.Weapon;
            meleeWeap?.Overlays?.Should().NotContainKey(1, "QuickMelee via A_Overlay(PSP_WEAPON, ...) must transition layer 1 FrameState directly");
            for (int t = 0; t < 35; t++)
                world.Tick();

            // 8h. Wait for HelmetAnimation (CantDoAction) to finish, then fire PB_DMR into a live PB monster directly ahead
            player.TickCommand.Clear();
            for (int t = 0; t < 40 && player.Inventory.Amount("CantDoAction") > 0; t++)
                world.Tick();
            world.Tick();

            var fwdDir = new Helion.Geometry.Vectors.Vec3D(Math.Cos(player.AngleRadians), Math.Sin(player.AngleRadians), 0);
            var targetPos = player.Position + fwdDir * 128.0;
            var targetMonster = world.EntityManager.Create(pbMonsters[0], targetPos);
            targetMonster.Should().NotBeNull("Should spawn live PB monster target directly ahead of player");
            int targetInitialHp = targetMonster!.Health;

            int dmrAmmoBefore = player.Inventory.Amount("DMRAmmo");
            var preIds = new HashSet<int>();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
                preIds.Add(e.Id);
            double closestGunSmokeDist = double.MaxValue;
            Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle? playerGunSmokeStyle = null;
            int texturedParticleCount = 0;
            for (int t = 0; t < 20; t++)
            {
                player.TickCommand.Clear();
                if (t < 8)
                    player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsPlayer || e.IsDisposed || e.Definition == null || preIds.Contains(e.Id)) continue;
                    if (e.Definition.Name.Equals("PB_GunFireSmoke", StringComparison.OrdinalIgnoreCase))
                    {
                        double d = e.Position.Distance(player.Position);
                        if (d < closestGunSmokeDist)
                        {
                            closestGunSmokeDist = d;
                            playerGunSmokeStyle = e.RenderStyle;
                        }
                    }
                }
                var activeParticles = world.Particles.ActiveParticles;
                for (int pi = 0; pi < activeParticles.Length; pi++)
                {
                    if (!string.IsNullOrEmpty(activeParticles[pi].TextureName))
                        texturedParticleCount++;
                }
            }
            int dmrAmmoAfter = player.Inventory.Amount("DMRAmmo");
            output.WriteLine($"PB_DMR combat test: ammo {dmrAmmoBefore}->{dmrAmmoAfter}, target={targetMonster.Definition.Name} HP {targetInitialHp}->{targetMonster.Health} (dead={targetMonster.IsDead()}), weapon={player.Weapon?.Definition.Name}, closestGunSmokeDist={closestGunSmokeDist:F1} ({playerGunSmokeStyle}), texturedParticlesSeen={texturedParticleCount}");
            dmrAmmoAfter.Should().BeLessThan(dmrAmmoBefore, "Holding Attack with PB_DMR must fire and consume DMRAmmo");
            targetMonster.Health.Should().BeLessThan(targetInitialHp, "PB_Projectile bullet from PB_DMR must trace past player, hit PB monster, spawn PB_GunshotBlood, and deal damage with zero VM aborts");
            closestGunSmokeDist.Should().BeLessThan(128.0, "Composite vector literal (self.pos.xy, viewz) in PB_GunSmokeSpawn must spawn PB_GunFireSmoke at the weapon muzzle rather than (0,0,0)");
            texturedParticleCount.Should().BeGreaterThan(0, "Level.SpawnParticle(FSpawnParticleParams) with Texture must preserve TextureName for textured billboard rendering");

            double maxZoomSeen = 1.0;
            for (int t = 0; t < 20; t++)
            {
                player.TickCommand.Clear();
                if (t < 6)
                    player.TickCommand.Add(TickCommands.AltAttack);
                world.Tick();
                if (player.ScriptZoomFactor > maxZoomSeen)
                    maxZoomSeen = player.ScriptZoomFactor;
            }
            player.TickCommand.Clear();
            output.WriteLine($"PB_DMR ADS test: maxZoomSeen={maxZoomSeen:F2}, Zoomed={player.Inventory.Amount("Zoomed")}");
            maxZoomSeen.Should().BeGreaterThan(1.1, "Pressing AltAttack with PB_DMR must trigger ADS zoom (A_ZoomFactor 1.25)");

            // Remove the spawned combat test monster so it does not kill the player during subsequent Phase 3 feature checks
            if (!targetMonster.IsDisposed)
                world.EntityManager.Destroy(targetMonster);
            player.Health = 100;

            var phase2Aborts = memoryTarget.Logs
                .Where(l => l.Contains("ZScript", StringComparison.OrdinalIgnoreCase) &&
                            l.Contains("abort", StringComparison.OrdinalIgnoreCase) &&
                            !l.Contains("gb_VmAbortHandler", StringComparison.OrdinalIgnoreCase))
                .ToList();
            phase2Aborts.Should().BeEmpty("Phase 2 Kick, Dash, Quick Melee, and Gearbox wheel actions must produce zero ZScript VM aborts");

            // 9. Phase 3 verification: GLDEFS lights & post-process shaders, VisualThinker, MENUDEF custom widgets/tooltips,
            //    custom PB_DoomStatusScreen intermission, and interactive PB mechanics (Flashlight++, Special/Equip wheels,
            //    Unload, Reload, Equipment, Taunt, Glory Kill indicator, Powerup shaders).

            // 9a. GLDEFS dynamic lights & HardwareShader PostProcess definitions
            var gldefs = archives.Definitions.GldefsDefinition;
            gldefs.HasDynamicLights.Should().BeTrue("PB GLDEFS must parse pointlight/flickerlight/pulselight definitions");
            gldefs.DynamicLights.Count.Should().BeGreaterThanOrEqualTo(150);
            gldefs.ObjectLights.Count.Should().BeGreaterThanOrEqualTo(50);
            gldefs.HasPostProcessShaders.Should().BeTrue("PB GLDEFS must parse HardwareShader PostProcess definitions");
            gldefs.PostProcessShaders.Should().ContainKey("gb_blur");
            gldefs.PostProcessShaders.Should().ContainKey("NightVision");
            gldefs.PostProcessShaders.Should().ContainKey("Invulnerability");
            gldefs.PostProcessShaders.Should().ContainKey("MBlur");

            // 9b. Post-process shader API live activation (Gearbox gb_blur enables during RenderOverlay while open, disables on close)
            world.ZScriptRuntime.GetCVar("gb_blur")?.SetInt(1);
            world.ZScriptRuntime.Events.OnConsoleProcess(0, "gb_toggle_weapon_menu", isManual: true);
            for (int t = 0; t < 3; t++) world.Tick();
            var ppOpenHud = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var ppOpenDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(ppOpenHud, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(ppOpenDrawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);
            bool gbBlurWhenOpen = world.ZScriptRuntime.PostProcessShaders.IsEnabled("gb_blur");
            world.ZScriptRuntime.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.MouseRight, 0);
            for (int t = 0; t < 4; t++) world.Tick();
            world.ZScriptRuntime.RenderOverlay(ppOpenDrawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);
            bool gbBlurWhenClosed = world.ZScriptRuntime.PostProcessShaders.IsEnabled("gb_blur");
            output.WriteLine($"GLDEFS: lights={gldefs.DynamicLights.Count}, objects={gldefs.ObjectLights.Count}, ppShaders={gldefs.PostProcessShaders.Count}, gb_blur open={gbBlurWhenOpen} closed={gbBlurWhenClosed}");
            gbBlurWhenOpen.Should().BeTrue("Opening Gearbox wheel must activate GLDEFS post-process shader gb_blur via PPShader.SetEnabled");
            gbBlurWhenClosed.Should().BeFalse("Closing Gearbox wheel must disable gb_blur cleanly");

            // 9c. MENUDEF custom widgets (FlagOption, TextField, PB_TierMarker, Slider_PBVP) + LANGUAGE tooltips
            var menuDef = archives.Definitions.MenuDef;
            menuDef.OptionMenus.Should().ContainKey("PBSettings");
            menuDef.OptionMenus.Should().ContainKey("PBVPOptions");
            var allMenuItems = menuDef.OptionMenus.Values.SelectMany(m => m.Items).ToList();
            allMenuItems.Count(i => i.Kind == MenuDefItemKind.FlagOption).Should().BeGreaterThanOrEqualTo(50, "PB MENUDEF FlagOption bitfield entries must be parsed");
            allMenuItems.Count(i => i.Kind == MenuDefItemKind.TextField).Should().BeGreaterThanOrEqualTo(15, "PB MENUDEF TextField entries must be parsed");
            menuDef.OptionMenus["PBVPOptions"].Items.Count(i => i.Kind == MenuDefItemKind.Slider).Should().BeGreaterThanOrEqualTo(4, "Slider_PBVP widgets must be parsed as sliders");
            archives.Language.GetMessage("$TIP_PB_SHOWLEVELSTATS").Should().NotBeNullOrEmpty("LANGUAGE.tooltips entries must load");
            archives.Language.GetMessage("$PB_AXE_NAME").Should().Be("Fire Axe", "Repeated [enu default] sections in language.enu must all parse");
            archives.Language.GetMessage("$PB_DUALSTYLE").Should().Be("Dual Wield Controls");
            Helion.Menus.Impl.ModOptionMenu.SanitizeMenuLabel(archives.Language.GetMessage("$PB_HUD_OPTIONS")).Should().Be("HUD Settings");

            // 9d. VisualThinker spawning & ticking (PB_WallDebris via Level.SpawnVisualThinker)
            var vtSpawnTest = world.ZScriptRuntime.Program.FindClass("PB_WallDebris");
            vtSpawnTest.Should().NotBeNull();
            var vtHost = new ZScriptVisualThinkerHost { Pos = player.Position + fwdDir * 64.0 };
            var vtObj = vtSpawnTest!.CreateInstance(world.ZScriptRuntime.Thinkers.AllocateObjectId(), vtHost) as ZScriptThinker;
            vtObj.Should().NotBeNull();
            vtObj!.PostBeginPlayCalled = true;
            var pbpMethod = vtSpawnTest.FindMethod("PostBeginPlay");
            pbpMethod.Should().NotBeNull();
            world.ZScriptRuntime.Vm.InvokeMethod(pbpMethod!, vtObj, ReadOnlySpan<ZScriptValue>.Empty);
            world.ZScriptRuntime.Thinkers.Register(vtObj);
            world.ZScriptRuntime.VisualThinkers.Add(vtObj);
            vtHost.Vel = new Helion.Geometry.Vectors.Vec3D(1, 0, 2);
            double vtInitialX = vtHost.Pos.X;
            for (int t = 0; t < 4; t++) world.Tick();
            output.WriteLine($"VisualThinker PB_WallDebris: posX {vtInitialX:F1}->{vtHost.Pos.X:F1}, tex={vtHost.TextureName ?? "null"}, style={vtHost.RenderStyle}, scale=({vtHost.Scale.X:F2},{vtHost.Scale.Y:F2})");
            vtHost.Pos.X.Should().BeGreaterThan(vtInitialX, "VisualThinker.Tick() must integrate velocity into position");
            vtHost.TextureName.Should().NotBeNullOrEmpty("PB_WallDebris.PB_AnimateSprite() must resolve sprite TextureName for billboard rendering");

            // 9e. Flashlight++ (netevent pb_flashlight_toggle -> spawns PB_FPP_Light spotlights & toggles off)
            int spotsBefore = world.EntityManager.Spotlights.Count;
            world.ZScriptRuntime.Events.OnNetworkEvent(0, "pb_flashlight_toggle", isManual: true);
            for (int t = 0; t < 5; t++) world.Tick();
            int spotsOn = world.EntityManager.Spotlights.Count;
            var brightSpot = world.EntityManager.Spotlights
                .Where(s => !s.IsDisposed && s.Args.Arg3 > 0)
                .OrderByDescending(s => s.Args.Arg0 + s.Args.Arg1 + s.Args.Arg2)
                .FirstOrDefault();
            output.WriteLine($"Flashlight++: spotlights {spotsBefore}->{spotsOn}, brightSpot={brightSpot?.Definition.Name ?? "none"} rgb=({brightSpot?.Args.Arg0},{brightSpot?.Args.Arg1},{brightSpot?.Args.Arg2}) range={brightSpot?.Args.Arg3} angles=({brightSpot?.SpotInnerAngle:F0}/{brightSpot?.SpotOuterAngle:F0})");
            spotsOn.Should().BeGreaterThan(spotsBefore, "netevent pb_flashlight_toggle must spawn PB_FPP_Light spotlights");
            brightSpot.Should().NotBeNull("PB_FPP_Light must initialize non-zero range/color");
            world.ZScriptRuntime.Events.OnNetworkEvent(0, "pb_flashlight_toggle", isManual: true);
            for (int t = 0; t < 3; t++) world.Tick();
            world.EntityManager.Spotlights.Count.Should().Be(spotsBefore, "Second pb_flashlight_toggle must destroy PB_FPP_Light spotlights cleanly");

            // 9f. Glory Kill / Execution HUD indicator (pb_ExecutionHandler draws ExInd* reticle over low-HP enemy ahead)
            var execTarget = world.EntityManager.Create("PB_Zombieman", player.Position + fwdDir * 96.0);
            execTarget.Should().NotBeNull();
            execTarget!.Health = 12;
            world.Tick();
            var execHud = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var execDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(execHud, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(execDrawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), player.AngleRadians * ZScriptMath.RadToDeg, 0, 0, 0.5, player, hudState: 1);
            var execIcons = execHud.ImageDraws.Where(d => d.Image.Contains("ExInd", StringComparison.OrdinalIgnoreCase) || d.Image.Contains("Execution", StringComparison.OrdinalIgnoreCase)).Select(d => d.Image).Distinct().ToList();
            output.WriteLine($"Glory Kill indicator: targetHP={execTarget.Health}, execIcons=[{string.Join(", ", execIcons)}]");
            execIcons.Should().NotBeEmpty("pb_ExecutionHandler must render the Glory Kill execution indicator over a low-HP enemy within 200 units");
            world.EntityManager.Destroy(execTarget);

            // 9g. Equipment Wheel (pb_equip_wheel) & Weapon Special Wheel (pb_special_wheel)
            world.ZScriptRuntime.Events.OnConsoleProcess(0, "pb_equip_wheel", isManual: true);
            for (int t = 0; t < 3; t++) world.Tick();
            var eqHud = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var eqDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(eqHud, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(eqDrawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);
            bool eqBlur = world.ZScriptRuntime.PostProcessShaders.IsEnabled("gb_blur");
            world.ZScriptRuntime.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.MouseRight, 0);
            for (int t = 0; t < 4; t++) world.Tick();

            world.ZScriptRuntime.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            for (int t = 0; t < 3; t++) world.Tick();
            var spHud = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var spDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(spHud, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.RenderOverlay(spDrawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z + player.ViewZ), 0, 0, 0, 0.5, player, hudState: 1);
            bool spBlur = world.ZScriptRuntime.PostProcessShaders.IsEnabled("gb_blur");
            world.ZScriptRuntime.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.MouseRight, 0);
            for (int t = 0; t < 4; t++) world.Tick();
            output.WriteLine($"PB Wheels: equipWheelImgs={eqHud.ImageDraws.Count} (blur={eqBlur}), specialWheelImgs={spHud.ImageDraws.Count} (blur={spBlur})");

            // 9h. Live player Reload (+Reload), Unload (puke 363), Equipment (+User1), and Taunt (netevent RequestTaunt)
            player.Health = 500;
            player.PendingScriptUserButtons |= 0x40; // Reload
            for (int t = 0; t < 15; t++) world.Tick();
            world.AcsExecutor.ScriptStartResult(363, [0, 0, 0], Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true));
            for (int t = 0; t < 15; t++) world.Tick();
            player.PendingScriptUserButtons |= 0x200000; // +User1 Equipment
            for (int t = 0; t < 15; t++) world.Tick();
            // Let Reload/Unload/Equipment animations finish returning PB_DMR to Ready state, then test Taunt
            for (int t = 0; t < 200 && player.Weapon?.ReadyState != true; t++)
            {
                player.Health = 500;
                world.Tick();
            }
            world.ZScriptRuntime.Events.OnNetworkEvent(0, "RequestTaunt", isManual: true);
            bool sawTauntWeapon = player.Weapon?.Definition.Name.Equals("PB_TauntWeapon", StringComparison.OrdinalIgnoreCase) == true;
            for (int t = 0; t < 60; t++)
            {
                player.Health = 500;
                world.Tick();
                if (player.Weapon?.Definition.Name.Equals("PB_TauntWeapon", StringComparison.OrdinalIgnoreCase) == true)
                    sawTauntWeapon = true;
            }
            output.WriteLine($"After Reload/Unload/Equip/Taunt: weapon={player.Weapon?.Definition.Name}, HP={player.Health}, sawTauntWeapon={sawTauntWeapon}");
            sawTauntWeapon.Should().BeTrue("netevent RequestTaunt while alive and weapon Ready must activate PB_TauntWeapon");
            player.Weapon?.Definition.Name.Should().BeEquivalentTo("PB_DMR", "PB_TauntWeapon must restore PrevWeapon after FlipOff finishes");

            // 9i. Powerup post-process shaders (PB_PowerLightAmp -> NightVision, PB_PowerInvul -> Invulnerability)
            world.ZScriptRuntime.GetCVar("pb_powerup_shaders")?.SetInt(1);
            var nvDef = archives.EntityDefinitionComposer.GetByName("PB_PowerLightAmp");
            nvDef.Should().NotBeNull();
            player.GiveItem(nvDef!, null);
            for (int t = 0; t < 5; t++) world.Tick();
            bool nvEnabled = world.ZScriptRuntime.PostProcessShaders.IsEnabled("NightVision");
            var invulDef = archives.EntityDefinitionComposer.GetByName("PB_PowerInvul");
            invulDef.Should().NotBeNull();
            player.GiveItem(invulDef!, null);
            for (int t = 0; t < 5; t++) world.Tick();
            bool invulEnabled = world.ZScriptRuntime.PostProcessShaders.IsEnabled("Invulnerability");
            output.WriteLine($"Powerup shaders: NightVision={nvEnabled}, Invulnerability={invulEnabled}");
            nvEnabled.Should().BeTrue("PB_PowerLightAmp must activate GLDEFS NightVision post-process shader via Shader.SetEnabled");
            invulEnabled.Should().BeTrue("PB_PowerInvul must activate GLDEFS Invulnerability post-process shader via Shader.SetEnabled");

            // 9j. Custom ZScript intermission screen (PB_DoomStatusScreen)
            mapInfoDef.GameDefinition.StatScreenSingle.Should().BeEquivalentTo("PB_DoomStatusScreen");
            var pbStatCls = world.ZScriptRuntime.Program.FindClass("PB_DoomStatusScreen");
            pbStatCls.Should().NotBeNull();
            var statHost = new ZScriptStatusScreenHost { HasNextMap = true };
            var statObj = pbStatCls!.CreateInstance(world.ZScriptRuntime.Thinkers.AllocateObjectId(), statHost);
            var wbStartCls = world.ZScriptRuntime.Program.FindClass("wbstartstruct")!;
            var wbPlayerCls = world.ZScriptRuntime.Program.FindClass("wbplayerstruct")!;
            var plrsArr = new ZScriptArray(ZScriptType.ForClass(wbPlayerCls));
            var p0 = wbPlayerCls.CreateInstance(0);
            p0.SetScriptField(wbPlayerCls.FindField("in")!, ZScriptValue.FromBool(true));
            p0.SetScriptField(wbPlayerCls.FindField("skills")!, ZScriptValue.FromInt(5));
            p0.SetScriptField(wbPlayerCls.FindField("sitems")!, ZScriptValue.FromInt(3));
            p0.SetScriptField(wbPlayerCls.FindField("ssecret")!, ZScriptValue.FromInt(1));
            p0.SetScriptField(wbPlayerCls.FindField("stime")!, ZScriptValue.FromInt(35 * 42));
            plrsArr.Push(ZScriptValue.FromRef(p0));
            var wbs = wbStartCls.CreateInstance(0);
            wbs.SetScriptField(wbStartCls.FindField("maxkills")!, ZScriptValue.FromInt(5));
            wbs.SetScriptField(wbStartCls.FindField("maxitems")!, ZScriptValue.FromInt(3));
            wbs.SetScriptField(wbStartCls.FindField("maxsecret")!, ZScriptValue.FromInt(1));
            wbs.SetScriptField(wbStartCls.FindField("partime")!, ZScriptValue.FromInt(35 * 60));
            wbs.SetScriptField(wbStartCls.FindField("totaltime")!, ZScriptValue.FromInt(35 * 42));
            wbs.SetScriptField(wbStartCls.FindField("plyr")!, ZScriptValue.FromRef(plrsArr));
            wbs.SetScriptField(wbStartCls.FindField("LName0")!, ZScriptValue.FromRef(world.ZScriptRuntime.CreateTextureId(0)));
            wbs.SetScriptField(wbStartCls.FindField("LName1")!, ZScriptValue.FromRef(world.ZScriptRuntime.CreateTextureId(0)));
            var lnames = new ZScriptArray(ZScriptType.String);
            lnames.Push(ZScriptValue.FromString("Entryway"));
            lnames.Push(ZScriptValue.FromString("Underhalls"));
            statObj.SetScriptField(pbStatCls.FindField("lnametexts")!, ZScriptValue.FromRef(lnames));
            world.ZScriptRuntime.ActiveStatusScreenHost = statHost;
            Span<ZScriptValue> startArg = [ZScriptValue.FromRef(wbs)];
            world.ZScriptRuntime.Vm.InvokeMethod(pbStatCls.FindMethod("Start")!, statObj, startArg);
            var statTicker = pbStatCls.FindMethod("Ticker")!;
            var statDrawer = pbStatCls.FindMethod("Drawer")!;
            for (int t = 0; t < 40; t++)
                world.ZScriptRuntime.Vm.InvokeMethod(statTicker, statObj, ReadOnlySpan<ZScriptValue>.Empty);
            // Accelerate to show all stats (Perfect Clear!) and draw
            statObj.SetScriptField(pbStatCls.FindField("acceleratestage")!, ZScriptValue.FromInt(1));
            world.ZScriptRuntime.Vm.InvokeMethod(statTicker, statObj, ReadOnlySpan<ZScriptValue>.Empty);
            var statHud = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1280, 720);
            var statScreenDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(statHud, 720, world.ZScriptRuntime);
            world.ZScriptRuntime.Vm.UiContext = statScreenDrawer;
            world.ZScriptRuntime.Vm.InvokeMethod(statDrawer, statObj, ReadOnlySpan<ZScriptValue>.Empty);
            world.ZScriptRuntime.Vm.UiContext = null;
            output.WriteLine($"PB_DoomStatusScreen texts: [{string.Join(" | ", statHud.TextDraws.Select(t => t.Text).Take(12))}]");
            statHud.TextDraws.Should().Contain(t => t.Text.Contains("You survived", StringComparison.OrdinalIgnoreCase));
            var survivedDraw = statHud.TextDraws.First(t => t.Text.Contains("You survived", StringComparison.OrdinalIgnoreCase));
            survivedDraw.Color.Should().NotBeNull();
            survivedDraw.Color!.Value.G.Should().BeGreaterThan(200, "Font.CR_CYAN must map to cyan rather than CR_DARKGRAY");
            survivedDraw.Color!.Value.B.Should().BeGreaterThan(200, "Font.CR_CYAN must map to cyan rather than CR_DARKGRAY");
            statHud.TextDraws.Should().Contain(t => t.Text.Contains("PERFECT CLEAR", StringComparison.OrdinalIgnoreCase));
            // Second accelerate -> ShowNextLoc -> third -> LeavingIntermission (3)
            statObj.SetScriptField(pbStatCls.FindField("acceleratestage")!, ZScriptValue.FromInt(1));
            world.ZScriptRuntime.Vm.InvokeMethod(statTicker, statObj, ReadOnlySpan<ZScriptValue>.Empty);
            statObj.GetScriptField(pbStatCls.FindField("CurState")!).AsInt().Should().Be(1, "After stats screen accelerate, CurState must advance to ShowNextLoc (1)");
            statObj.SetScriptField(pbStatCls.FindField("acceleratestage")!, ZScriptValue.FromInt(1));
            world.ZScriptRuntime.Vm.InvokeMethod(statTicker, statObj, ReadOnlySpan<ZScriptValue>.Empty);
            statObj.GetScriptField(pbStatCls.FindField("CurState")!).AsInt().Should().Be(3, "After ShowNextLoc accelerate, CurState must advance to LeavingIntermission (3)");
            world.ZScriptRuntime.ActiveStatusScreenHost = null;

            // 8. Regression: CountInv(..., AAPTR_TARGET) must inspect target rather than self, and killing PB_ShotgunGuy
            //    at 350u (both without and with ShotgunSelected on player) must never trigger a Death <-> Death.Shotgun stack overflow.
            var sgDef = world.EntityManager.DefinitionComposer.GetByName("PB_ShotgunGuy");
            sgDef.Should().NotBeNull();
            var sgPos = world.Player.Position + new Helion.Geometry.Vectors.Vec3D(350, 0, 0);
            var sg1 = world.EntityManager.Create(sgDef!, sgPos, 0, 0, 0, default);
            sg1.Should().NotBeNull();
            world.ZScriptRuntime.GiveScriptInventory(sg1!, "ShotgunSelected", 1);
            sg1!.SetTarget(world.Player);
            var countInvMethod = world.ZScriptRuntime.Vm.Program.FindClass("Actor")!.FindMethod("CountInv")!;
            var sg1Obj = world.ZScriptRuntime.GetOrWrapEntity(sg1);
            Span<ZScriptValue> targetCountArgs = [ZScriptValue.FromString("ShotgunSelected"), ZScriptValue.FromInt(2)]; // AAPTR_TARGET = 2
            world.ZScriptRuntime.TakeScriptInventory(world.Player, "ShotgunSelected", 99);
            world.ZScriptRuntime.Vm.InvokeMethod(countInvMethod, sg1Obj, targetCountArgs).AsInt().Should().Be(0,
                "CountInv(ShotgunSelected, AAPTR_TARGET) must check target (player), not self (PB_ShotgunGuy)");
            world.DamageEntity(sg1, world.Player, 500, Helion.World.DamageType.Normal);
            for (int t = 0; t < 10; t++) world.Tick();

            var sg2 = world.EntityManager.Create(sgDef!, sgPos, 0, 0, 0, default);
            sg2.Should().NotBeNull();
            world.ZScriptRuntime.GiveScriptInventory(world.Player, "ShotgunSelected", 1);
            sg2!.SetTarget(world.Player);
            var sg2Obj = world.ZScriptRuntime.GetOrWrapEntity(sg2);
            world.ZScriptRuntime.Vm.InvokeMethod(countInvMethod, sg2Obj, targetCountArgs).AsInt().Should().BeGreaterThanOrEqualTo(1);
            world.DamageEntity(sg2, world.Player, 500, Helion.World.DamageType.Normal);
            for (int t = 0; t < 10; t++) world.Tick();

            // 9. Regression: PB MAPINFO skill MustConfirm multiline strings must parse cleanly without
            //    stray backslashes, CR/tabs, or deduplicated "---" divider lines.
            var pbSkills = archives.Definitions.MapInfoDefinition.MapInfo.Skills;
            pbSkills.Should().HaveCountGreaterThanOrEqualTo(5);
            foreach (var sk in pbSkills)
            {
                sk.MustConfirm.Should().BeTrue();
                sk.MustConfirmMessage.Should().NotBeNullOrWhiteSpace();
                sk.MustConfirmMessage.Should().NotContain("\\", "MAPINFO multiline continuations must not leave literal backslashes");
                sk.MustConfirmMessage.Should().NotContain("\r");
                sk.MustConfirmMessage.Should().NotContain("\t");
            }
            var babySkill = pbSkills.First(s => s.MustConfirmMessage!.StartsWith("Infant", StringComparison.Ordinal));
            var babyLines = archives.Definitions.Language.GetMessages(babySkill.MustConfirmMessage!);
            babyLines.Should().Contain("Infant");
            babyLines.Should().Contain("50% Enemy Health Reduction");
            babyLines.Should().Contain("Tourist mode.");
            babyLines.Count(l => l == "---").Should().Be(2, "Both --- divider lines must be preserved");

            // 10. Regression: Holding AltAttack (right mouse button) with PB_DMR must stay continuously zoomed in ADS
            //     (Ready2 via PressingAltfire() / JustReleased(BT_ALTATTACK) in DECORATE anonymous block) and unzoom on release.
            var dmrDef = world.EntityManager.DefinitionComposer.GetByName("PB_DMR");
            dmrDef.Should().NotBeNull();
            if (!world.Player.Inventory.Weapons.OwnsWeapon("PB_DMR"))
                world.Player.GiveItem(dmrDef!, null);
            var dmrWep = world.Player.Inventory.Weapons.GetWeapon("PB_DMR");
            dmrWep.Should().NotBeNull();
            world.Player.Weapon = dmrWep;
            world.Player.AnimationWeapon = dmrWep;
            world.Player.PendingWeapon = null;
            world.ZScriptRuntime.TakeScriptInventory(world.Player, "Zoomed", 99);
            dmrWep!.SetReadyState();
            dmrWep.FrameState.SetState(world.Player, dmrWep.Definition, "ReallyReady", warn: false);
            for (int t = 0; t < 3; t++) world.Tick();

            for (int t = 0; t < 25; t++)
            {
                world.Player.TickCommand.Clear();
                world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.AltAttack);
                world.Tick();
            }
            ZScriptWorldRuntime.CountScriptInventory(world.Player, "Zoomed").Should().Be(1,
                "PB_DMR must remain continuously zoomed while AltAttack is held");
            world.Player.ScriptZoomFactor.Should().BeGreaterThan(1.1,
                "PB_DMR must maintain its ADS zoom factor while AltAttack is held");
            world.Player.WeaponOffset.X.Should().BeInRange(-5, 5,
                "Reticle7 overlay Offset(140, 56) must NOT overwrite main layer-1 WeaponOffset");
            dmrWep.Overlays.Should().NotBeNull();
            dmrWep.Overlays!.Should().ContainKey(-7, "Reticle7 1-tic overlay must stay alive for rendering on the tic it is spawned");
            dmrWep.OverlayMeta.Should().NotBeNull();
            dmrWep.OverlayMeta![-7].Offset.X.Should().BeApproximately(140, 0.1);
            dmrWep.OverlayMeta![-7].Offset.Y.Should().BeApproximately(56, 0.1);

            // Release AltAttack -> should smoothly Zoomout back to normal aim
            for (int t = 0; t < 15; t++)
            {
                world.Player.TickCommand.Clear();
                world.Tick();
            }
            ZScriptWorldRuntime.CountScriptInventory(world.Player, "Zoomed").Should().Be(0,
                "PB_DMR must unzoom when AltAttack is released in Hold ADS mode");
            world.Player.ScriptZoomFactor.Should().BeApproximately(1.0, 0.01);

            // 11. Regression: Project Brutality Hexen loading/startup screen (GAMEINFO + STARTUP.png + NOTCH.png),
            //     TITLEMAP backdrop (TM_BACK) & music (Titlemap), HIRES XScale/YScale (M_DOOMPB 200x133),
            //     ANIMDEFS M_SKULL1 -> uac_00..uac_39, PBBIG directory font, and MENUDEF ListMenu "MainMenu".
            var gameInfo = archives.Definitions.GameInfoDefinition;
            gameInfo.StartupTitle.Should().Be("Project Brutality");
            gameInfo.StartupType.Should().Be("Hexen");
            gameInfo.NoRandomPlayerClass.Should().BeTrue();
            gameInfo.StartupForegroundColor.Should().Be(Helion.Graphics.Color.FromInts(255, 0x03, 0xFF, 0xFF));
            gameInfo.StartupBackgroundColor.Should().Be(Helion.Graphics.Color.FromInts(255, 0x00, 0x00, 0x00));

            archives.StartupScreen.Should().NotBeNull();
            archives.StartupScreen!.Title.Should().Be("Project Brutality");
            archives.StartupScreen.IsHexen.Should().BeTrue();
            archives.StartupScreen.StartupImage.Should().NotBeNull();
            archives.StartupScreen.StartupImage!.Width.Should().Be(640);
            archives.StartupScreen.StartupImage.Height.Should().Be(480);
            archives.StartupScreen.NotchImage.Should().NotBeNull();
            archives.StartupScreen.NotchImage!.Width.Should().Be(16);
            archives.StartupScreen.NotchImage.Height.Should().Be(23);

            Helion.Layer.Images.TitlepicLayer.ResolveTitleBackdrop(archives, out bool fromTitleMap).Should().Be("TM_BACK");
            fromTitleMap.Should().BeTrue();
            Helion.Layer.Images.TitlepicLayer.ResolveTitleMusic(archives).Should().Be("Titlemap");

            var pbbigFont = archives.GetFont("PBBIG");
            pbbigFont.Should().NotBeNull();
            pbbigFont!.LogicalMaxHeight.Should().BeInRange(16, 22);
            archives.GetFont("PBFONT").Should().NotBeNull();
            archives.GetFont("PBSMALL").Should().NotBeNull();

            var doomPbImg = archives.ImageRetriever.Get("M_DOOMPB", Helion.Resources.ResourceNamespace.Undefined);
            doomPbImg.Should().NotBeNull();
            doomPbImg!.Width.Should().Be(1600);
            doomPbImg.LogicalDimension.Width.Should().Be(200);
            doomPbImg.LogicalDimension.Height.Should().Be(133);

            string skullFrame0 = archives.Animdefs.ResolveAnimatedGraphicFrame("M_SKULL1", 0.0);
            string skullFrameLater = archives.Animdefs.ResolveAnimatedGraphicFrame("M_SKULL1", 0.25);
            skullFrame0.Should().StartWithEquivalentOf("uac_");
            skullFrameLater.Should().StartWithEquivalentOf("uac_");
            skullFrameLater.Should().NotBe(skullFrame0);
            var uacImg = archives.ImageRetriever.Get(skullFrame0, Helion.Resources.ResourceNamespace.Undefined);
            uacImg.Should().NotBeNull();
            uacImg!.LogicalDimension.Width.Should().Be(32);
            uacImg.LogicalDimension.Height.Should().Be(32);

            archives.Definitions.MenuDef.ListMenuDefs.Should().ContainKey("MainMenu");
            var mainDef = archives.Definitions.MenuDef.ListMenuDefs["MainMenu"];
            mainDef.IsFullReplacement.Should().BeTrue();
            mainDef.FontName.Should().Be("PBBIG");
            mainDef.NormalColorName.Should().Be("red");
            mainDef.SelectedColorName.Should().Be("white");
            mainDef.PositionX.Should().Be(85);
            mainDef.PositionY.Should().Be(66);
            mainDef.SelectorPatch.Should().Be("M_SKULL1");
            mainDef.SelectorOffsetX.Should().Be(-30);
            mainDef.SelectorOffsetY.Should().Be(-8);
            mainDef.StaticPatches.Should().ContainSingle(p => p.Patch == "M_DOOMPB" && p.X == 160 && p.Y == -2 && p.Centered);
            var doom2MainItems = mainDef.Items.Where(i => !i.RequiresReadThis).Select(i => i.PatchOrText).ToList();
            doom2MainItems.Should().Equal("New Game", "Options", "Project Brutality", "Load Game", "Save Game", "Quit Game");

            archives.Definitions.MenuDef.ListMenuDefs.Should().ContainKey("SkillMenu");
            archives.Definitions.MenuDef.ListMenuDefs["SkillMenu"].StaticTexts.Should().Contain(t => t.Text == "Select Difficulty" && t.Centered);

            // 12. Regression: Sound channel fidelity (CHANF_OVERLAP=512, arbitrary channels >= 8,
            //     A_StopSound(CHAN_AUTO) scoped to channel 0 only, named A_StartSound volume:/pitch:,
            //     PB_DynamicTail reverb tails surviving DMR shots, and SNDINFO $random/$rolloff propagation).
            var sgChild = archives.Definitions.SoundInfo.Lookup("weapons/sg", new DoomRandom(1));
            sgChild.Should().NotBeNull();
            sgChild!.Volume.Should().BeApproximately(0.6f, 0.01f, "$volume on $random weapons/sg must propagate to child entries");
            sgChild.Limit.Should().Be(10, "$limit on $random weapons/sg must propagate to child entries");
            sgChild.RolloffMaxDistance.Should().BeGreaterThanOrEqualTo(2200f, "$rolloff on $random weapons/sg must propagate");

            var rifleInfo = archives.Definitions.SoundInfo.Lookup("weapons/rifle", new DoomRandom(1));
            rifleInfo.Should().NotBeNull();
            rifleInfo!.Volume.Should().BeApproximately(0.6f, 0.01f);
            rifleInfo.PitchSet.Should().BeApproximately(0.95f, 0.01f);
            rifleInfo.PitchSetMax.Should().BeApproximately(1.05f, 0.01f);
            rifleInfo.RolloffMaxDistance.Should().BeGreaterThanOrEqualTo(2500f);

            // 12a. CHANF_OVERLAP (512) allows two overlapping sounds on the same channel (e.g. channel 10 / CHAN_WEAPON).
            world.SoundManager.ClearSounds();
            Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                world.Player, "weapons/sgmvpump", channel: 10, volume: 1.0f, overlap: true, stripChannelFlags: false);
            Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                world.Player, "weapons/sgpump", channel: 10, volume: 1.0f, overlap: true, stripChannelFlags: false);
            // 12b. Arbitrary channels (e.g. 11, 20, 32) must NOT collide with CHAN_AUTO(0)/CHAN_ITEM(3)/CHAN_BODY(4).
            Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                world.Player, "weapons/rifle/sniperfire", channel: 11, volume: 1.0f, overlap: false, stripChannelFlags: false);
            Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                world.Player, "weapons/rifle/up", channel: 32, volume: 1.0f, overlap: false, stripChannelFlags: false);
            Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                world.Player, "IronSights", channel: 0, volume: 1.0f, overlap: false, stripChannelFlags: false);
            Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                world.Player, "Weapon/Bracing", channel: 19, volume: 0.3f, overlap: false, stripChannelFlags: false);
            world.Tick();
            world.SoundManager.IsSourcePlayingSound(world.Player, 10, "weapons/sgmvpump").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 10, "weapons/sgpump").Should().BeTrue(
                "CHANF_OVERLAP must allow multiple sounds on channel 10 simultaneously");
            world.SoundManager.IsSourcePlayingSound(world.Player, 11, "weapons/rifle/sniperfire").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 32, "weapons/rifle/up").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 0, "IronSights").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 19, "Weapon/Bracing").Should().BeTrue();

            // 12c. Stopping CHAN_AUTO (0) must NOT kill channel 32 (PB_WeaponRaise raise sound) or channels 10/11/19!
            world.SoundManager.StopSoundBySource(world.Player, 0, string.Empty);
            world.SoundManager.IsSourcePlayingSound(world.Player, 0).Should().BeFalse();
            world.SoundManager.IsSourcePlayingSound(world.Player, 10, "weapons/sgmvpump").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 10, "weapons/sgpump").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 11, "weapons/rifle/sniperfire").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 19, "Weapon/Bracing").Should().BeTrue();
            world.SoundManager.IsSourcePlayingSound(world.Player, 32, "weapons/rifle/up").Should().BeTrue();

            // 12d. Firing PB_DMR live in MAP01 must play both the gunshot (weapons/rifle on CHAN_WEAPON)
            //      and its PB_DynamicTail atmospheric tail (weapons/atmo/... on CHAN_AUTO) with distinct pitches!
            world.SoundManager.ClearSounds();
            var dmrCreatedSounds = new List<(string Name, int ChannelId, float Volume, float Pitch)>();
            EventHandler<Helion.Audio.Sounds.SoundCreatedEventArgs> soundCapture = (_, e) =>
            {
                if (ReferenceEquals(e.SoundSource, world.Player) && e.SoundInfo != null)
                    dmrCreatedSounds.Add((e.SoundInfo.Name, e.SoundParams.EffectiveChannelId, e.SoundParams.Volume, 1f));
            };
            world.SoundManager.SoundCreated += soundCapture;
            try
            {
                world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                for (int t = 0; t < 4; t++)
                    world.Tick();
                world.Player.TickCommand.Clear();
                for (int t = 0; t < 4; t++)
                    world.Tick();
            }
            finally
            {
                world.SoundManager.SoundCreated -= soundCapture;
            }

            dmrCreatedSounds.Should().Contain(s => s.Name.Equals("weapons/rifle", StringComparison.OrdinalIgnoreCase) && s.ChannelId == 1,
                "firing PB_DMR must play weapons/rifle on CHAN_WEAPON (1)");
            dmrCreatedSounds.Should().Contain(s => s.Name.StartsWith("weapons/atmo/", StringComparison.OrdinalIgnoreCase) && s.ChannelId == 0 && s.Volume > 0.05f,
                "firing PB_DMR must trigger PB_DynamicTail atmospheric reverb tail on CHAN_AUTO (0) with positive volume (named volume:/pitch: args)");
            var activePlayerSoundNamesAfterShot = world.SoundManager.GetPlayingSounds()
                .Where(s => ReferenceEquals(s.AudioDataRef().SoundSource, world.Player))
                .Select(s => s.AudioDataRef().SoundInfo.Name)
                .ToList();
            activePlayerSoundNamesAfterShot.Should().Contain(n => n.Equals("weapons/rifle", StringComparison.OrdinalIgnoreCase),
                "weapons/rifle must still be playing after a single shot and not be cut off");
            activePlayerSoundNamesAfterShot.Should().Contain(n => n.StartsWith("weapons/atmo/", StringComparison.OrdinalIgnoreCase),
                "PB_DynamicTail reverb tail must still be playing alongside weapons/rifle");

            // 13. Regression: ZScript Name-literal Default properties (BounceType 'Doom'/'None', RenderStyle 'None'),
            //     +BOUNCEAUTOOFF / +BOUNCEONFLOORS / +BOUNCEONWALLS on PB gibs, and live gib settling without endless jiggling.
            var nashGibDef = world.EntityManager.DefinitionComposer.GetByName("NashGoreGibs");
            nashGibDef.Should().NotBeNull();
            nashGibDef!.Properties.BounceType.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateBounceType.Doom,
                "BounceType 'Doom' (single-quoted Name literal) must parse as DecorateBounceType.Doom, not an undefined enum ID");
            var smallGibDef = world.EntityManager.DefinitionComposer.GetByName("PB_SmallGib");
            smallGibDef.Should().NotBeNull();
            smallGibDef!.Properties.BounceType.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateBounceType.Doom);
            var stickyGibDef = world.EntityManager.DefinitionComposer.GetByName("NashGoreStickyGibs");
            stickyGibDef.Should().NotBeNull();
            stickyGibDef!.Properties.BounceType.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateBounceType.None,
                "BounceType 'None' must clear inherited Doom bounce");
            var xdeath4Def = world.EntityManager.DefinitionComposer.GetByName("PB_XDeath4");
            xdeath4Def.Should().NotBeNull();
            xdeath4Def!.Properties.BounceAutoOff.Should().BeTrue("+BOUNCEAUTOOFF must be parsed on PB_XDeath4");
            var xdeath5Def = world.EntityManager.DefinitionComposer.GetByName("PB_XDeath5");
            xdeath5Def.Should().NotBeNull();
            xdeath5Def!.Properties.BounceAutoOff.Should().BeTrue("+BOUNCEAUTOOFF must inherit to PB_XDeath5");
            var wallBloodDef = world.EntityManager.DefinitionComposer.GetByName("NashGoreWallBlood");
            wallBloodDef.Should().NotBeNull();
            wallBloodDef!.Properties.RenderStyle.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None);

            // 13a. Spawn representative PB/NashGore gibs with high launch velocity and verify all settle to rest (no jiggling).
            var gibPos = new Helion.Geometry.Vectors.Vec3D(world.Player.Position.X + 48, world.Player.Position.Y, world.Player.Position.Z + 24);
            var spawnedGibs = new List<Helion.World.Entities.Entity>();
            foreach (string gibClass in new[] { "NashGoreGibs", "PB_SmallGib", "PB_XDeath4", "PB_XDeath5", "PB_Brains2", "PB_Brains3" })
            {
                var gDef = world.EntityManager.DefinitionComposer.GetByName(gibClass);
                gDef.Should().NotBeNull(gibClass);
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    var g = world.EntityManager.Create(gDef!, gibPos, 0, attempt * 0.9, 0, default);
                    if (g != null && !g.IsDisposed)
                    {
                        g.Velocity = new Helion.Geometry.Vectors.Vec3D(3.5, -2.5, 9.5);
                        g.HasZDoomBounceAutoOff().Should().BeTrue($"{gibClass} must have BounceAutoOff enabled");
                        spawnedGibs.Add(g);
                        break;
                    }
                }
            }
            spawnedGibs.Count.Should().BeGreaterThanOrEqualTo(4);

            // Also overkill-gib a live monster to exercise full NashGore + PB gib burst!
            var gibTargetDef = world.EntityManager.DefinitionComposer.GetByName("PB_ZombieMan");
            if (gibTargetDef != null)
            {
                var victim = world.EntityManager.Create(gibTargetDef, gibPos, 0, 0, 0, default);
                if (victim != null && !victim.IsDisposed)
                    world.DamageEntity(victim, world.Player, 1000, Helion.World.DamageType.Normal);
            }

            for (int t = 0; t < 175; t++)
                world.Tick();

            foreach (var g in spawnedGibs)
            {
                if (g.IsDisposed)
                    continue;
                g.Flags.Missile().Should().BeFalse($"{g.Definition.Name} must exit Missile bounce state and enter Death instead of jiggling forever");
                g.Velocity.LengthSquared().Should().BeLessThan(0.01, $"{g.Definition.Name} must settle to rest with zero velocity");
            }

            var stillJigglingGibs = new List<string>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (ent.IsDisposed) continue;
                string ename = ent.Definition.Name;
                if ((ename.Contains("Gib", StringComparison.OrdinalIgnoreCase) ||
                     ename.Contains("XDeath", StringComparison.OrdinalIgnoreCase) ||
                     ename.Contains("Brains", StringComparison.OrdinalIgnoreCase)) &&
                    !ename.Contains("Blood", StringComparison.OrdinalIgnoreCase) &&
                    !ename.Contains("Fly", StringComparison.OrdinalIgnoreCase) &&
                    (ent.Flags.Missile() || ent.Velocity.LengthSquared() > 0.05))
                {
                    stillJigglingGibs.Add($"{ename}(missile={ent.Flags.Missile()}, vel={ent.Velocity}, z={ent.Position.Z:F1}/floor={ent.HighestFloorZ:F1}, bt={ent.Definition.Properties.BounceType}, autoOff={ent.HasZDoomBounceAutoOff()})");
                }
            }
            stillJigglingGibs.Should().BeEmpty("all PB/NashGore gibs must settle on the floor without endlessly jiggling");

            var phase3Aborts = memoryTarget.Logs
                .Where(l => l.Contains("ZScript", StringComparison.OrdinalIgnoreCase) &&
                            l.Contains("abort", StringComparison.OrdinalIgnoreCase) &&
                            !l.Contains("gb_VmAbortHandler", StringComparison.OrdinalIgnoreCase))
                .ToList();
            phase3Aborts.Should().BeEmpty("All Phase 3 mechanics must execute with zero ZScript VM aborts");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
            if (oldConfig != null)
            {
                oldConfig.LoggingRules.Remove(rule);
                oldConfig.RemoveTarget("pb041_load");
                LogManager.Configuration = oldConfig;
            }
        }
    }

    [Fact(DisplayName = "Project Brutality gunshot blood splatters follow bullet axis, spawn blood clouds, and preserve scale/roll-center")]
    public void ProjectBrutality_GunshotBloodSplatterTrajectoryAndRendering()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world) || world == null)
            return;
        try
        {
            var dmrDef = world.EntityManager.DefinitionComposer.GetByName("PB_DMR");
            dmrDef.Should().NotBeNull();
            if (!world.Player.Inventory.Weapons.OwnsWeapon("PB_DMR"))
                world.Player.GiveItem(dmrDef!, null);
            var dmrWep = world.Player.Inventory.Weapons.GetWeapon("PB_DMR");
            dmrWep.Should().NotBeNull();
            world.Player.Weapon = dmrWep;
            world.Player.AnimationWeapon = dmrWep;
            world.Player.PendingWeapon = null;
            dmrWep!.SetReadyState();
            dmrWep.FrameState.SetState(world.Player, dmrWep.Definition, "ReallyReady", warn: false);
            for (int t = 0; t < 3; t++)
                world.Tick();

            // Place a high-HP PB_ZombieMan straight ahead (North = 90 deg) and shoot it with PB_DMR.
            var zDef = world.EntityManager.DefinitionComposer.GetByName("PB_ZombieMan");
            zDef.Should().NotBeNull();
            double aimRad = world.Player.AngleRadians; // ~90 deg (+Y)
            var aimDir = new Helion.Geometry.Vectors.Vec2D(Math.Cos(aimRad), Math.Sin(aimRad));
            var targetPos = new Helion.Geometry.Vectors.Vec3D(
                world.Player.Position.X + aimDir.X * 140.0,
                world.Player.Position.Y + aimDir.Y * 140.0,
                world.Player.Position.Z);
            var zombie = world.EntityManager.Create(zDef!, targetPos, 0, aimRad, 0, default);
            zombie.Should().NotBeNull();
            zombie!.Health = 500;
            world.Player.PitchRadians = 0;

            var exitSquibs = new List<(Helion.Geometry.Vectors.Vec3D Pos, Helion.Geometry.Vectors.Vec3D Vel)>();
            var entrySquibs = new List<(Helion.Geometry.Vectors.Vec3D Pos, Helion.Geometry.Vectors.Vec3D Vel)>();
            var locationalSplats = new List<Helion.Geometry.Vectors.Vec3D>();
            var puffImpactClouds = new List<string>();
            var seenIds = new HashSet<int>();

            for (int t = 0; t < 20; t++)
            {
                if (t < 6)
                    world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                else
                    world.Player.TickCommand.Clear();
                world.Tick();

                for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                {
                    if (ent.IsDisposed || !seenIds.Add(ent.Id))
                        continue;
                    if (ent.Target() != zombie)
                        continue;
                    string name = ent.Definition.Name;
                    if (name.Equals("PB_BloodSquib", StringComparison.OrdinalIgnoreCase))
                    {
                        double along = ent.Velocity.X * aimDir.X + ent.Velocity.Y * aimDir.Y;
                        if (along > 0)
                            exitSquibs.Add((ent.Position, ent.Velocity));
                        else
                            entrySquibs.Add((ent.Position, ent.Velocity));
                    }
                    else if (name.Equals("PB_LocationalBloodSplat", StringComparison.OrdinalIgnoreCase))
                    {
                        locationalSplats.Add(ent.Velocity);
                    }
                    else if (name is "PB_BloodCloud2" or "PB_BloodCloud3" or "PB_BloodCloud4")
                    {
                        puffImpactClouds.Add(name);
                    }
                }
            }

            exitSquibs.Should().NotBeEmpty("shooting an enemy must spawn exit-wound PB_BloodSquib flying forward along bullet axis");
            entrySquibs.Should().NotBeEmpty("shooting an enemy must spawn entry-wound PB_BloodSquib flying back along bullet axis");
            locationalSplats.Should().NotBeEmpty("shooting an enemy must spawn PB_LocationalBloodSplat");
            puffImpactClouds.Should().NotBeEmpty("static const Class<Actor> PuffImpactActors[] must resolve PB_BloodCloud2/3/4");

            foreach (var (pos, vel) in exitSquibs)
            {
                double along = vel.X * aimDir.X + vel.Y * aimDir.Y;
                double lateral = Math.Abs(vel.X * -aimDir.Y + vel.Y * aimDir.X);
                along.Should().BeGreaterThan(0.5, "exit squib must move forward along the bullet axis, not sideways");
                lateral.Should().BeLessThan(along, "exit squib lateral spread must be smaller than forward travel");
                double spawnAlongFromZombie = (pos.X - targetPos.X) * aimDir.X + (pos.Y - targetPos.Y) * aimDir.Y;
                spawnAlongFromZombie.Should().BeGreaterThan(0.0, "exit squib must spawn offset past target center using target.Radius");
            }

            foreach (var (_, vel) in entrySquibs)
            {
                double back = -(vel.X * aimDir.X + vel.Y * aimDir.Y);
                double lateral = Math.Abs(vel.X * -aimDir.Y + vel.Y * aimDir.X);
                back.Should().BeGreaterThan(0.3, "entry squib must fly back toward shooter, not sideways");
                lateral.Should().BeLessThan(back * 1.2, "entry squib lateral spread must stay aligned with bullet axis");
            }

            foreach (var vel in locationalSplats)
            {
                double back = -(vel.X * aimDir.X + vel.Y * aimDir.Y);
                back.Should().BeGreaterThanOrEqualTo(0.0, "PB_LocationalBloodSplat must travel back along entry axis, not purely sideways");
            }

            // Verify 1-arg A_SetScale preserves Scale.Y on NashGoreBloodParticle1 (not zeroed by default scaley=0)
            // and A_SpawnItemEx with named flags:/failchance: spawns PB_BloodSpot at the impact position (not +1055 units away).
            var particleDef = world.EntityManager.DefinitionComposer.GetByName("NashGoreBloodParticle1");
            particleDef.Should().NotBeNull();
            var particlePos = new Helion.Geometry.Vectors.Vec3D(world.Player.Position.X, world.Player.Position.Y, world.Player.Position.Z + 12);
            var particle = world.EntityManager.Create(particleDef!, particlePos, 0, 0, 0, default);
            particle.Should().NotBeNull();
            particle!.Scale.X.Should().BeGreaterThan(0.3);
            particle.Scale.Y.Should().BeApproximately(particle.Scale.X, 0.0001,
                "1-argument A_SetScale(sx) must mirror sx onto Scale.Y instead of zeroing Scale.Y");
            (particle.RenderFlags & (int)ZScriptRenderFlags.RollCenter).Should().NotBe(0,
                "NashGoreBloodParticle1 must retain +ROLLCENTER render flag");
            world.Tick();
            if (!particle.IsDisposed)
                particle.Scale.Y.Should().BeApproximately(particle.Scale.X, 0.0001, "Tick() 1-arg A_SetScale must keep Scale.Y == Scale.X");

            // Drop NashGoreBloodParticle1 to the floor so Crash: runs A_SpawnItemEx("PB_BloodSpot", flags: ...)
            // and confirm PB_BloodSpot spawns locally (not shifted by flags=1055 into xofs).
            var preSpotIds = new HashSet<int>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                if (!ent.IsDisposed && ent.Definition.Name.Equals("PB_BloodSpot", StringComparison.OrdinalIgnoreCase))
                    preSpotIds.Add(ent.Id);
            for (int t = 0; t < 25; t++)
                world.Tick();
            var newSpots = new List<Helion.World.Entities.Entity>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                if (!ent.IsDisposed && !preSpotIds.Contains(ent.Id) && ent.Definition.Name.Equals("PB_BloodSpot", StringComparison.OrdinalIgnoreCase))
                    newSpots.Add(ent);
            newSpots.Should().NotBeEmpty("NashGoreBloodParticle1 Crash: A_SpawnItemEx(PB_BloodSpot, flags: ...) must spawn PB_BloodSpot");
            newSpots.Should().Contain(s => s.Position.XY.Distance(particlePos.XY) < 64.0,
                "named flags: argument on A_SpawnItemEx must not shift PB_BloodSpot 1055+ units sideways into xofs");

            // Verify VertexOptions.EntityPackOrientation encodes rollCenter in bit 3 cleanly alongside orientMode/flipV/angle.
            float packedWithCenter = Helion.Render.OpenGL.Renderers.Legacy.World.VertexOptions.EntityPackOrientation(
                Helion.Render.OpenGL.Renderers.Legacy.World.VertexOptions.EntityOrientXYBillboard,
                flipV: true,
                angleRadians: Math.PI * 0.5,
                rollCenter: true);
            int packedBits = BitConverter.SingleToInt32Bits(packedWithCenter);
            (packedBits & 3).Should().Be(Helion.Render.OpenGL.Renderers.Legacy.World.VertexOptions.EntityOrientXYBillboard);
            ((packedBits >> 2) & 1).Should().Be(1);
            ((packedBits >> 3) & 1).Should().Be(1);
            (((packedBits >> 8) & 0xFFFF) * (2.0 * Math.PI / 65536.0)).Should().BeApproximately(Math.PI * 0.5, 0.001);
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality rocket launcher evaluates ZScript string modes and fires Standard/Laser/Homing rockets")]
    public void ProjectBrutality_RocketLauncherFiringAndModes()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world) || world == null)
            return;
        try
        {
            // Skip intro helmet animation so weapon select/respect runs immediately.
            var introDef = world.EntityManager.DefinitionComposer.GetByName("IntroductionSequence");
            if (introDef != null)
                world.Player.GiveItem(introDef, null);

            var rlDef = world.EntityManager.DefinitionComposer.GetByName("PB_RocketLauncher");
            rlDef.Should().NotBeNull("PB_RocketLauncher definition must exist");
            world.Player.Inventory.Weapons.GetWeaponSlot(rlDef!).Slot.Should().Be(6,
                "PB_RocketLauncher must be in slot 6 per PB_PlayerPrawn");
            world.Player.Inventory.Weapons.GetWeaponDefinitionNames().Should().NotContain(
                n => n.Equals("RocketLauncher", StringComparison.OrdinalIgnoreCase) ||
                     n.Equals("PlasmaRifle", StringComparison.OrdinalIgnoreCase),
                "custom Player.WeaponSlot definitions must not be polluted with vanilla GameInfo weapons");
            world.Player.GiveItem(rlDef!, null).Should().BeTrue();
            var rlWep = world.Player.Inventory.Weapons.GetWeapon("PB_RocketLauncher");
            rlWep.Should().NotBeNull();

            // Select PB_RocketLauncher naturally and tick through Select -> Ready -> WeaponRespect -> ReadyToFire.
            world.Player.ChangeWeapon(rlWep!);
            for (int t = 0; t < 160; t++)
                world.Tick();

            world.Player.Weapon.Should().BeSameAs(rlWep);
            var rlObj = world.ZScriptRuntime!.WrapWeapon(rlWep!);
            rlObj.Should().NotBeNull();
            var modeField = rlObj!.Class.FindField("rocketLauncherMode");
            modeField.Should().NotBeNull();
            rlObj.GetScriptField(modeField!).StringVal.Should().Be("Standard",
                "WeaponRespect must set rocketLauncherMode to Standard");

            int roundsBefore = world.Player.Inventory.CheckInventory("RocketRounds");
            roundsBefore.Should().BeGreaterThanOrEqualTo(3, "player must start with loaded RocketRounds");

            // 1. Standard mode: pressing Attack must pass LockOn_Check (mode != "Homing"), consume 1 RocketRounds,
            // and spawn a forward-moving PB_Rocket projectile.
            var seenIds = new HashSet<int>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                seenIds.Add(ent.Id);

            var spawnedStandard = new List<Helion.World.Entities.Entity>();
            for (int t = 0; t < 35; t++)
            {
                if (t < 3)
                    world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                else
                    world.Player.TickCommand.Clear();
                world.Tick();

                for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                {
                    if (!ent.IsDisposed && seenIds.Add(ent.Id) &&
                        ent.Definition.Name.Equals("PB_Rocket", StringComparison.OrdinalIgnoreCase))
                    {
                        spawnedStandard.Add(ent);
                    }
                }
            }

            spawnedStandard.Should().HaveCount(1,
                "Standard mode must fire exactly 1 PB_Rocket (not jump to CantFire or fire all 3 modes)");
            world.Player.Inventory.CheckInventory("RocketRounds").Should().Be(roundsBefore - 1,
                "firing 1 rocket must consume 1 RocketRounds");

            // 2. Laser mode: switching rocketLauncherMode to "Laser" must fire PB_GuidedRocket (not PB_Rocket).
            rlObj.SetScriptField(modeField!, Helion.ZScript.Runtime.ZScriptValue.FromString("Laser"));
            for (int t = 0; t < 30; t++)
                world.Tick();

            var spawnedLaser = new List<Helion.World.Entities.Entity>();
            for (int t = 0; t < 35; t++)
            {
                if (t < 3)
                    world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                else
                    world.Player.TickCommand.Clear();
                world.Tick();

                for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                {
                    if (!ent.IsDisposed && seenIds.Add(ent.Id) &&
                        (ent.Definition.Name.Equals("PB_GuidedRocket", StringComparison.OrdinalIgnoreCase) ||
                         ent.Definition.Name.Equals("PB_Rocket", StringComparison.OrdinalIgnoreCase)))
                    {
                        spawnedLaser.Add(ent);
                    }
                }
            }

            spawnedLaser.Select(e => e.Definition.Name).Should().ContainSingle(
                n => n.Equals("PB_GuidedRocket", StringComparison.OrdinalIgnoreCase),
                "Laser mode must fire PB_GuidedRocket");

            // 3. Homing mode without painted lock-on targets must jump to CantFire and NOT fire any rocket.
            rlObj.SetScriptField(modeField!, Helion.ZScript.Runtime.ZScriptValue.FromString("Homing"));
            for (int t = 0; t < 30; t++)
                world.Tick();

            int roundsBeforeHoming = world.Player.Inventory.CheckInventory("RocketRounds");
            var spawnedHomingNoLock = new List<string>();
            for (int t = 0; t < 25; t++)
            {
                if (t < 3)
                    world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                else
                    world.Player.TickCommand.Clear();
                world.Tick();

                for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                {
                    if (!ent.IsDisposed && seenIds.Add(ent.Id) &&
                        (ent.Definition.Name.Equals("PB_Rocket", StringComparison.OrdinalIgnoreCase) ||
                         ent.Definition.Name.Equals("PB_GuidedRocket", StringComparison.OrdinalIgnoreCase) ||
                         ent.Definition.Name.Equals("PB_HomingRocket_1", StringComparison.OrdinalIgnoreCase)))
                    {
                        spawnedHomingNoLock.Add(ent.Definition.Name);
                    }
                }
            }

            spawnedHomingNoLock.Should().BeEmpty("Homing mode without lock-on targets must jump to CantFire");
            world.Player.Inventory.CheckInventory("RocketRounds").Should().Be(roundsBeforeHoming);

            // 4. Verify A_JumpIfTargetInLOS expression evaluation for player weapon lock-on detection.
            var zDef = world.EntityManager.DefinitionComposer.GetByName("PB_ZombieMan");
            zDef.Should().NotBeNull();
            double aimRad = world.Player.AngleRadians;
            var targetPos = new Helion.Geometry.Vectors.Vec3D(
                world.Player.Position.X + Math.Cos(aimRad) * 140.0,
                world.Player.Position.Y + Math.Sin(aimRad) * 140.0,
                world.Player.Position.Z);
            var zombie = world.EntityManager.Create(zDef!, targetPos, 0, aimRad, 0, default);
            zombie.Should().NotBeNull();
            world.Player.PitchRadians = 0;

            Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression(
                "A_JumpIfTargetInLOS(\"NULL\", 0, JLOSF_NOAUTOAIM)", world.Player).Should().Be(1.0,
                "A_JumpIfTargetInLOS must detect shootable enemy straight under crosshair");

            world.Player.AngleRadians = aimRad + Math.PI;
            Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression(
                "A_JumpIfTargetInLOS(\"NULL\", 0, JLOSF_NOAUTOAIM)", world.Player).Should().Be(0.0,
                "A_JumpIfTargetInLOS must return false when looking away from target");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality: gibs and shootable corpses on Doom II MAP05 lift do not keep lifts stuck")]
    public void ProjectBrutality_GibsDoNotBlockLifts()
    {
        if (!TryLoadProjectBrutalityMap("MAP05", out var archives, out _, out var world))
            return;

        try
        {
            world!.Should().NotBeNull();
            var player = world!.Player;

            // Find the opening lift in MAP05 (sector 119, tag 2, floor 160 -> 96, bordering low-ceiling tunnel sector 116 with ceil 160)
            var triggerLine = world.Lines
                .Where(l => l.Special != null && l.SectorTag > 0 &&
                    (l.Special.LineSpecialType.ToString().Contains("Plat", StringComparison.OrdinalIgnoreCase) ||
                     l.Special.LineSpecialType.ToString().Contains("Lift", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(l => double.Hypot((l.Segment.Start.X + l.Segment.End.X) * 0.5 - player.Position.X,
                                           (l.Segment.Start.Y + l.Segment.End.Y) * 0.5 - player.Position.Y))
                .First();
            var liftSector = world.Sectors.First(s => s.Tag == triggerLine.SectorTag);
            double origFloorZ = liftSector.Floor.Z;

            // Find the lift edge bordering the lowest adjacent ceiling (where overhanging entities hit ceilingz during ascent)
            Helion.World.Geometry.Lines.Line? edgeLine = null;
            Helion.World.Geometry.Sectors.Sector? adjSector = null;
            foreach (var line in liftSector.Lines)
            {
                if (line.Back == null)
                    continue;
                var other = line.Front.Sector == liftSector ? line.Back.Sector : line.Front.Sector;
                if (adjSector == null || other.Ceiling.Z < adjSector.Ceiling.Z)
                {
                    edgeLine = line;
                    adjSector = other;
                }
            }

            edgeLine.Should().NotBeNull();
            double ex = (edgeLine!.Segment.Start.X + edgeLine.Segment.End.X) * 0.5;
            double ey = (edgeLine.Segment.Start.Y + edgeLine.Segment.End.Y) * 0.5;
            var activateCtx = triggerLine.Flags.Activations.HasFlag(Helion.Maps.Specials.LineActivations.CrossLine)
                ? Helion.World.Physics.ActivationContext.CrossLine
                : Helion.World.Physics.ActivationContext.UseLine;

            // 1. Verify each PB gib / shootable corpse actor class placed on the lift edge does NOT block the lift:
            //    - PB_Intestine (+NOBLOCKMAP +MOVEWITHSECTOR +SHOOTABLE -SOLID +MISSILE)
            //    - PB_XDeath2   (+NOBLOCKMAP +MOVEWITHSECTOR +SHOOTABLE -SOLID +MISSILE)
            //    - PB_GibArm    (-NOBLOCKMAP +MOVEWITHSECTOR +SHOOTABLE -SOLID)
            //    - DeadZombieman1 (-NOBLOCKMAP +MOVEWITHSECTOR +SHOOTABLE -SOLID +CORPSE Health=300 Crush:)
            string[] gibClasses = ["PB_Intestine", "PB_XDeath2", "PB_GibArm", "DeadZombieman1"];
            var spawnedGibs = new List<Helion.World.Entities.Entity>();
            foreach (var cls in gibClasses)
            {
                var def = world.EntityManager.DefinitionComposer.GetByName(cls);
                def.Should().NotBeNull($"{cls} must exist in Project Brutality");
                // Spawn slightly above floor so missile-type gibs land naturally as in combat
                var ent = world.EntityManager.Create(def!, new Helion.Geometry.Vectors.Vec3D(ex, ey, liftSector.Floor.Z + 12), 0, 0, 0, default);
                ent.Should().NotBeNull();
                spawnedGibs.Add(ent!);
            }

            // Also gib a PB_ZombieMan right over the lift edge to spawn a full real combat shower of gibs & blood
            var zDef = world.EntityManager.DefinitionComposer.GetByName("PB_ZombieMan");
            zDef.Should().NotBeNull();
            var doomedZombie = world.EntityManager.Create(zDef!, new Helion.Geometry.Vectors.Vec3D(ex, ey, liftSector.Floor.Z), 0, 0, 0, default);
            doomedZombie.Should().NotBeNull();
            world.DamageEntity(doomedZombie!, player, 500, Helion.World.DamageType.AlwaysApply);

            for (int t = 0; t < 45; t++)
                world.Tick();

            var deadCorpse = spawnedGibs.Last();

            world.ActivateSpecialLine(player, triggerLine, activateCtx, player.Position.X, player.Position.Y).Should().BeTrue();
            liftSector.ActiveFloorMove.Should().NotBeNull("lift must activate");

            double minFloorZ = liftSector.Floor.Z;
            int blockedTicks = 0;
            for (int t = 0; t < 400 && liftSector.ActiveFloorMove != null; t++)
            {
                world.Tick();
                if (liftSector.Floor.Z < minFloorZ)
                    minFloorZ = liftSector.Floor.Z;
                if (liftSector.ActiveFloorMove != null &&
                    (liftSector.ActiveFloorMove.MoveStatus & Helion.World.Physics.SectorMoveStatus.Blocked) != 0)
                {
                    blockedTicks++;
                }
            }

            // Tick a few frames after the lift finishes so Crush: 1-tic animations finish their Stop;
            for (int t = 0; t < 5; t++)
                world.Tick();

            output.WriteLine($"Gibs lift run: floor={liftSector.Floor.Z} (orig={origFloorZ}, min={minFloorZ}) active={liftSector.ActiveFloorMove != null} blockedTicks={blockedTicks} corpseCrushGiblets={deadCorpse.Flags.CrushGiblets()} sprite={deadCorpse.FrameState.Frame.Sprite}");
            minFloorZ.Should().BeLessThan(origFloorZ, "lift should have lowered first");
            liftSector.ActiveFloorMove.Should().BeNull("lift must complete its cycle and not get stuck looping");
            liftSector.Floor.Z.Should().Be(origFloorZ, "lift must return all the way back to its original floor height");
            blockedTicks.Should().Be(0, "gibs and shootable corpses must not block the rising lift");
            deadCorpse.Flags.CrushGiblets().Should().BeTrue("DeadZombieman1 (+CORPSE with Crush:) should enter its Crush: state rather than blocking");
            deadCorpse.Flags.Shootable().Should().BeFalse("crushed corpse should no longer be shootable");
            deadCorpse.Flags.Solid().Should().BeFalse("crushed corpse should remain non-solid");
            deadCorpse.Height.Should().Be(0, "crushed corpse height should flatten to 0");
            deadCorpse.FrameState.Frame.Sprite.Should().Be("POSC", "DeadZombieman1 Crush: state should display the flattened POSC sprite");

            // 2. Sanity check: a living +SOLID +SHOOTABLE monster on the same lift edge MUST still block the lift!
            var livingZombie = world.EntityManager.Create(zDef!, new Helion.Geometry.Vectors.Vec3D(ex, ey, liftSector.Floor.Z), 0, 0, 0, default);
            livingZombie.Should().NotBeNull();
            livingZombie!.Flags.Solid().Should().BeTrue();
            livingZombie.Flags.Shootable().Should().BeTrue();

            world.ActivateSpecialLine(player, triggerLine, activateCtx, player.Position.X, player.Position.Y).Should().BeTrue();
            liftSector.ActiveFloorMove.Should().NotBeNull();

            int livingBlockedTicks = 0;
            for (int t = 0; t < 250 && liftSector.ActiveFloorMove != null; t++)
            {
                world.Tick();
                if (liftSector.ActiveFloorMove != null &&
                    (liftSector.ActiveFloorMove.MoveStatus & Helion.World.Physics.SectorMoveStatus.Blocked) != 0)
                {
                    livingBlockedTicks++;
                    break;
                }
            }

            livingBlockedTicks.Should().BeGreaterThan(0, "a living solid+shootable monster overhanging a low ceiling must still block the rising lift");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    private sealed class DetailedRecordingScreenDrawer : IZScriptScreenDrawer
    {
        public int Width => 1280;
        public int Height => 720;
        public List<(string Font, int Color, double X, double Y, string Text)> TextCalls { get; } = [];
        public List<(int TexIdx, double X, double Y, float Alpha, ZScriptDrawOptions Options)> TextureCalls { get; } = [];

        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height) { }
        public void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255) { }
        public void DrawText(string fontName, int translationColor, double x, double y, string text)
            => TextCalls.Add((fontName, translationColor, x, y, text));
        public void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options)
            => TextCalls.Add((fontName, translationColor, x, y, text));
        public void DrawTexture(int textureIndex, double x, double y)
            => TextureCalls.Add((textureIndex, x, y, 1f, ZScriptDrawOptions.Default));
        public void DrawTexture(int textureIndex, double x, double y, in ZScriptDrawOptions options)
            => TextureCalls.Add((textureIndex, x, y, options.Alpha, options));
        public void DrawShape(int textureIndex, ZScriptShape2D shape, in ZScriptDrawOptions options) { }
    }

    [Fact(DisplayName = "Project Brutality: ZScript HUD fonts, interpolators, and ammo bars render properly after loading a saved game")]
    public void ProjectBrutality_HudRendersCorrectlyAfterSaveGameLoad()
    {
        if (!TryLoadProjectBrutalityMap("MAP05", out var archives1, out _, out var world1))
            return;

        ArchiveCollection? archives2 = null;
        SinglePlayerWorld? world2 = null;
        try
        {
            world1!.Should().NotBeNull();
            world1!.Config.Keys.SetInitialDefaultKeyBindings();
            var p1 = world1!.Player;

            // Give PB_Minigun + ammo + armor and equip PB_Minigun immediately
            var minigunDef = world1.EntityManager.DefinitionComposer.GetByName("PB_Minigun");
            var ammoDef = world1.EntityManager.DefinitionComposer.GetByName("PB_HighCalMag");
            var armorDef = world1.EntityManager.DefinitionComposer.GetByName("PB_BlueArmor");
            minigunDef.Should().NotBeNull();
            ammoDef.Should().NotBeNull();
            p1.GiveItem(ammoDef!, null, amount: 100);
            p1.GiveItem(minigunDef!, null);
            if (armorDef != null)
                p1.GiveItem(armorDef, null);
            var w1 = p1.Inventory.Weapons.GetWeapon("PB_Minigun");
            w1.Should().NotBeNull();
            p1.Weapon = w1;
            p1.AnimationWeapon = w1;
            p1.PendingWeapon = null;
            // Remove intro camera token if present so helmet sequence completes
            p1.Inventory.Remove("sae_extcam", 99);
            for (int t = 0; t < 50; t++)
                world1.Tick();

            // Check HUD before save
            {
                var rt1 = world1.ZScriptRuntime!;
                var sb1 = rt1.StatusBarObject!;
                ZScriptValue F1(string n) => sb1.Class.FindField(n) is { } f ? sb1.GetScriptField(f) : ZScriptValue.Null;
                var df1 = F1("mDefaultFont").RefVal as ZScriptObject;
                var hi1 = F1("mHealthInterpolator").RefVal as ZScriptObject;
                output.WriteLine($"BEFORE SAVE: weap={(F1("weap").RefVal as ZScriptObject)?.Class.Name ?? "NULL"} pbWeap={(F1("pbWeap").RefVal as ZScriptObject)?.Class.Name ?? "NULL"} Primary={(F1("Primary").RefVal as ZScriptObject)?.Class.Name ?? "NULL"} mDefaultFontHost={df1?.NativeHost?.GetType().Name ?? "NULL"} mHealthInterpHost={hi1?.NativeHost?.GetType().Name ?? "NULL"} intHealth={F1("intHealth").AsInt()} intAmmo1={F1("intAmmo1").AsInt()} m0to1={F1("m0to1Float").AsDouble()}");
                var d1 = new DetailedRecordingScreenDrawer();
                rt1.RenderOverlay(d1, new ZScriptVec3(p1.Position.X, p1.Position.Y, p1.Position.Z), 0, 0, 0, 1.0, p1, 1);
                output.WriteLine($"BEFORE SAVE TextCalls ({d1.TextCalls.Count}): " + string.Join("; ", d1.TextCalls.Select(c => $"[{c.Font} cr={c.Color} '{c.Text}']")));
                var t1 = d1.TextureCalls.Select(c => rt1.TryGetTextureInfo(c.TexIdx, out var n, out _, out _) ? n : $"#{c.TexIdx}").Distinct().ToList();
                output.WriteLine($"BEFORE SAVE Textures ({t1.Count}): " + string.Join(", ", t1.Take(35)));
            }

            // Save world model (simulating saving a game)
            var worldModel = world1.ToWorldModel();
            world1.Dispose();
            world1 = null;
            archives1!.Dispose();
            archives1 = null;

            // Fresh archive + world loaded from saved WorldModel (simulating launching Helion and loading save for the first time)
            string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
            string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
            var config = WorldAllocator.CreateConfig();
            config.Keys.SetInitialDefaultKeyBindings();
            archives2 = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path!), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives2.Load([pbPath!], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();
            var mapDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var skillDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives2.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var map = archives2.FindMap("MAP05")!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP05", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            world2 = WorldLayer.CreateWorldGeometry(new GlobalData(), config, new MockAudioSystem(), archives2,
                new Profiler(), mapDef, skillDef, outputMap, null, worldModel, new DoomRandom(12345), unitTest: true)!;
            world2.Start(worldModel);
            world2.Finalize(false);

            for (int t = 0; t < 15; t++)
                world2.Tick();

            var rt = world2.ZScriptRuntime!;
            var sb = rt.StatusBarObject!;
            sb.Should().NotBeNull();

            ZScriptValue GetSbField(string name)
            {
                var f = sb.Class.FindField(name);
                return f != null ? sb.GetScriptField(f) : ZScriptValue.Null;
            }

            var defaultFont = GetSbField("mDefaultFont").RefVal as ZScriptObject;
            var boldFont = GetSbField("mBoldFont").RefVal as ZScriptObject;
            var healthInterp = GetSbField("mHealthInterpolator").RefVal as ZScriptObject;
            var armorInterp = GetSbField("mArmorInterpolator").RefVal as ZScriptObject;
            var ammo1Interp = GetSbField("mAmmo1Interpolator").RefVal as ZScriptObject;
            var weapObj = GetSbField("weap").RefVal as ZScriptObject;
            var pbWeapObj = GetSbField("pbWeap").RefVal as ZScriptObject;
            var primaryObj = GetSbField("Primary").RefVal as ZScriptObject;
            var intHealth = GetSbField("intHealth").AsInt();
            var intArmor = GetSbField("intArmor").AsInt();
            var intAmmo1 = GetSbField("intAmmo1").AsInt();
            var m0to1 = GetSbField("m0to1Float").AsDouble();
            var playerAlpha = GetSbField("playerAlpha").AsDouble();
            var playerBoxAlpha = GetSbField("playerBoxAlpha").AsDouble();

            output.WriteLine($"AFTER LOAD: sb={sb.Class.Name} mDefaultFontHost={defaultFont?.NativeHost?.GetType().Name ?? "NULL"} mBoldFontHost={boldFont?.NativeHost?.GetType().Name ?? "NULL"} mHealthInterpHost={healthInterp?.NativeHost?.GetType().Name ?? "NULL"} mArmorInterpHost={armorInterp?.NativeHost?.GetType().Name ?? "NULL"} mAmmo1InterpHost={ammo1Interp?.NativeHost?.GetType().Name ?? "NULL"}");
            output.WriteLine($"  weap={weapObj?.Class.Name ?? "NULL"} pbWeap={pbWeapObj?.Class.Name ?? "NULL"} Primary={primaryObj?.Class.Name ?? "NULL"} intHealth={intHealth} intArmor={intArmor} intAmmo1={intAmmo1} m0to1={m0to1} playerAlpha={playerAlpha} playerBoxAlpha={playerBoxAlpha}");

            var drawer = new DetailedRecordingScreenDrawer();
            rt.RenderOverlay(drawer, new ZScriptVec3(world2.Player.Position.X, world2.Player.Position.Y, world2.Player.Position.Z), 0, 0, 0, 1.0, world2.Player, 1);

            output.WriteLine($"  AFTER LOAD TextCalls ({drawer.TextCalls.Count}): " + string.Join("; ", drawer.TextCalls.Select(c => $"[{c.Font} cr={c.Color} '{c.Text}']")));
            var texNames = drawer.TextureCalls
                .Select(c => rt.TryGetTextureInfo(c.TexIdx, out var n, out _, out _) ? $"{n}@{c.Alpha:F2}" : $"#{c.TexIdx}")
                .Distinct()
                .ToList();
            output.WriteLine($"  AFTER LOAD Textures ({texNames.Count} distinct): " + string.Join(", ", texNames.Take(40)));

            defaultFont?.NativeHost.Should().NotBeNull("mDefaultFont must have its Font NativeHost initialized after savegame load");
            boldFont?.NativeHost.Should().NotBeNull("mBoldFont must have its Font NativeHost initialized after savegame load");
            healthInterp?.NativeHost.Should().NotBeNull("mHealthInterpolator must have its DynamicValueInterpolatorState initialized after savegame load");
            armorInterp?.NativeHost.Should().NotBeNull("mArmorInterpolator must have its DynamicValueInterpolatorState initialized after savegame load");
            ammo1Interp?.NativeHost.Should().NotBeNull("mAmmo1Interpolator must have its DynamicValueInterpolatorState initialized after savegame load");
            pbWeapObj.Should().NotBeNull("PB_Minigun must still cast to PB_WeaponBase after savegame load");
            intHealth.Should().BeGreaterThan(0, "health bar interpolator must track player health after savegame load");
            intAmmo1.Should().BeGreaterThan(0, "ammo bar interpolator must track primary ammo after savegame load");
            drawer.TextCalls.Should().Contain(c => c.Font.Equals("PBFONT", StringComparison.OrdinalIgnoreCase),
                "HUD numbers must draw with PBFONT, not fallback SmallFont");
            texNames.Should().Contain(n => n.StartsWith("BARBACY1", StringComparison.OrdinalIgnoreCase) || n.StartsWith("AMMOIC1", StringComparison.OrdinalIgnoreCase),
                "PB_Minigun ammo panel graphics must render after savegame load");
        }
        finally
        {
            world1?.Dispose();
            world2?.Dispose();
            archives1?.Dispose();
            archives2?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality: Specials Wheel and weapon mode switching work via +pb_specialwheel across weapons and savegame loads")]
    public void ProjectBrutality_WeaponModeSwitchingWorksFreshAndAfterSaveLoad()
    {
        if (!TryLoadProjectBrutalityMap("MAP05", out var archives1, out _, out var world1))
            return;

        ArchiveCollection? archives2 = null;
        SinglePlayerWorld? world2 = null;
        try
        {
            world1!.Should().NotBeNull();
            world1!.Config.Keys.SetInitialDefaultKeyBindings();
            var p1 = world1!.Player;
            p1.Inventory.Remove("sae_extcam", 99);

            // Give Minigun, RocketLauncher, Pistol, Shotgun, DMR + ammo
            void Give(string name, int amount = 1)
            {
                var def = world1.EntityManager.DefinitionComposer.GetByName(name);
                def.Should().NotBeNull($"actor {name} must exist");
                p1.GiveItem(def!, null, amount: amount);
            }

            Give("PB_HighCalMag", 100);
            Give("PB_RocketAmmo", 20);
            Give("PB_Shell", 40);
            Give("PB_LowCalMag", 100);
            Give("IntroductionSequence", 1);
            Give("PB_Minigun", 1);
            Give("PB_RocketLauncher", 1);
            Give("PB_Shotgun", 1);
            Give("PB_Pistol", 1);

            for (int t = 0; t < 20; t++) world1.Tick();

            var rt1 = world1.ZScriptRuntime!;
            var gb1 = rt1.Events.Handlers.FirstOrDefault(h => h.Class.Name.Equals("gb_EventHandler", StringComparison.OrdinalIgnoreCase));
            gb1.Should().NotBeNull("gb_EventHandler must be registered");
            bool gbInit1 = gb1!.Class.FindField("mIsInitialized") is { } fInit && gb1.GetScriptField(fInit).AsBool();
            output.WriteLine($"gb_EventHandler initialized={gbInit1}, levelTime={world1.LevelTime}");
            gbInit1.Should().BeTrue();

            void EquipAndSettle(SinglePlayerWorld w, string weaponName)
            {
                var plr = w.Player;
                var wep = plr.Inventory.Weapons.GetWeapon(weaponName);
                wep.Should().NotBeNull($"{weaponName} must be owned");
                plr.Weapon = wep;
                plr.AnimationWeapon = wep;
                plr.PendingWeapon = null;
                wep!.FrameState.SetState(plr, wep.Definition, "Ready", warn: false);
                plr.Inventory.Remove("CantWeaponSpecial", 99);
                plr.Inventory.Remove("GoWeaponSpecialAbility", 99);
                for (int t = 0; t < 120 && !wep.ReadyState; t++) w.Tick();
                for (int t = 0; t < 5; t++) w.Tick();
            }

            // 1. Test PB_Minigun: default is Gatling (ChainGunMode==0); select slot 1 (525 RPM Mode) via Specials Wheel -> ChainGunMode==1, then slot 2 -> ChainGunMode==0
            EquipAndSettle(world1, "PB_Minigun");
            var minigunObj = rt1.WrapWeapon(p1.Weapon!);
            bool mgUsesWheel = minigunObj!.Class.FindField("hasWheelSpecial") is { } fUw && minigunObj.GetScriptField(fUw).AsBool();
            var mgWheelInfo = minigunObj.Class.FindField("wheelinfo") is { } fWi ? minigunObj.GetScriptField(fWi) : ZScriptValue.Null;
            output.WriteLine($"PB_Minigun: hasWheelSpecial={mgUsesWheel}, wheelinfo={(mgWheelInfo.RefVal as ZScriptClass)?.Name ?? "NULL"}, ready={p1.Weapon!.ReadyState}, sprite={p1.Weapon.FrameState.Frame.Sprite}, tics={p1.Weapon.FrameState.CurrentTick}");
            mgUsesWheel.Should().BeTrue("PB_Minigun declares PB_WeaponBase.UsesWheel 1");

            int beforeChaingun = p1.Inventory.Amount("ChainGunMode");
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            world1.Tick();
            var dOpen = new DetailedRecordingScreenDrawer();
            rt1.RenderOverlay(dOpen, new ZScriptVec3(p1.Position.X, p1.Position.Y, p1.Position.Z), 0, 0, 0, 1.0, p1, 1);
            var openTex = dOpen.TextureCalls.Select(c => rt1.TryGetTextureInfo(c.TexIdx, out var n, out _, out _) ? n : $"#{c.TexIdx}").Distinct().ToList();
            var handDraws = dOpen.TextureCalls.Where(c => rt1.TryGetTextureInfo(c.TexIdx, out var n, out _, out _) && n.Equals("gb_hand", StringComparison.OrdinalIgnoreCase)).ToList();
            handDraws.Should().NotBeEmpty("Specials Wheel must draw gb_hand sector dividers");
            handDraws.Should().Contain(c => Math.Abs(c.Options.Rotate) > 10.0 && c.Options.DestHeightF > 0,
                "gb_hand must receive parsed DTA_Rotate and DTA_DestHeightF options");
            output.WriteLine($"PB_Minigun wheel open: globalFreeze={rt1.GlobalFreeze}, cheats={p1.ScriptCheatsMask}, psprTics={p1.Weapon.FrameState.CurrentTick}, handRot=[{string.Join(", ", handDraws.Select(h => $"{h.Options.Rotate:F1}@h={h.Options.DestHeightF:F1}"))}], textures={openTex.Count} [{string.Join(", ", openTex.Where(t => t.Contains("gb_", StringComparison.OrdinalIgnoreCase) || t.Contains("minigun", StringComparison.OrdinalIgnoreCase)).Take(12))}], text=[{string.Join("; ", dOpen.TextCalls.Select(t => t.Text).Take(10))}]");
            rt1.GlobalFreeze.Should().BeTrue("Opening Specials Wheel must freeze level");

            // Select slot 1 (525 RPM / Chaingun) via InputProcess
            bool slotConsumed = rt1.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.One, '1');
            slotConsumed.Should().BeTrue();
            world1.Tick();
            // Confirm via key-up (pb_special_wheel_up)
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
            output.WriteLine($"PB_Minigun immediately after key-up: GoSpecial={p1.Inventory.Amount("GoWeaponSpecialAbility")}, SelChaingun={p1.Inventory.Amount("SelectMinigun_Chaingun")}, psprTics={p1.Weapon.FrameState.CurrentTick}");
            for (int t = 0; t < 40; t++) world1.Tick();
            int afterChaingun = p1.Inventory.Amount("ChainGunMode");
            string centerPrint = world1.AcsExecutor.Hud.KeyedMessages.FirstOrDefault(m => m.Id == Helion.ACS.AcsHudState.CenterPrintMessageId)?.Text ?? string.Empty;
            output.WriteLine($"PB_Minigun after slot 1 confirm: globalFreeze={rt1.GlobalFreeze}, cheats={p1.ScriptCheatsMask}, psprTics={p1.Weapon.FrameState.CurrentTick}, sprite={p1.Weapon.FrameState.Frame.Sprite}, ChainGunMode={beforeChaingun}->{afterChaingun}, GoSpecial={p1.Inventory.Amount("GoWeaponSpecialAbility")}, centerPrint='{centerPrint}'");
            rt1.GlobalFreeze.Should().BeFalse("Closing Specials Wheel must thaw level");
            (p1.ScriptCheatsMask & (64 | 2048)).Should().Be(0, "Closing Specials Wheel must unfreeze player cheats");
            afterChaingun.Should().Be(1, "Selecting slot 1 (525 RPM Mode) on PB_Minigun must enable ChainGunMode");
            centerPrint.Should().Contain("525 RPM", "A_Print('$PB_MINIGUN_CHAINGUN') must resolve via LANGUAGE instead of printing raw key");

            // Now switch back to Gatling via mouse wheel scroll (weapNext) + Left Click (+attack) confirm
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            world1.Tick();
            bool scrollConsumed = rt1.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.MouseWheelUp, 0);
            scrollConsumed.Should().BeTrue("MouseWheelUp (weapNext) must advance Specials Wheel selection");
            bool clickConsumed = rt1.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.MouseLeft, 0);
            clickConsumed.Should().BeTrue("MouseLeft (+attack) must confirm Specials Wheel selection");
            for (int t = 0; t < 40; t++) world1.Tick();
            int afterBackToGatling = p1.Inventory.Amount("ChainGunMode");
            output.WriteLine($"PB_Minigun after scroll+click confirm: ChainGunMode={afterBackToGatling}");
            afterBackToGatling.Should().Be(0, "Selecting Gatling (1050-2100 RPM Mode) on PB_Minigun must clear ChainGunMode");

            // 2. Test PB_RocketLauncher: switch via mouse movement inside wheel + key-up!
            // Also verify camera render angle stays locked while CF_TOTALLYFROZEN is active during mouse movement.
            EquipAndSettle(world1, "PB_RocketLauncher");
            var rlObj = rt1.WrapWeapon(p1.Weapon!);
            var rlModeBefore = rlObj!.Class.FindField("rocketLauncherMode") is { } fRlm ? rlObj.GetScriptField(fRlm).AsString() : "?";
            output.WriteLine($"PB_RocketLauncher settled: ready={p1.Weapon!.ReadyState}, sprite={p1.Weapon.FrameState.Frame.Sprite}, tics={p1.Weapon.FrameState.CurrentTick}, modeBefore={rlModeBefore}");
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            world1.Tick();
            double lockedYaw = p1.AngleRadians;
            // Simulate mouse right movement (negative MouseAngle in Helion -> positive mX in Gearbox wheel)
            for (int t = 0; t < 4; t++)
            {
                p1.ViewAngleRadians = -0.35;
                p1.ViewPitchRadians = 0.0;
                // Camera render yaw must stay locked to AngleRadians (not jitter with ViewAngleRadians) while wheel freezes player
                var cam = p1.GetCamera(1.0);
                cam.YawRadians.Should().BeApproximately((float)lockedYaw, 0.01f, "Camera must stay locked while CF_TOTALLYFROZEN is active in Specials Wheel");
                var tc = new TickCommand();
                world1.SetTickCommand(p1, tc);
                world1.Tick();
                rt1.RenderOverlay(new DetailedRecordingScreenDrawer(), new ZScriptVec3(p1.Position.X, p1.Position.Y, p1.Position.Z), 0, 0, 0, 1.0, p1, 1);
            }
            var gbSpMenu = gb1.Class.FindField("mspecialsmenu") is { } fSm ? gb1.GetScriptField(fSm).RefVal as ZScriptObject : null;
            int mouseSelIdx = gbSpMenu?.Class.FindField("mSelectedIndex") is { } fIdx ? gbSpMenu.GetScriptField(fIdx).AsInt() : -1;
            output.WriteLine($"PB_RocketLauncher mouse right -> mSelectedIndex={mouseSelIdx}, modeBefore={rlModeBefore}");
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
            for (int t = 0; t < 60; t++) world1.Tick();
            var rlModeAfter = rlObj.Class.FindField("rocketLauncherMode") is { } fRlm2 ? rlObj.GetScriptField(fRlm2).AsString() : "?";
            output.WriteLine($"PB_RocketLauncher after mouse confirm: modeBefore={rlModeBefore} -> modeAfter={rlModeAfter}");
            rlModeAfter.Should().Be("Homing", "Moving mouse right in RL Specials Wheel must select Homing and switch rocketLauncherMode");

            // 3. Test PB_Pistol (DECORATE wheel weapon): select slot 3 (Silencer) -> SilencerEquipped == 1
            EquipAndSettle(world1, "PB_Pistol");
            p1.Inventory.Amount("SilencerEquipped").Should().Be(0);
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            world1.Tick();
            rt1.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.Three, '3').Should().BeTrue();
            world1.Tick();
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
            for (int t = 0; t < 60; t++) world1.Tick();
            output.WriteLine($"PB_Pistol after slot 3 (Silencer): SilencerEquipped={p1.Inventory.Amount("SilencerEquipped")}");
            p1.Inventory.Amount("SilencerEquipped").Should().Be(1, "Selecting Silencer in PB_Pistol Specials Wheel must equip the suppressor");

            // 4. Test PB_DMR (non-wheel toggle when unupgraded with 2 DMRs): tapping pb_special_wheel toggles DualWieldingDMRs
            Give("PB_DMR", 2);
            EquipAndSettle(world1, "PB_DMR");
            p1.Inventory.Amount("DualWieldingDMRs").Should().Be(0);
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            rt1.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
            for (int t = 0; t < 60; t++) world1.Tick();
            output.WriteLine($"PB_DMR unupgraded special tap: DualWieldingDMRs={p1.Inventory.Amount("DualWieldingDMRs")}");
            p1.Inventory.Amount("DualWieldingDMRs").Should().Be(1, "Pressing +pb_specialwheel on unupgraded PB_DMR with 2 rifles must toggle DualWieldingDMRs");

            // Re-equip RocketLauncher before saving so post-load test switches RL Homing -> Laser
            EquipAndSettle(world1, "PB_RocketLauncher");

            // 5. Test Save + Load mid-level (LevelTime > 1) and verify Specials Wheel STILL works!
            var worldModel = world1.ToWorldModel();
            world1.Dispose(); world1 = null;
            archives1!.Dispose(); archives1 = null;

            string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
            string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
            var config = WorldAllocator.CreateConfig();
            config.Keys.SetInitialDefaultKeyBindings();
            archives2 = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path!), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives2.Load([pbPath!], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();
            var mapDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var skillDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives2.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var map = archives2.FindMap("MAP05")!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP05", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            world2 = WorldLayer.CreateWorldGeometry(new GlobalData(), config, new MockAudioSystem(), archives2,
                new Profiler(), mapDef, skillDef, outputMap, null, worldModel, new DoomRandom(12345), unitTest: true)!;
            world2.Start(worldModel);
            world2.Finalize(false);
            for (int t = 0; t < 15; t++) world2.Tick();

            var rt2 = world2.ZScriptRuntime!;
            var p2 = world2.Player;
            var gb2 = rt2.Events.Handlers.FirstOrDefault(h => h.Class.Name.Equals("gb_EventHandler", StringComparison.OrdinalIgnoreCase));
            bool gbInit2 = gb2 != null && gb2.Class.FindField("mIsInitialized") is { } fInit2 && gb2.GetScriptField(fInit2).AsBool();
            output.WriteLine($"AFTER SAVE LOAD: levelTime={world2.LevelTime}, gbInit2={gbInit2}");
            gbInit2.Should().BeTrue("gb_EventHandler must remain initialized after savegame load");

            // Open Specials Wheel on PB_RocketLauncher after savegame load, select slot 3 (Laser), confirm!
            rt2.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            world2.Tick();
            var dAfter = new DetailedRecordingScreenDrawer();
            rt2.RenderOverlay(dAfter, new ZScriptVec3(p2.Position.X, p2.Position.Y, p2.Position.Z), 0, 0, 0, 1.0, p2, 1);
            rt2.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.Three, '3');
            world2.Tick();
            rt2.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
            for (int t = 0; t < 60; t++) world2.Tick();
            var rlObj2 = rt2.WrapWeapon(p2.Weapon!);
            var rlModePostLoad = rlObj2!.Class.FindField("rocketLauncherMode") is { } fRlm3 ? rlObj2.GetScriptField(fRlm3).AsString() : "?";
            output.WriteLine($"AFTER SAVE LOAD RL: mode={rlModePostLoad}, wheelTexCount={dAfter.TextureCalls.Count}, globalFreeze={rt2.GlobalFreeze}, PB_DMR count={p2.Inventory.CheckInventory("PB_DMR")}");
            rlModePostLoad.Should().Be("Laser", "Selecting slot 3 in RL Specials Wheel after savegame load must switch to Laser mode");
            p2.Inventory.CheckInventory("PB_DMR").Should().Be(2, "Dual-wield weapon stack count (Inventory.MaxAmount 2) must persist across save/load");
        }
        finally
        {
            world1?.Dispose();
            world2?.Dispose();
            archives1?.Dispose();
            archives2?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality: KEYCONF sections expose Activate weapon special in Options -> Keys and override orphaned mod binds")]
    public void ProjectBrutality_KeyConfSectionsExposedInOptionsAndOrphanedBindsOverridden()
    {
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pbPath == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Keys.SetInitialDefaultKeyBindings();
        // Simulate orphaned persisted Doom EXP bindings in config.ini
        config.Keys.Add(Helion.Window.Input.Key.R, "ChangeWepMode");
        config.Keys.Add(Helion.Window.Input.Key.Q, "netevent glory_kill; KickAbility");
        config.Keys.Add(Helion.Window.Input.Key.U, "ShowUpgrades");
        config.Keys.Add(Helion.Window.Input.Key.X, "HookSwitch");
        config.Keys.Add(Helion.Window.Input.Key.H, "DogWhistle");

        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pbPath], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        bool IsActive(string segment)
        {
            int space = segment.IndexOf(' ');
            string verb = space >= 0 ? segment[..space] : segment;
            if (verb.Equals("netevent", StringComparison.OrdinalIgnoreCase) ||
                verb.Equals("event", StringComparison.OrdinalIgnoreCase))
                return archives.HasZScriptEventHandlers();
            return archives.IsModCommandActive(segment);
        }

        var keyConf = archives.Definitions.KeyConf;
        keyConf.KeySections.Should().Contain(s => s.Title.Equals("Project Brutality", StringComparison.OrdinalIgnoreCase));
        keyConf.KeySections.Should().Contain(s => s.Name.Equals("gb_Keys", StringComparison.OrdinalIgnoreCase));

        keyConf.ApplyDefaultBinds(config.Keys, IsActive);

        // Verify orphaned Doom EXP bindings on R, Q, U are overridden in-session without clobbering persistent config.ini
        var effective = config.Keys.GetEffectiveKeyMapping();
        effective.Should().Contain(x => x.Key == Helion.Window.Input.Key.R && x.Command.Equals("+Reload", StringComparison.OrdinalIgnoreCase),
            "Orphaned Doom EXP R -> ChangeWepMode must be session-overridden to +Reload");
        effective.Should().Contain(x => x.Key == Helion.Window.Input.Key.Q && x.Command.Equals("+User4", StringComparison.OrdinalIgnoreCase),
            "Orphaned Doom EXP compound bind Q -> 'netevent glory_kill; KickAbility' must be session-overridden to +User4 (Kick)");
        effective.Should().Contain(x => x.Key == Helion.Window.Input.Key.U && x.Command.Equals("unreloader", StringComparison.OrdinalIgnoreCase),
            "Orphaned Doom EXP U -> ShowUpgrades must be session-overridden to unreloader (Unload Gun)");
        config.Keys.GetKeyMapping().Should().Contain(x => x.Key == Helion.Window.Input.Key.R && x.Command == "ChangeWepMode",
            "Session override must preserve the user's persisted config.ini binding for other mods");

        // Verify Options -> Keys (KeyBindingSection) resolves LANGUAGE labels and displays Project Brutality controls
        var keySection = new Helion.Layer.Options.Sections.KeyBindingSection(config, null!, archives, IsActive);
        var entries = keySection.GetDisplayEntries();

        entries.Should().Contain(e => e.Group == "Weapons And Inventory" && e.Command == "+Reload" && e.Label == "Reload" && e.Keys.Contains(Helion.Window.Input.Key.R));
        entries.Should().Contain(e => e.Group == "Weapons And Inventory" && e.Command == "+Zoom" && e.Label == "Zoom");
        entries.Should().Contain(e => e.Group == "Project Brutality" && e.Command == "+pb_specialwheel" && e.Label == "Activate weapon special");
        entries.Should().Contain(e => e.Group == "Project Brutality" && e.Command == "+pb_equipmenu" && e.Label == "Open equipments wheel");
        entries.Should().Contain(e => e.Group == "Project Brutality" && e.Command == "unreloader" && e.Label == "Unload Gun" && e.Keys.Contains(Helion.Window.Input.Key.U));
        entries.Should().Contain(e => e.Group == "Project Brutality" && e.Command == "+User4" && e.Label == "Kick" && e.Keys.Contains(Helion.Window.Input.Key.Q));
        entries.Should().Contain(e => e.Group == "Project Brutality" && e.Command == "PB_FL_Toggle" && e.Label == "Toggle Flashlight");
        entries.Should().Contain(e => e.Group == "Gearbox Keys" && e.Command == "+gb_toggle_weapon_menu" && e.Label == "Toggle weapon menu");

        // Orphaned commands from other unloaded mods must not clutter or mislead in Options -> Keys
        entries.Should().NotContain(e => e.Command == "ChangeWepMode");
        entries.Should().NotContain(e => e.Command == "HookSwitch");
        entries.Should().NotContain(e => e.Command == "DogWhistle");
    }

    [Fact(DisplayName = "Project Brutality: Powerups render on the floor and health/armor pickups use TEXTURES.pickups scale")]
    public void ProjectBrutality_PowerupsRenderOnFloorAndHealthArmorPickupsAreScaled()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var tm = archives!.TextureManager;
            var composer = world!.EntityManager.DefinitionComposer;

            // 1. Powerups whose sprites exist ONLY via TEXTURES.pickups Sprite definitions (patches in GRAPHICS/HiResPickups/Powerups)
            var powerupActors = new (string ActorName, string ExpectedSpritePrefix, double ExpectedScale)[]
            {
                ("PB_Soulsphere", "SOU1", 1.0 / 3.8),
                ("PB_Megasphere", "MEG4", 1.0 / 3.8),
                ("PB_Invul", "P1NV", 1.0 / 3.8),
                ("PB_BlurSphere", "P1N5", 1.0 / 3.8),
                ("PB_RadSuit", "SU1T", 1.0 / 5.0),
                ("PB_Infrared", "PV1S", 1.0 / 3.3),
                ("PB_AllMap", "PMA1", 1.0 / 3.2),
                ("PB_Berserk", "PST1", 1.0 / 3.3),
            };

            foreach (var (actorName, spritePrefix, expectedScale) in powerupActors)
            {
                var def = composer.GetByName(actorName);
                def.Should().NotBeNull($"Powerup actor {actorName} must exist");
                var ent = world.EntityManager.Create(def!, world.Player.Position + new Vec3D(64, 0, 0), 0, 0, 0, default);
                ent.Should().NotBeNull();
                ent!.FrameState.Frame.Sprite.Should().BeEquivalentTo(spritePrefix,
                    $"{actorName} spawn frame should use sprite {spritePrefix}");

                int spriteIdx = archives.EntityFrameTable.GetSpriteIndex(spritePrefix);
                var spriteDef = tm.GetSpriteDefinition(spriteIdx);
                spriteDef.Should().NotBeNull($"{actorName} sprite {spritePrefix} from TEXTURES.pickups must resolve a SpriteDefinition");
                var rot = spriteDef!.GetSpriteRotation(0, 0);
                rot.Should().NotBeNull($"{actorName} sprite {spritePrefix}A0 must have rotation 0");
                rot!.Texture.Image.Should().NotBeNull($"{actorName} sprite {spritePrefix}A0 image must composite from HiResPickups patches");
                var img = rot.Texture.Image!;
                output.WriteLine($"Powerup {actorName} ({spritePrefix}A0): raw={img.Width}x{img.Height}, transp={img.TransparentPixelCount()}, logical={img.LogicalDimension.Width}x{img.LogicalDimension.Height}, scale=({img.TextureScale.X:F3},{img.TextureScale.Y:F3}), offset=({img.Offset.X},{img.Offset.Y})");
                img.Width.Should().BeGreaterThan(0);
                img.Height.Should().BeGreaterThan(0);
                (img.Width * img.Height - img.TransparentPixelCount()).Should().BeGreaterThan(0,
                    $"{actorName} sprite {spritePrefix}A0 must contain visible non-transparent pixels");
                img.TextureScale.X.Should().BeApproximately(expectedScale, 0.02,
                    $"{actorName} sprite {spritePrefix}A0 must carry XScale-derived TextureScale");
                img.TextureScale.Y.Should().BeApproximately(expectedScale, 0.02,
                    $"{actorName} sprite {spritePrefix}A0 must carry YScale-derived TextureScale");
                world.EntityManager.Destroy(ent);
            }

            // 2. Health, armor, and backpack pickups must override raw unscaled SPRITES/ PNGs with TEXTURES.pickups scaling
            var scaledPickups = new (string SpriteFrame, int MaxLogicalW, int MaxLogicalH, double ExpectedScale)[]
            {
                ("B0N1A0", 20, 20, 1.0 / 5.2),   // Health bonus: 78x79 / 5.2 -> ~15x15
                ("B0N2A0", 14, 18, 1.0 / 2.94),  // Armor bonus: 26x37 / 2.94 -> ~9x13
                ("ST1MA0", 20, 20, 1.0 / 3.5),   // Stimpack: 50x51 / 3.5 -> ~14x15
                ("MED1A0", 36, 24, 1.0 / 3.3),   // Medikit: 100x59 / 3.3 -> ~30x18
                ("4RM1A0", 40, 36, 1.0 / 3.8),   // Green Armor: 129x112 / 3.8 -> ~34x29
                ("4RM2A0", 42, 34, 1.0 / 3.8),   // Blue Armor: 136x107 / 3.8 -> ~36x28
                ("BP4KA0", 34, 38, 1.0 / 10.0),  // Backpack: 277x313 / 10.0 -> ~28x31
            };

            foreach (var (frameName, maxW, maxH, expectedScale) in scaledPickups)
            {
                int spriteIdx = archives.EntityFrameTable.GetSpriteIndex(frameName[..4]);
                var spriteDef = tm.GetSpriteDefinition(spriteIdx);
                spriteDef.Should().NotBeNull($"Pickup sprite {frameName} must resolve a SpriteDefinition");
                var rot = spriteDef!.GetSpriteRotation(frameName[4] - 'A', 0);
                rot.Should().NotBeNull();
                var img = rot!.Texture.Image!;
                img.Should().NotBeNull();
                img.LogicalDimension.Width.Should().BeLessThanOrEqualTo(maxW,
                    $"Pickup {frameName} logical width must be scaled down from raw {img.Width}px");
                img.LogicalDimension.Height.Should().BeLessThanOrEqualTo(maxH,
                    $"Pickup {frameName} logical height must be scaled down from raw {img.Height}px");
                img.TextureScale.X.Should().BeApproximately(expectedScale, 0.02);
                img.TextureScale.Y.Should().BeApproximately(expectedScale, 0.02);
                img.Offset.Y.Should().BeGreaterThan(0, $"Pickup {frameName} must preserve TEXTURES Offset");
                output.WriteLine($"Pickup {frameName}: raw={img.Width}x{img.Height}, logical={img.LogicalDimension.Width}x{img.LogicalDimension.Height}, scale=({img.TextureScale.X:F3},{img.TextureScale.Y:F3}), offset=({img.Offset.X},{img.Offset.Y})");
            }

            // 3. Verify Rotate 90 (TEXTURES.pickups 1SHLA0) and full PK3 patch path (TEXTURES.SGLDrums SGD2A0) composite cleanly
            var rotatedShell = archives.ImageRetriever.GetOnly("1SHLA0", ResourceNamespace.Sprites);
            rotatedShell.Should().NotBeNull();
            (rotatedShell!.Width * rotatedShell.Height - rotatedShell.TransparentPixelCount()).Should().BeGreaterThan(0);

            var sglDrum = archives.ImageRetriever.GetOnly("SGD2A0", ResourceNamespace.Sprites);
            sglDrum.Should().NotBeNull();
            (sglDrum!.Width * sglDrum.Height - sglDrum.TransparentPixelCount()).Should().BeGreaterThan(0);
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality: Lock-on (Homing) Rocket Launcher paints targets and fires homing rockets")]
    public void ProjectBrutality_LockOnHomingRocketLauncherPaintsTargetsAndFiresRockets()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var player = world!.Player;
            var composer = world.EntityManager.DefinitionComposer;

            // Remove intro camera token so weapon states run immediately
            player.Inventory.Remove("sae_extcam", 99);

            // Give Rocket Launcher + ammo and switch directly to Homing mode
            var rlDef = composer.GetByName("PB_RocketLauncher");
            var ammoDef = composer.GetByName("RocketAmmo");
            var roundsDef = composer.GetByName("RocketRounds");
            var homingDef = composer.GetByName("RocketLauncher_Homing");
            rlDef.Should().NotBeNull();
            ammoDef.Should().NotBeNull();
            roundsDef.Should().NotBeNull();
            homingDef.Should().NotBeNull();

            player.GiveItem(ammoDef!, null, amount: 20);
            player.GiveItem(roundsDef!, null, amount: 6);
            player.GiveItem(rlDef!, null);
            player.Inventory.Remove("RocketLauncher_Standard", 99);
            player.Inventory.Remove("RocketLauncher_Laser", 99);
            player.GiveItem(homingDef!, null, amount: 1);

            var rl = player.Inventory.Weapons.GetWeapon("PB_RocketLauncher");
            rl.Should().NotBeNull();
            player.Weapon = rl;
            player.AnimationWeapon = rl;
            player.PendingWeapon = null;
            // Switch Rocket Launcher to Homing mode via PB's real WeaponSpecial state (sets invoker.rocketLauncherMode = "Homing" -> Ready3)
            rl!.FrameState.SetState(player, rl.Definition, "WeaponSpecial");
            for (int t = 0; t < 30; t++)
            {
                player.TickCommand = new TickCommand();
                world.Tick();
            }
            output.WriteLine($"After WeaponSpecial: sprite={rl.FrameState.Frame.Sprite}, overlays={string.Join(",", rl.Overlays?.Keys.ToArray() ?? [])}");

            // Spawn a real shootable PB monster directly in front of the player in the MAP01 starting room
            double aimAngle = player.AngleRadians;
            var targetPos = player.Position + new Vec3D(Math.Cos(aimAngle) * 192.0, Math.Sin(aimAngle) * 192.0, 0);
            var targetDef = composer.GetByName("PB_Imp1") ?? composer.GetByName("PB_Zombieman");
            targetDef.Should().NotBeNull();
            var monster = world.EntityManager.Create(targetDef!, targetPos, 0, aimAngle + Math.PI, 0, default);
            monster.Should().NotBeNull();
            int monsterId = monster!.Id;
            int initialHealth = monster.Health;
            output.WriteLine($"Spawned monster: {monster.Definition.Name}, shootable={monster.Flags.Shootable()}, health={initialHealth}, pos={monster.Position}, height={monster.Height}");

            void AimAt(Helion.World.Entities.Entity target)
            {
                double dx = target.Position.X - player.Position.X;
                double dy = target.Position.Y - player.Position.Y;
                double dist2d = Math.Sqrt(dx * dx + dy * dy);
                double dz = (target.Position.Z + target.Height * 0.5) - (player.Position.Z + player.ViewHeight);
                player.AngleRadians = Math.Atan2(dy, dx);
                player.PitchRadians = Math.Atan2(dz, dist2d);
            }

            // Tick a few frames without pressing AltFire while keeping crosshair on the monster:
            // LockOn_Overlay must acquire LOS, spawn LockOnIndicator, and NOT deal damage (0-damage LockOnPuff).
            bool sawIndicator = false;
            for (int t = 0; t < 10; t++)
            {
                AimAt(monster);
                player.TickCommand = new TickCommand();
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnIndicator", StringComparison.OrdinalIgnoreCase))
                        sawIndicator = true;
                }
            }

            output.WriteLine($"After idle aim: health={monster.Health}/{initialHealth}, sawIndicator={sawIndicator}, overlays={rl.Overlays?.Count ?? 0}, lockTargets={player.Inventory.Amount("RocketLauncher_LockOnTargets")}");
            monster.Health.Should().Be(initialHealth, "aiming in Homing mode must not damage the monster with 0-damage LockOnPuff");
            sawIndicator.Should().BeTrue("aiming at a monster in Homing mode must spawn LockOnIndicator via LockOnPuff XDeath");

            // Press AltFire (Right Click) while aiming at the monster to paint Target #1
            AimAt(monster);
            var altCmd = new TickCommand();
            altCmd.Add(TickCommands.AltAttack);
            player.TickCommand = altCmd;
            world.Tick();

            // Release AltFire and tick a few frames for LockOnPuff_Painted_1 XDeath (3 tics) to paint the target
            bool sawPainted1 = false;
            for (int t = 0; t < 8; t++)
            {
                AimAt(monster);
                player.TickCommand = new TickCommand();
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnIndicator_Painted_1", StringComparison.OrdinalIgnoreCase))
                        sawPainted1 = true;
                }
            }

            int paintedCount1 = player.Inventory.Amount("RocketLauncher_LockOnTargets");
            output.WriteLine($"After 1st AltFire paint: lockTargets={paintedCount1}, sawPainted1={sawPainted1}, frame={rl.FrameState.Frame.Sprite}");
            paintedCount1.Should().Be(1, "pressing AltFire while aiming at a monster must paint 1 lock-on target");
            sawPainted1.Should().BeTrue("painting Target #1 must spawn LockOnIndicator_Painted_1 on the target");

            // Press Fire (Left Click) to launch PB_HomingRocket_1
            bool sawHomingRocket1 = false;
            for (int t = 0; t < 6; t++)
            {
                AimAt(monster);
                var fireCmd = new TickCommand();
                if (t < 2)
                    fireCmd.Add(TickCommands.Attack);
                player.TickCommand = fireCmd;
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("PB_HomingRocket_1", StringComparison.OrdinalIgnoreCase))
                        sawHomingRocket1 = true;
                }
            }

            output.WriteLine($"After Fire (1 target): sawHomingRocket1={sawHomingRocket1}, lockTargets={player.Inventory.Amount("RocketLauncher_LockOnTargets")}, rocketsRemaining={player.Inventory.Amount("RocketRounds")}");
            sawHomingRocket1.Should().BeTrue("pressing Fire with a painted lock-on target must launch PB_HomingRocket_1");
            player.Inventory.Amount("RocketLauncher_LockOnTargets").Should().Be(0, "firing homing rocket must clear RocketLauncher_LockOnTargets");

            // Wait for firing cycle to return to Ready3, then test painting 2 targets -> FireRocket_Double
            for (int t = 0; t < 45; t++)
            {
                player.TickCommand = new TickCommand();
                world.Tick();
            }

            if (monster.IsDisposed || monster.Id != monsterId || monster.IsDead() || !monster.Flags.Shootable())
            {
                monster = world.EntityManager.Create(targetDef!, targetPos, 0, aimAngle + Math.PI, 0, default)!;
                monster.Should().NotBeNull();
                monsterId = monster.Id;
            }

            for (int paintStep = 1; paintStep <= 2; paintStep++)
            {
                AimAt(monster);
                var cmd = new TickCommand();
                cmd.Add(TickCommands.AltAttack);
                player.TickCommand = cmd;
                world.Tick();
                for (int t = 0; t < 28; t++)
                {
                    AimAt(monster);
                    player.TickCommand = new TickCommand();
                    world.Tick();
                }
            }

            int paintedCount2 = player.Inventory.Amount("RocketLauncher_LockOnTargets");
            output.WriteLine($"After 2nd AltFire paint: lockTargets={paintedCount2}, frame={rl.FrameState.Frame.Sprite}");
            paintedCount2.Should().Be(2, "painting twice with >=2 rockets must reach 2 lock-on targets");

            bool sawDoubleRocket1 = false, sawDoubleRocket2 = false;
            for (int t = 0; t < 8; t++)
            {
                AimAt(monster);
                var fireCmd = new TickCommand();
                if (t < 2)
                    fireCmd.Add(TickCommands.Attack);
                player.TickCommand = fireCmd;
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("PB_HomingRocket_1", StringComparison.OrdinalIgnoreCase))
                        sawDoubleRocket1 = true;
                    if (e.Definition.Name.Equals("PB_HomingRocket_2", StringComparison.OrdinalIgnoreCase))
                        sawDoubleRocket2 = true;
                }
            }

            output.WriteLine($"After Fire (2 targets): rocket1={sawDoubleRocket1}, rocket2={sawDoubleRocket2}, lockTargets={player.Inventory.Amount("RocketLauncher_LockOnTargets")}");
            sawDoubleRocket1.Should().BeTrue("firing with 2 painted targets must launch PB_HomingRocket_1");
            sawDoubleRocket2.Should().BeTrue("firing with 2 painted targets must launch PB_HomingRocket_2");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality reloading with empty ammo produces zero stack-limit errors and still reloads when reserve ammo exists")]
    public void ProjectBrutality_ReloadWithEmptyAmmoDoesNotHitStackLimit()
    {
        var memoryTarget = new MemoryTarget("pb041_empty_reload") { Layout = "${level:uppercase=true}|${message}" };
        var oldConfig = LogManager.Configuration;
        var logConfig = oldConfig ?? new LoggingConfiguration();
        logConfig.AddTarget(memoryTarget);
        var rule = new LoggingRule("*", LogLevel.Error, memoryTarget);
        logConfig.LoggingRules.Add(rule);
        LogManager.Configuration = logConfig;

        ArchiveCollection? archives = null;
        SinglePlayerWorld? world = null;
        try
        {
            if (!TryLoadProjectBrutalityMap("MAP01", out archives, out _, out world))
                return;

            var player = world!.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;

            // Equip PB_DMR directly into Ready3 (skipping helmet/weapon-respect intro)
            var dmr = player.Inventory.Weapons.GetWeapon("PB_DMR");
            dmr.Should().NotBeNull("player must start with PB_DMR");
            player.Weapon = dmr;
            player.AnimationWeapon = dmr;
            player.PendingWeapon = null;
            dmr!.FrameState.SetState(player, dmr.Definition, "Ready3", warn: false);
            for (int t = 0; t < 10; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            player.Weapon.Should().NotBeNull();
            player.Weapon!.Definition.Name.Should().BeEquivalentTo("PB_DMR");
            player.Weapon.ReadyState.Should().BeTrue("PB_DMR should reach Ready state");

            // 1. Empty both magazine and reserve ammo and mark chamber/mag empty (exact state after firing dry)
            int curMag = player.Inventory.Amount("DMRAmmo");
            if (curMag > 0)
                player.Inventory.Remove("DMRAmmo", curMag);
            int curReserve = player.Inventory.Amount("PB_HighCalMag");
            if (curReserve > 0)
                player.Inventory.Remove("PB_HighCalMag", curReserve);
            var dmrInst = world.ZScriptRuntime!.WrapWeapon(player.Weapon)!;
            var chamberField = dmrInst.Class.FindField("chamberEmpty");
            var magEmptyField = dmrInst.Class.FindField("magEmpty");
            chamberField.Should().NotBeNull();
            magEmptyField.Should().NotBeNull();
            dmrInst.SetScriptField(chamberField!, ZScriptValue.FromInt(1));
            dmrInst.SetScriptField(magEmptyField!, ZScriptValue.FromInt(1));

            memoryTarget.Logs.Clear();

            // Hold BT_RELOAD (0x40) for 10 consecutive tics while 0/0 empty
            for (int t = 0; t < 10; t++)
            {
                player.Health = 500;
                player.ScriptUserButtons = 0x40;
                player.PendingScriptUserButtons |= 0x40;
                world.Tick();
            }
            player.ScriptUserButtons = 0;
            player.PendingScriptUserButtons = 0;
            for (int t = 0; t < 5; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            var emptyReloadErrors = memoryTarget.Logs.ToList();
            output.WriteLine($"PB_DMR 0/0 reload errors: {emptyReloadErrors.Count}");
            foreach (var err in emptyReloadErrors)
                output.WriteLine($"  ERR: {err}");
            emptyReloadErrors.Should().BeEmpty("reloading PB_DMR with 0 mag and 0 reserve ammo must not trigger a FrameState stack-limit error");
            player.Weapon.ReadyState.Should().BeTrue("PB_DMR must remain cleanly in Ready state when reloading with no reserve ammo");

            // 2. Give reserve ammo and verify BT_RELOAD still triggers the real reload animation and refills the mag
            var reserveDef = archives!.EntityDefinitionComposer.GetByName("PB_HighCalMag");
            reserveDef.Should().NotBeNull();
            player.GiveItem(reserveDef!, null);
            player.GiveItem(reserveDef!, null);
            int reserveBefore = player.Inventory.Amount("PB_HighCalMag");
            reserveBefore.Should().BeGreaterThan(0);

            player.PendingScriptUserButtons |= 0x40;
            world.Tick();
            bool leftReadyForReload = !player.Weapon.ReadyState;
            for (int t = 0; t < 120; t++)
            {
                player.Health = 500;
                world.Tick();
                if (!player.Weapon.ReadyState)
                    leftReadyForReload = true;
                if (leftReadyForReload && player.Weapon.ReadyState && player.Inventory.Amount("DMRAmmo") > 0)
                    break;
            }

            int magAfterReload = player.Inventory.Amount("DMRAmmo");
            output.WriteLine($"PB_DMR after reload with reserve: leftReady={leftReadyForReload}, mag={magAfterReload}, reserve={player.Inventory.Amount("PB_HighCalMag")}");
            leftReadyForReload.Should().BeTrue("BT_RELOAD with reserve ammo must enter the Reload animation");
            magAfterReload.Should().BeGreaterThan(0, "completing Reload with reserve ammo must load rounds into DMRAmmo");

            // 3. Also hold BT_RELOAD while full mag -> must not hit stack limit either
            memoryTarget.Logs.Clear();
            for (int t = 0; t < 5; t++)
            {
                player.Health = 500;
                player.ScriptUserButtons = 0x40;
                player.PendingScriptUserButtons |= 0x40;
                world.Tick();
            }
            player.ScriptUserButtons = 0;
            player.PendingScriptUserButtons = 0;
            memoryTarget.Logs.Should().BeEmpty("reloading PB_DMR when magazine is already full must not hit a stack limit");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
            if (oldConfig != null)
            {
                oldConfig.LoggingRules.Remove(rule);
                oldConfig.RemoveTarget("pb041_empty_reload");
                LogManager.Configuration = oldConfig;
            }
        }
    }

    [Fact(DisplayName = "Project Brutality: PB_Shotgun runs BeginPlay (ShellsMode=1), switches shell modes via Specials Wheel without reload-looping, and preserves mode across save/load")]
    public void ProjectBrutality_ShotgunSpecialMenuSwitchesShellsAndDoesNotLoop()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        SinglePlayerWorld? world2 = null;
        try
        {
            var rt = world!.ZScriptRuntime!;
            world.Config.Keys.SetInitialDefaultKeyBindings();
            var player = world.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = world.EntityManager.DefinitionComposer;

            void Give(string name, int amount)
            {
                var def = composer.GetByName(name);
                def.Should().NotBeNull($"Expected actor {name}");
                player.GiveItem(def!, null, amount: amount, pickupFlash: false);
            }

            Give("IntroductionSequence", 1);
            Give("PB_Backpack", 1);
            Give("PB_Shell", 62);
            Give("ShotgunAmmo", 9);
            Give("PB_Shotgun", 1);
            Give("PB_Pistol", 1);

            var shotgun = player.Inventory.Weapons.GetWeapon("PB_Shotgun");
            shotgun.Should().NotBeNull();
            player.Weapon = shotgun;
            player.AnimationWeapon = shotgun;
            player.PendingWeapon = null;
            player.Inventory.Remove("CantWeaponSpecial", 99);
            shotgun!.FrameState.SetState(player, shotgun.Definition, "Ready3", warn: false);
            for (int t = 0; t < 15; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            var sgObj = rt.WrapWeapon(shotgun);
            sgObj.Should().NotBeNull();
            var modeField = sgObj!.Class.FindField("ShellsMode");
            modeField.Should().NotBeNull("PB_Shotgun declares int ShellsMode");
            var wiVal = sgObj.GetScriptField(sgObj.Class.FindField("wheelinfo")!);
            int initialMode = sgObj.GetScriptField(modeField!).AsInt();
            output.WriteLine($"PB_Shotgun initial: HasCustomBeginPlay={sgObj.Class.HasCustomBeginPlay}, ShellsMode={initialMode}, wiType={wiVal.Kind}, wiRef={wiVal.RefVal}, ShotgunAmmo={player.Inventory.Amount("ShotgunAmmo")}, PB_Shell={player.Inventory.Amount("PB_Shell")}, Ready={shotgun.ReadyState}, cantSp={player.Inventory.Amount("CantWeaponSpecial")}, sprite={shotgun.FrameState.Frame.Sprite}");
            (wiVal.RefVal as ZScriptClass)?.Name.Should().BeEquivalentTo("PB_PumpShotgunWheel", "ZScript default property PB_WeaponBase.WheelInfo must coerce string class names to Class<T> references");
            sgObj.Class.HasCustomBeginPlay.Should().BeTrue("PB_Shotgun overrides beginplay() to initialize ShellsMode = 1");
            initialMode.Should().Be(1, "WrapWeapon must invoke BeginPlay() so PB_Shotgun.ShellsMode starts at Shell_Buck (1), not 0");
            shotgun.ReadyState.Should().BeTrue();

            var sglDef = composer.GetByName("PB_SuperGL");
            if (sglDef?.ScriptClass?.TryFindDefaultFieldValue("wheelinfo", out var sglWi) == true)
                (sglWi.RefVal as ZScriptClass)?.Name.Should().BeEquivalentTo("PB_SGLWheel", "PB_SuperGL WheelInfo must also resolve to PB_SGLWheel");

            void PickWheelSlot(int slotNumber, int ticksToWait)
            {
                rt.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
                world.Tick();
                var gbH = rt.Events.Handlers.FirstOrDefault(h => h.Class.Name.Equals("gb_EventHandler", StringComparison.OrdinalIgnoreCase));
                var act = gbH?.Class.FindField("mActivity") is { } fAct ? gbH.GetScriptField(fAct).RefVal as ZScriptObject : null;
                var curAct = act?.Class.FindField("mActivity") is { } fCa ? act.GetScriptField(fCa).AsInt() : -1;
                var spm = gbH?.Class.FindField("mspecialsmenu") is { } fSpm ? gbH.GetScriptField(fSpm).RefVal as ZScriptObject : null;
                var gbInit = gbH?.Class.FindField("mIsInitialized") is { } fInit && gbH.GetScriptField(fInit).AsBool();
                output.WriteLine($"PickWheelSlot({slotNumber}): gbInit={gbInit}, globalFreeze={rt.GlobalFreeze}, mActivity={curAct}, hasWheel={sgObj.GetScriptField(sgObj.Class.FindField("hasWheelSpecial")!).AsBool()}, wheelInfo={sgObj.GetScriptField(sgObj.Class.FindField("wheelinfo")!).RefVal}, cantSp={player.Inventory.Amount("CantWeaponSpecial")}, cheats={player.ScriptCheatsMask}, spm={spm != null}");
                var key = slotNumber switch
                {
                    1 => Helion.Window.Input.Key.One,
                    2 => Helion.Window.Input.Key.Two,
                    _ => Helion.Window.Input.Key.Three
                };
                bool consumed = rt.Events.OnInputProcess(1, (int)key, (char)('0' + slotNumber));
                output.WriteLine($"  OnInputProcess({key}) => {consumed}");
                consumed.Should().BeTrue();
                world.Tick();
                rt.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
                for (int t = 0; t < ticksToWait; t++)
                {
                    player.Health = 500;
                    world.Tick();
                }
            }

            // Slot 1 without DragonBreathUpgrade -> SelectShotgun_No -> cancels cleanly
            PickWheelSlot(1, 15);
            sgObj.GetScriptField(modeField!).AsInt().Should().Be(1);
            shotgun.ReadyState.Should().BeTrue("Selecting unavailable slot must cancel cleanly back to Ready3");

            // Slot 2 (Buckshot) while already Buckshot -> cancels cleanly without entering EmptyTube loop
            PickWheelSlot(2, 15);
            sgObj.GetScriptField(modeField!).AsInt().Should().Be(1);
            player.Inventory.Amount("ShotgunAmmo").Should().Be(9);
            shotgun.ReadyState.Should().BeTrue("Selecting already-active Buckshot must cancel cleanly back to Ready3");

            // Slot 3 (Slugshot) with 9/74 -> unloads 9->0, sets ShellsMode=2, reloads back to 9, returns to Ready3
            var pbShellDef = composer.GetByName("PB_Shell")!;
            output.WriteLine($"PB_Shell cap={player.GetAmmoCapacity(pbShellDef)}, hasBackpack={player.Inventory.HasItemOfClass(Helion.World.Entities.Inventories.Inventory.BackPackBaseClassName)}, baseMax={pbShellDef.Properties.Inventory.MaxAmount}, bpMax={pbShellDef.Properties.Ammo.BackpackMaxAmount}");
            int shellsBeforeSwap = player.Inventory.Amount("PB_Shell");
            int minTubeSeen = 9;
            int prevTube = 9;
            int prevReserve = shellsBeforeSwap;
            rt.Events.OnConsoleProcess(0, "pb_special_wheel", isManual: true);
            world.Tick();
            rt.Events.OnInputProcess(1, (int)Helion.Window.Input.Key.Three, '3').Should().BeTrue();
            world.Tick();
            rt.Events.OnConsoleProcess(0, "pb_special_wheel_up", isManual: true);
            for (int t = 0; t < 260; t++)
            {
                player.Health = 500;
                world.Tick();
                int curTube = player.Inventory.Amount("ShotgunAmmo");
                int curReserve = player.Inventory.Amount("PB_Shell");
                if (curTube != prevTube || curReserve != prevReserve)
                {
                    output.WriteLine($"  t={t}: tube={prevTube}->{curTube}, reserve={prevReserve}->{curReserve}, mode={sgObj.GetScriptField(modeField!).AsInt()}, sprite={shotgun.FrameState.Frame.Sprite}");
                    prevTube = curTube;
                    prevReserve = curReserve;
                }
                if (curTube < minTubeSeen)
                    minTubeSeen = curTube;
                if (t > 20 && shotgun.ReadyState && sgObj.GetScriptField(modeField!).AsInt() == 2 && curTube == 9)
                    break;
            }
            output.WriteLine($"After Slugshot swap: ShellsMode={sgObj.GetScriptField(modeField!).AsInt()}, minTubeSeen={minTubeSeen}, ShotgunAmmo={player.Inventory.Amount("ShotgunAmmo")}, PB_Shell={player.Inventory.Amount("PB_Shell")}, Ready={shotgun.ReadyState}, CantWeaponSpecial={player.Inventory.Amount("CantWeaponSpecial")}, sprite={shotgun.FrameState.Frame.Sprite}");
            minTubeSeen.Should().Be(0, "EmptyTube must unload ShotgunAmmo from 9 down to 0");
            sgObj.GetScriptField(modeField!).AsInt().Should().Be(2, "Shotgun must switch to Shell_Slug (2)");
            player.Inventory.Amount("ShotgunAmmo").Should().Be(9, "LoadTube must refill ShotgunAmmo back to 9");
            player.Inventory.Amount("PB_Shell").Should().Be(shellsBeforeSwap - 1, "EmptyTube returns 8 shells to reserve, ClearChamberForTubeSwap ejects 1 live shell, LoadTube takes 9");
            shotgun.ReadyState.Should().BeTrue("Shotgun must finish shell swap and return to Ready3");

            // Verify switching back to Buckshot (Slot 2) works cleanly too
            PickWheelSlot(2, 260);
            sgObj.GetScriptField(modeField!).AsInt().Should().Be(1, "Switching back to Buckshot must set ShellsMode = 1");
            player.Inventory.Amount("ShotgunAmmo").Should().Be(9);
            shotgun.ReadyState.Should().BeTrue();

            // Verify switching to Slugshot again at full reserve ammo (PB_Shell == MaxAmount) does not loop or fail
            Give("PB_Shell", 200);
            PickWheelSlot(3, 260);
            sgObj.GetScriptField(modeField!).AsInt().Should().Be(2, "Switching to Slugshot at max reserve shells must succeed");
            player.Inventory.Amount("ShotgunAmmo").Should().Be(9);
            shotgun.ReadyState.Should().BeTrue();

            // Verify save/load preserves ShellsMode == 2 (must NOT re-run BeginPlay and reset to 1)
            var savedModel = world.ToWorldModel();
            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var map = archives.FindMap("MAP01")!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            world2 = WorldLayer.CreateWorldGeometry(globalData!, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, savedModel, new DoomRandom(12345), unitTest: true)!;
            world2.Start(savedModel);
            world2.Finalize(false);
            var rt2 = world2.ZScriptRuntime!;
            var p2 = world2.Player;
            var sg2 = p2.Inventory.Weapons.GetWeapon("PB_Shotgun");
            sg2.Should().NotBeNull();
            var sg2Obj = rt2.WrapWeapon(sg2!);
            sg2Obj!.GetScriptField(sg2Obj.Class.FindField("ShellsMode")!).AsInt()
                .Should().Be(2, "Deserializing PB_Shotgun must preserve ShellsMode == 2 without re-running BeginPlay");

            // Verify player can freely switch away to PB_Pistol after shell swap
            p2.ChangeWeapon(p2.Inventory.Weapons.GetWeapon("PB_Pistol")!);
            for (int t = 0; t < 40; t++)
            {
                p2.Health = 500;
                world2.Tick();
            }
            p2.Weapon?.Definition.Name.Should().BeEquivalentTo("PB_Pistol");
        }
        finally
        {
            world2?.Dispose();
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact]
    public void ProjectBrutality_ShotgunWadsCasingsAndGibsSettleWithoutInfiniteBounce()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var player = world!.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = world.EntityManager.DefinitionComposer;
            var sgDef = composer.GetByName("PB_Shotgun")!;
            player.GiveItem(sgDef, null, amount: 1, pickupFlash: false);
            var pbShellDef = composer.GetByName("PB_Shell")!;
            player.GiveItem(pbShellDef, null, amount: 50, pickupFlash: false);
            player.GiveItem(composer.GetByName("ShotgunAmmo")!, null, amount: 9, pickupFlash: false);
            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            var shotgun = player.Inventory.Weapons.GetWeapon("PB_Shotgun")!;
            player.Weapon = shotgun;
            player.AnimationWeapon = shotgun;
            player.PendingWeapon = null;
            shotgun.FrameState.SetState(player, shotgun.Definition, "Ready3", warn: false);
            for (int t = 0; t < 20; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            // Fire PB_Shotgun several times to spawn real ShotgunWad + casing debris.
            for (int shot = 0; shot < 4; shot++)
            {
                player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                player.TickCommand.Clear();
                for (int t = 0; t < 40; t++)
                {
                    player.Health = 500;
                    world.Tick();
                }
            }

            // Overkill-gib representative PB monsters.
            var basePos = new Vec3D(player.Position.X + 96, player.Position.Y, player.Position.Z + 8);
            foreach (var monName in new[] { "PB_ZombieMan", "PB_ShotgunGuy", "PB_Imp1", "PB_Demon" })
            {
                var mDef = composer.GetByName(monName);
                if (mDef == null) continue;
                var m = world.EntityManager.Create(mDef, basePos, 0, 0, 0, default);
                if (m != null && !m.IsDisposed)
                    world.DamageEntity(m, player, 2000, DamageType.Normal);
            }

            // Directly test ShotgunWad at the exact pre-fix perpetual limit-cycle impact speed (-4.70 with BounceFactor 0.7, Gravity 1.0).
            var wadDef = composer.GetByName("ShotgunWad");
            wadDef.Should().NotBeNull();
            var wadPos = new Vec3D(player.Position.X + 48, player.Position.Y, player.HighestFloorZ + 1.69);
            var directWad = world.EntityManager.Create(wadDef!, wadPos, 0, 0.5, 0, default);
            directWad.Should().NotBeNull();
            directWad!.Velocity = new Vec3D(0.0, 0.0, -4.70);

            // Tick 1 hits floor and reflects with +3.29 (no same-tick gravity).
            world.Tick();
            directWad.IsDisposed.Should().BeFalse();
            directWad.Flags.Missile().Should().BeTrue();
            directWad.Velocity.Z.Should().BeApproximately(3.29, 0.01, "floor bounce must preserve reflected upward velocity on bounce tick");

            // Tick 2 leaves the floor and MUST apply gravity (+3.29 - 1.0 = +2.29) instead of stalling at +3.29.
            world.Tick();
            directWad.OnGround.Should().BeFalse();
            directWad.Velocity.Z.Should().BeApproximately(2.29, 0.01, "tick after floor bounce must apply gravity once entity rises above floor");

            var tracked = new List<Helion.World.Entities.Entity> { directWad };
            foreach (var cls in new[] { "ShotgunCasing", "PB_EmptyBrass", "PB_SmallGib", "NashGoreGibs", "PB_XDeath4", "PB_XDeath5" })
            {
                var d = composer.GetByName(cls);
                if (d == null) continue;
                var e = world.EntityManager.Create(d, new Vec3D(player.Position.X + 48, player.Position.Y, player.HighestFloorZ + 24), 0, 0.5, 0, default);
                if (e != null && !e.IsDisposed)
                {
                    e.Velocity = new Vec3D(4.0, 2.0, 8.0);
                    tracked.Add(e);
                }
            }

            static bool IsFloorDebris(string name) =>
                name.Equals("ShotgunWad", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Casing", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("EmptyBrass", StringComparison.OrdinalIgnoreCase) ||
                ((name.Contains("Gib", StringComparison.OrdinalIgnoreCase) ||
                  name.Contains("XDeath", StringComparison.OrdinalIgnoreCase) ||
                  name.Contains("Brains", StringComparison.OrdinalIgnoreCase)) &&
                 !name.Contains("Blood", StringComparison.OrdinalIgnoreCase) &&
                 !name.Contains("Sticky", StringComparison.OrdinalIgnoreCase) &&
                 !name.Contains("Fly", StringComparison.OrdinalIgnoreCase));

            // Snapshot all debris that already exists right after spawning/firing (ignores fresh brass fired later by ambient MAP01 zombies).
            var trackedIds = new HashSet<int>(tracked.Select(e => e.Id));
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (!ent.IsDisposed && IsFloorDebris(ent.Definition.Name))
                    trackedIds.Add(ent.Id);
            }

            // Let all spawned wads, casings, and gibs finish bouncing and settle.
            for (int t = 0; t < 200; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            var startSnap = new Dictionary<int, (double Z, double Roll)>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (!ent.IsDisposed && trackedIds.Contains(ent.Id))
                    startSnap[ent.Id] = (ent.Position.Z, ent.RollRadians);
            }

            for (int t = 0; t < 50; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            directWad.Flags.Missile().Should().BeFalse("ShotgunWad must exit Missile bounce state and rest on the floor");
            directWad.OnGround.Should().BeTrue();
            directWad.Velocity.Should().Be(Vec3D.Zero);
            directWad.RollRadians.Should().BeApproximately(0.0, 0.001);

            int wadCount = 0;
            var bouncingDebris = new List<string>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (ent.IsDisposed || !trackedIds.Contains(ent.Id))
                    continue;

                if (ent.Definition.Name.Equals("ShotgunWad", StringComparison.OrdinalIgnoreCase))
                    wadCount++;

                bool movedZ = startSnap.TryGetValue(ent.Id, out var prev) && Math.Abs(ent.Position.Z - prev.Z) > 0.05;
                bool spun = startSnap.TryGetValue(ent.Id, out prev) && Math.Abs(ent.RollRadians - prev.Roll) > 0.05;
                double velXYSq = ent.Velocity.X * ent.Velocity.X + ent.Velocity.Y * ent.Velocity.Y;
                if (ent.Flags.Missile() || velXYSq > 0.01 || movedZ || spun)
                {
                    bouncingDebris.Add($"{ent.Definition.Name}#{ent.Id}(missile={ent.Flags.Missile()}, onG={ent.OnGround}, z={ent.Position.Z:F2}, vel={ent.Velocity}, movedZ={movedZ}, spun={spun})");
                }
            }

            wadCount.Should().BeGreaterThanOrEqualTo(2, "expected multiple ShotgunWad instances from firing PB_Shotgun plus direct spawn");
            bouncingDebris.Should().BeEmpty("all ShotgunWad, casings, and non-sticky gibs must settle cleanly without perpetual bouncing or spinning");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact]
    public void ProjectBrutality_ShotgunEmptyBarrelReloadsInsteadOfLocking()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var rt = world!.ZScriptRuntime!;
            var player = world.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = world.EntityManager.DefinitionComposer;

            void Give(string name, int amount) => player.GiveItem(composer.GetByName(name)!, null, amount: amount, pickupFlash: false);
            Give("IntroductionSequence", 1);
            Give("PB_Shell", 50);
            Give("PB_Shotgun", 1);

            var shotgun = player.Inventory.Weapons.GetWeapon("PB_Shotgun")!;
            player.Weapon = shotgun;
            player.AnimationWeapon = shotgun;
            player.PendingWeapon = null;
            shotgun.FrameState.SetState(player, shotgun.Definition, "Ready3", warn: false);
            for (int t = 0; t < 10; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            var sgObj = rt.WrapWeapon(shotgun)!;
            var modeField = sgObj.Class.FindField("ShellsMode")!;
            var chField = sgObj.Class.FindField("chamberEmpty")!;
            var meField = sgObj.Class.FindField("magEmpty")!;
            var shellAmmoDef = composer.GetByName("ShotgunAmmo")!;
            var reserveDef = composer.GetByName("PB_Shell")!;

            // Verify both Slugshot (2) and Buckshot (1) empty tubes reload cleanly when firing with reserve ammo,
            // and return cleanly to Ready3 (never hitting the Reload infinite loop or locking on TNT1:0).
            foreach (int mode in new[] { 2, 1 })
            {
                player.Inventory.SetAmount(reserveDef, 50);
                player.Inventory.SetAmount(shellAmmoDef, 1);
                sgObj.SetScriptField(modeField, ZScriptValue.FromInt(mode));
                sgObj.SetScriptField(chField, ZScriptValue.FromBool(false));
                sgObj.SetScriptField(meField, ZScriptValue.FromBool(false));
                shotgun.FrameState.SetState(player, shotgun.Definition, "Ready3", warn: false);
                for (int t = 0; t < 5; t++)
                {
                    player.Health = 500;
                    world.Tick();
                }

                // Fire last shell -> tube becomes 0, chamberEmpty=true, magEmpty=true.
                player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                player.TickCommand.Clear();
                for (int t = 0; t < 45; t++)
                {
                    player.Health = 500;
                    world.Tick();
                }
                player.Inventory.Amount("ShotgunAmmo").Should().Be(0, $"mode {mode} must empty tube after firing final shell");
                sgObj.GetScriptField(chField).AsBool().Should().BeTrue();
                sgObj.GetScriptField(meField).AsBool().Should().BeTrue();
                shotgun.ReadyState.Should().BeTrue($"mode {mode} must stay responsive after emptying tube");

                // Fire again on empty tube -> PB_jumpIfNoAmmo -> Reload -> PB_CheckReload(null, null, ...) -> reloads chamber & tube!
                player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                player.TickCommand.Clear();
                for (int t = 0; t < 180; t++)
                {
                    player.Health = 500;
                    world.Tick();
                    if (t > 20 && shotgun.ReadyState && player.Inventory.Amount("ShotgunAmmo") == 9)
                        break;
                }

                shotgun.FrameState.CurrentTick.Should().NotBe(0, $"mode {mode} must never stall on a 0-tic TNT1 frame");
                shotgun.ReadyState.Should().BeTrue($"mode {mode} must finish reloading and return to Ready3");
                player.Inventory.Amount("ShotgunAmmo").Should().Be(9, $"mode {mode} must reload all 9 shells from reserve");
                player.Inventory.Amount("PB_Shell").Should().Be(41, $"mode {mode} must consume 9 reserve shells");
                sgObj.GetScriptField(chField).AsBool().Should().BeFalse();
                sgObj.GetScriptField(meField).AsBool().Should().BeFalse();
            }

            // Also verify firing with 0/0 (no reserve ammo) returns cleanly to Ready3 instead of locking.
            player.Inventory.SetAmount(reserveDef, 0);
            player.Inventory.SetAmount(shellAmmoDef, 0);
            sgObj.SetScriptField(modeField, ZScriptValue.FromInt(2));
            sgObj.SetScriptField(chField, ZScriptValue.FromBool(true));
            sgObj.SetScriptField(meField, ZScriptValue.FromBool(true));
            shotgun.FrameState.SetState(player, shotgun.Definition, "Ready3", warn: false);
            for (int t = 0; t < 5; t++) { player.Health = 500; world.Tick(); }
            player.TickCommand.Add(TickCommands.Attack);
            world.Tick();
            player.TickCommand.Clear();
            for (int t = 0; t < 20; t++) { player.Health = 500; world.Tick(); }
            shotgun.FrameState.CurrentTick.Should().NotBe(0, "0/0 dry fire must not stall on a 0-tic TNT1 frame");
            shotgun.ReadyState.Should().BeTrue("0/0 dry fire must return cleanly to Ready3");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact]
    public void ProjectBrutality_FootstepsHonorGameInfoNormForwardMoveAndDoNotSpam()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var rt = world!.ZScriptRuntime!;
            var player = world.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;

            world.ArchiveCollection.GameInfo.NormForwardMoveWalk.Should().Be(50.0,
                "Project Brutality zmapinfo.txt sets NormForwardMove = 0x32, 0x32");
            rt.GameInfoNormForwardMoveArray.Get(0).AsDouble().Should().Be(50.0);
            rt.GameInfoNormForwardMoveArray.Get(1).AsDouble().Should().Be(50.0);
            rt.GameInfoNormSideMoveArray.Get(0).AsDouble().Should().Be(50.0);
            rt.GameInfoNormSideMoveArray.Get(1).AsDouble().Should().Be(50.0);

            for (int t = 0; t < 10; t++)
            {
                player.Health = 500;
                world.Tick();
            }

            var footstepActors = new List<Helion.World.Entities.Entity>();
            for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (!ent.IsDisposed && ent.Definition.Name.Equals("PB_Footsteps", StringComparison.OrdinalIgnoreCase))
                    footstepActors.Add(ent);
            }
            footstepActors.Count.Should().Be(1, "PBHandler.PlayerEntered must spawn a single PB_Footsteps thinker per player");

            var stepsObj = rt.GetOrWrapEntity(footstepActors[0]);
            var updateTicsField = stepsObj.Class.FindField("updateTics");
            updateTicsField.Should().NotBeNull();

            var stepSounds = new List<(int Tick, string Name)>();
            int curTick = 0;
            EventHandler<Helion.Audio.Sounds.SoundCreatedEventArgs> soundCapture = (_, e) =>
            {
                if (ReferenceEquals(e.SoundSource, player) && e.SoundInfo != null)
                {
                    string n = e.SoundInfo.Name;
                    if (n.StartsWith("step/", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("/foley/", StringComparison.OrdinalIgnoreCase))
                    {
                        stepSounds.Add((curTick, n));
                    }
                }
            };
            world.SoundManager.SoundCreated += soundCapture;
            int maxUpdateTics = int.MinValue;
            int stepEventCount = 0;
            try
            {
                for (curTick = 0; curTick < 70; curTick++)
                {
                    player.Health = 500;
                    // Keep player moving on the ground at steady walking speed (8 units/tic).
                    player.Position.Z = player.HighestFloorZ;
                    player.OnGround = true;
                    player.Velocity = new Vec3D(8.0, 0.0, 0.0);
                    world.Tick();
                    int ut = stepsObj.GetScriptField(updateTicsField!).AsInt();
                    if (ut > maxUpdateTics)
                        maxUpdateTics = ut;
                }
            }
            finally
            {
                world.SoundManager.SoundCreated -= soundCapture;
            }

            stepEventCount = stepSounds.Count(s => s.Name.StartsWith("step/", StringComparison.OrdinalIgnoreCase));
            output.WriteLine($"PB_Footsteps maxUpdateTics={maxUpdateTics}, stepCount={stepEventCount}, totalFootstepSounds={stepSounds.Count}");
            foreach (var s in stepSounds)
                output.WriteLine($"  t={s.Tick}: {s.Name}");

            maxUpdateTics.Should().BeGreaterThanOrEqualTo(10,
                "PB_Footsteps must compute positive delay from gameinfo.normforwardmove[0] (50) instead of 0");
            stepEventCount.Should().BeInRange(3, 8,
                "2 seconds of walking at vel=8 should trigger ~5-6 footsteps, not 35/sec");
            stepSounds.Count(s => s.Name.Contains("/foley/pre", StringComparison.OrdinalIgnoreCase)).Should().BeInRange(3, 8);
            stepSounds.Count(s => s.Name.Contains("/foley/post", StringComparison.OrdinalIgnoreCase)).Should().BeInRange(3, 8);
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact]
    public void ProjectBrutality_PickupMessagesUseActualAmountsAndTags()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var player = world!.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 50;
            var composer = world.EntityManager.DefinitionComposer;

            var msgs = new List<string>();
            world.PlayerMessage += (_, e) => msgs.Add(e.Args.Message);

            string Pickup(string cls, bool dropped = false)
            {
                var def = composer.GetByName(cls);
                def.Should().NotBeNull(cls);
                msgs.Clear();
                var item = world.EntityManager.Create(def!, player.Position, 0, 0, 0, default)!;
                if (dropped)
                    item.Flags.SetDropped(true);
                world.PerformItemPickup(player, item);
                return msgs.LastOrDefault() ?? string.Empty;
            }

            Pickup("PB_DTech").Should().Be("+10 Demon Energy");
            Pickup("PB_DTechLarge").Should().Be("+20 Demon Energy");
            Pickup("PB_PermaDTech").Should().Be("+10 Demon Energy");
            Pickup("PB_Shell").Should().Be("+4 Shotgun Shells");
            Pickup("PB_ShellBox").Should().Be("+12 Shotgun Shells");
            Pickup("PB_Stimpack").Should().Be("Stimpack (+10 HP)");
            Pickup("PB_Medikit").Should().Be("Medikit (+25 HP)");
            Pickup("PB_HealthBonus").Should().Be("Health Bonus (+2 HP)");
            Pickup("PB_ArmorBonus").Should().Be("Armor Bonus (+2 AP)");
            Pickup("PB_Shotgun").Should().Be("Pump Shotgun (Slot 3) (+8 Shotgun Shells)");
            Pickup("PB_Pistol").Should().Be("Pistol (Slot 2) (+5 Low Caliber Rounds)");
            Pickup("PB_RocketLauncher").Should().Be("Rocket Launcher (Slot 6) (+6 Explosive Rounds)");
            Pickup("PB_DTech", dropped: true).Should().Be("+10 Demon Energy");
            Pickup("PB_Shell", dropped: true).Should().Be("+4 Shotgun Shells");
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact]
    public void ProjectBrutality_CeilingBloodSpotsRenderBelowCeiling()
    {
        if (!TryLoadProjectBrutalityMap("MAP06", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var ceilSpotDef = composer.GetByName("PB_BloodSpotCeiling");
            ceilSpotDef.Should().NotBeNull();
            archives!.Models.HasModelForEntityDef(ceilSpotDef!.Id).Should().BeTrue();

            var spawnPos = world.Player.Position;
            var spot = world.EntityManager.Create(ceilSpotDef, spawnPos, 0, 0, 0, default)!;
            spot.Flags.SpawnCeiling().Should().BeTrue();

            // Simulate NashGoreBlood/NashGoreGibs setting bOnCeiling = true after BeginPlay/PostBeginPlay,
            // which leaves rndzoffset positive and pushes Position.Z above LowestCeilingZ on Tick().
            double ceilZ = spot.LowestCeilingZ;
            spot.Position.Z = ceilZ + 0.025;
            spot.PrevPosition.Z = spot.Position.Z;

            int spriteIndex = spot.ScriptSpriteIndex >= 0 ? spot.ScriptSpriteIndex : spot.FrameState.Frame.SpriteIndex;
            int frameIndex = spot.ScriptFrame >= 0 ? spot.ScriptFrame : spot.FrameState.Frame.Frame;
            var resolved = archives.Models.TryGetModelFrame(ceilSpotDef.Id, spriteIndex, frameIndex);
            if (resolved == null)
            {
                // Spawn ran frame = random(0, 25) -> BDPL A..Z; step once if still on TNT1 A 0.
                world.Tick();
                spriteIndex = spot.ScriptSpriteIndex >= 0 ? spot.ScriptSpriteIndex : spot.FrameState.Frame.SpriteIndex;
                frameIndex = spot.ScriptFrame >= 0 ? spot.ScriptFrame : spot.FrameState.Frame.Frame;
                resolved = archives.Models.TryGetModelFrame(ceilSpotDef.Id, spriteIndex, frameIndex);
            }

            resolved.Should().NotBeNull("PB_BloodSpotCeiling must bind BDPL frames to BloodSpot.obj");
            int bdplIdx = archives.EntityFrameTable.GetSpriteIndex("BDPL");
            var frameA = archives.Models.TryGetModelFrame(ceilSpotDef.Id, bdplIdx, 0);
            var frameB = archives.Models.TryGetModelFrame(ceilSpotDef.Id, bdplIdx, 1);
            frameA.Should().NotBeNull();
            frameB.Should().NotBeNull();
            frameA!.Parts[0].SkinPath.Should().EndWith("BSPL_Sml_1.png");
            frameB!.Parts[0].SkinPath.Should().EndWith("BSPL_Sml_2.png");
            var row2 = new Helion.Geometry.Vectors.Vec3F(0f, 0f, (float)resolved!.Scale.Z);
            float oz = (float)resolved.Offset.Z;
            float rawTopZ = (float)spot.Position.Z + oz + resolved.BoundsMax.Z * row2.Z;
            rawTopZ.Should().BeGreaterThan((float)ceilZ, "reproduces PB_BloodSpotCeiling sitting above the ceiling before clamping");

            float shift = Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelRenderer.ComputeCeilingDecalZShift(
                spot, resolved, row2, oz);
            float clampedTopZ = rawTopZ + shift;
            clampedTopZ.Should().BeLessThanOrEqualTo((float)ceilZ - 0.15f);
            clampedTopZ.Should().BeGreaterThan((float)ceilZ - 0.5f);

            // Verify floor PB_BloodSpot is untouched.
            var floorSpotDef = composer.GetByName("PB_BloodSpot")!;
            var floorSpot = world.EntityManager.Create(floorSpotDef, spawnPos, 0, 0, 0, default)!;
            floorSpot.Position.Z = floorSpot.HighestFloorZ + 0.025;
            var floorModel = archives.Models.TryGetModelFrame(floorSpotDef.Id,
                archives.EntityFrameTable.GetSpriteIndex("BDPL"), 0);
            floorModel.Should().NotBeNull();
            Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelRenderer.ComputeCeilingDecalZShift(
                floorSpot, floorModel!, new Helion.Geometry.Vectors.Vec3F(0f, 0f, (float)floorModel!.Scale.Z), (float)floorModel.Offset.Z)
                .Should().Be(0f);

            // Verify legacy CeilBloodSpot (bloodceil.md3, already below ceiling) is untouched.
            var legacyCeilDef = composer.GetByName("CeilBloodSpot");
            if (legacyCeilDef != null)
            {
                var legacyCeil = world.EntityManager.Create(legacyCeilDef, spawnPos, 0, 0, 0, default)!;
                var legacyModel = archives.Models.TryGetModelFrame(legacyCeilDef.Id,
                    archives.EntityFrameTable.GetSpriteIndex("BPDL"), 0);
                if (legacyModel != null)
                {
                    Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelRenderer.ComputeCeilingDecalZShift(
                        legacyCeil, legacyModel, new Helion.Geometry.Vectors.Vec3F(0f, 0f, (float)legacyModel.Scale.Z), (float)legacyModel.Offset.Z)
                        .Should().Be(0f);
                }
            }
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }

    [Fact(DisplayName = "Project Brutality: Lock-on Rocket Launcher preserves overlays across save/load (including legacy saves) and spawns single hitscan lock puffs")]
    public void ProjectBrutality_LockOnRocketLauncherOverlaysPersistAcrossSaveLoadAndSinglePuff()
    {
        if (!TryLoadProjectBrutalityMap("MAP06", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            player.Inventory.Remove("sae_extcam", 99);

            var rlDef = composer.GetByName("PB_RocketLauncher")!;
            var roundsDef = composer.GetByName("RocketRounds")!;
            var homingDef = composer.GetByName("RocketLauncher_Homing")!;
            player.GiveItem(rlDef, null);
            player.Inventory.Remove("RocketAmmo", 999);
            player.Inventory.Remove("PB_RocketAmmo", 999);
            player.Inventory.Remove("RocketRounds", 999);
            player.GiveItem(roundsDef, null, amount: 7);
            player.Inventory.Remove("RocketLauncher_Standard", 99);
            player.Inventory.Remove("RocketLauncher_Laser", 99);
            player.GiveItem(homingDef, null, amount: 1);

            var rl = player.Inventory.Weapons.GetWeapon("PB_RocketLauncher")!;
            player.Weapon = rl;
            player.AnimationWeapon = rl;
            player.PendingWeapon = null;
            rl.FrameState.SetState(player, rl.Definition, "WeaponSpecial");
            for (int t = 0; t < 35; t++)
            {
                player.TickCommand = new TickCommand();
                world.Tick();
            }

            rl.Overlays.Should().NotBeNull();
            rl.Overlays!.ContainsKey(-99).Should().BeTrue("Homing Ready3 must activate LockOn_Overlay (-99)");

            // Verify entity hitscan spawns exactly 1 LockOnPuff_Painted_1 (not 2).
            var targetDef = composer.GetByName("PB_ShotgunGuyHelmet") ?? composer.GetByName("PB_Zombieman")!;
            var targetPos = player.Position + new Vec3D(Math.Cos(player.AngleRadians) * 200.0, Math.Sin(player.AngleRadians) * 200.0, 0);
            var target = world.EntityManager.Create(targetDef!, targetPos, 0, player.AngleRadians + Math.PI, 0, default)!;
            void AimAt(Helion.World.Impl.SinglePlayer.SinglePlayerWorld w, Helion.World.Entities.Entity tgt)
            {
                var p = w.Player;
                double dx = tgt.Position.X - p.Position.X;
                double dy = tgt.Position.Y - p.Position.Y;
                double d2 = Math.Sqrt(dx * dx + dy * dy);
                double dz = (tgt.Position.Z + tgt.Height * 0.5) - (p.Position.Z + p.ViewHeight);
                p.AngleRadians = Math.Atan2(dy, dx);
                p.PitchRadians = Math.Atan2(dz, d2);
            }

            // Round-trip via WorldModel JSON (normal new savegame) AND legacy null-WeaponOverlays savegame.
            var rawModel = world.ToWorldModel();
            rawModel.Players[0].WeaponOverlays.Should().NotBeNull();
            rawModel.Players[0].WeaponOverlays!.Any(o => o.Layer == -99).Should().BeTrue("LockOn_Overlay (-99) must serialize into PlayerModel.WeaponOverlays");

            byte[] serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                rawModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);

            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var map = archives.FindMap("MAP06")!;
            var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;
            var sk = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

            foreach (bool simulateLegacySave in new[] { false, true })
            {
                var loadedModel = System.Text.Json.JsonSerializer.Deserialize(
                    serialized, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
                if (simulateLegacySave)
                    loadedModel.Players[0].WeaponOverlays = null;

                using var gd = new GlobalData();
                using var loadedWorld = WorldLayer.CreateWorldGeometry(
                    gd, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                    mapDef, sk, om, null, loadedModel, new DoomRandom(), unitTest: true)!;
                loadedWorld.Start(loadedModel);
                loadedWorld.Finalize(false);

                var lp = loadedWorld.Player;
                var lrl = lp.Weapon!;
                lrl.Overlays.Should().NotBeNull($"LockOn_Overlay must exist after reload (legacy={simulateLegacySave})");
                lrl.Overlays!.ContainsKey(-99).Should().BeTrue($"LockOn_Overlay (-99) must be active after reload (legacy={simulateLegacySave})");

                Helion.World.Entities.Entity? loadedTarget = null;
                for (var e = loadedWorld.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals(targetDef!.Name, StringComparison.OrdinalIgnoreCase) &&
                        e.Position.XY.Distance(targetPos.XY) < 64.0)
                    {
                        loadedTarget = e;
                        break;
                    }
                }
                loadedTarget.Should().NotBeNull();

                // Right-click (AltAttack) to paint with 0 reserve rockets and 7 loaded RocketRounds
                AimAt(loadedWorld, loadedTarget!);
                var altCmd = new TickCommand();
                altCmd.Add(TickCommands.AltAttack);
                lp.TickCommand = altCmd;
                loadedWorld.Tick();

                int paintedPuffCount = 0;
                for (var e = loadedWorld.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnPuff_Painted_1", StringComparison.OrdinalIgnoreCase))
                        paintedPuffCount++;
                }
                paintedPuffCount.Should().Be(1, $"entity hitscan must spawn exactly 1 LockOnPuff_Painted_1 (legacy={simulateLegacySave})");
                lp.Inventory.Amount("RocketLauncher_LockOnTargets").Should().Be(1, $"AltAttack must paint target after reload (legacy={simulateLegacySave})");

                // Release AltAttack for a couple tics, then Left-click (Attack) to fire homing rocket
                for (int t = 0; t < 4; t++)
                {
                    AimAt(loadedWorld, loadedTarget!);
                    lp.TickCommand = new TickCommand();
                    loadedWorld.Tick();
                }

                bool firedHoming = false;
                for (int t = 0; t < 4; t++)
                {
                    AimAt(loadedWorld, loadedTarget!);
                    var fireCmd = new TickCommand();
                    if (t < 2)
                        fireCmd.Add(TickCommands.Attack);
                    lp.TickCommand = fireCmd;
                    loadedWorld.Tick();
                    for (var e = loadedWorld.EntityManager.Head; e != null; e = e.Next)
                    {
                        if (e.Definition.Name.Equals("PB_HomingRocket_1", StringComparison.OrdinalIgnoreCase))
                            firedHoming = true;
                    }
                }

                firedHoming.Should().BeTrue($"Left-click after right-click paint must fire PB_HomingRocket_1 (legacy={simulateLegacySave})");
                lp.Inventory.Amount("RocketRounds").Should().Be(6, $"firing homing rocket must consume 1 loaded rocket (legacy={simulateLegacySave})");
            }
        }
        finally
        {
            world?.Dispose();
            archives?.Dispose();
        }
    }
}
