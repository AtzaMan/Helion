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
using Helion.World.Entities.Inventories.Powerups;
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
        out SinglePlayerWorld? world,
        bool freshArchive = false)
    {
        archives = null;
        globalData = null;
        world = null;

        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pbPath == null || doom2Path == null)
            return false;

        var config = WorldAllocator.CreateConfig();
        if (freshArchive)
        {
            archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([pbPath], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();
        }
        else
        {
            archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pbPath);
        }

        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
        var outputMap = SharedModTestCache.GetOrBuildMap(archives, mapName);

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
            if (!TryLoadProjectBrutalityMap("MAP01", out archives, out _, out world, freshArchive: true))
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

            // 11b. Regression: PB MAPINFO skill TextColor colors each difficulty row (Blue/Cyan/Green/Yellow/Red),
            //      and GameInfo MessageBoxClass="PB_MessageBox" resolves PBSMALL dialog font + Yes/No colors.
            var skillColors = archives.Definitions.MapInfoDefinition.MapInfo.Skills
                .Select(Helion.Menus.Impl.NewGameSkillMenu.ResolveSkillTextColor)
                .ToList();
            skillColors.Should().HaveCount(5);
            skillColors.Should().OnlyContain(c => c.HasValue, "each PB skill defines a MAPINFO TextColor");
            skillColors.Distinct().Should().HaveCount(5, "each of the 5 PB difficulty levels must have a distinct font color");

            string dialogFont = Helion.Menus.Impl.MessageMenu.ResolveDialogFont(archives, Helion.Util.Constants.Fonts.Small, out int dialogFontSize, out bool dialogClean);
            dialogFont.Should().Be("PBSMALL", "GameInfo MessageBoxClass PB_MessageBox sets textfont = Font.GetFont('PBSMALL')");
            dialogFontSize.Should().BeInRange(12, 20);
            dialogClean.Should().BeTrue();

            Helion.Menus.Impl.MessageMenu.ResolveYesNoLabels(archives, out string yesText, out var yesColor, out string noText, out var noColor);
            yesText.Should().Be("Yes");
            noText.Should().Be("No");
            yesColor.Should().NotBeNull("PB language.enu defines TXT_YES with \\cd green color escape");
            noColor.Should().NotBeNull("PB language.enu defines TXT_NO with \\cg red color escape");
            yesColor!.Value.G.Should().BeGreaterThan(yesColor.Value.R);
            noColor!.Value.R.Should().BeGreaterThan(noColor.Value.G);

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
            //      (Earlier Unload test emptied DMRAmmo and set chamberEmpty/magEmpty/magUnloaded, so ensure the rifle is loaded.)
            world.ZScriptRuntime.GiveScriptInventory(world.Player, "DMRAmmo", 10);
            if (world.Player.Weapon is { } soundTestDmr && world.ZScriptRuntime.WrapWeapon(soundTestDmr) is { } soundTestDmrObj)
            {
                foreach (string flagField in new[] { "chamberEmpty", "magEmpty", "magUnloaded" })
                    if (soundTestDmrObj.Class.FindField(flagField) is { } ff)
                        soundTestDmrObj.SetScriptField(ff, ZScriptValue.FromBool(false));
            }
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

            for (int t = 0; t < 240; t++)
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    private sealed class DetailedRecordingScreenDrawer(ArchiveCollection? archives = null) : IZScriptScreenDrawer
    {
        public int Width => 1280;
        public int Height => 720;
        public List<(uint Color, float Alpha, int X, int Y, int W, int H)> DimCalls { get; } = [];
        public List<(string Font, int Color, double X, double Y, string Text, ZScriptDrawOptions Options)> TextCallsWithOptions { get; } = [];
        public List<(string Font, int Color, double X, double Y, string Text)> TextCalls { get; } = [];
        public List<(int TexIdx, double X, double Y, float Alpha, ZScriptDrawOptions Options)> TextureCalls { get; } = [];

        public int GetFontHeight(string fontName)
        {
            var f = archives?.GetFont(fontName);
            if (f != null)
                return f.LogicalMaxHeight > 0 ? f.LogicalMaxHeight : f.MaxHeight;
            return 12;
        }

        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height)
            => DimCalls.Add((argbColor, alpha, x, y, width, height));
        public void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255) { }
        public void DrawText(string fontName, int translationColor, double x, double y, string text)
        {
            TextCalls.Add((fontName, translationColor, x, y, text));
            TextCallsWithOptions.Add((fontName, translationColor, x, y, text, ZScriptDrawOptions.Default));
        }
        public void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options)
        {
            TextCalls.Add((fontName, translationColor, x, y, text));
            TextCallsWithOptions.Add((fontName, translationColor, x, y, text, options));
        }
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
            SharedModTestCache.DisposeIfNotCached(archives1);
            archives1 = null;

            // Load from saved WorldModel into a fresh world using the cached immutable archive
            string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
            string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
            var config = WorldAllocator.CreateConfig();
            config.Keys.SetInitialDefaultKeyBindings();
            archives2 = SharedModTestCache.GetOrLoadArchive(doom2Path!, pbPath!);
            var mapDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var skillDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives2.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var outputMap = SharedModTestCache.GetOrBuildMap(archives2, "MAP05");

            using var globalData2 = new GlobalData();
            world2 = WorldLayer.CreateWorldGeometry(globalData2, config, new MockAudioSystem(), archives2,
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
            SharedModTestCache.DisposeIfNotCached(archives1);
            SharedModTestCache.DisposeIfNotCached(archives2);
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
            SharedModTestCache.DisposeIfNotCached(archives1); archives1 = null;

            string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
            string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
            var config = WorldAllocator.CreateConfig();
            config.Keys.SetInitialDefaultKeyBindings();
            archives2 = SharedModTestCache.GetOrLoadArchive(doom2Path!, pbPath!);
            var mapDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var skillDef = archives2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives2.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var outputMap = SharedModTestCache.GetOrBuildMap(archives2, "MAP05");

            using var globalData2 = new GlobalData();
            world2 = WorldLayer.CreateWorldGeometry(globalData2, config, new MockAudioSystem(), archives2,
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
            SharedModTestCache.DisposeIfNotCached(archives1);
            SharedModTestCache.DisposeIfNotCached(archives2);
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

        var archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pbPath);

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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact]
    public void ProjectBrutality_CeilingBloodSpotsRenderBelowCeiling()
    {
        if (!TryLoadProjectBrutalityMap("MAP06", out var archives, out _, out var world))
            return;

        try
        {
            // Advance 1 tick so NashGoreHandler.WorldTick() initializes maxgore from nashgore_maxgore (matches GZDoom).
            world!.Tick();
            var composer = world.EntityManager.DefinitionComposer;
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
            SharedModTestCache.DisposeIfNotCached(archives);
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
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: MAP07 Dead Simple triggers tag 666 and 667 across ZScript/DECORATE CheckReplacee boss variants and save/load")]
    public void ProjectBrutality_Map07DeadSimpleBossDeathsLowerTag666AndRaiseTag667()
    {
        if (!TryLoadProjectBrutalityMap("MAP07", out var archives, out _, out var world))
            return;

        try
        {
            world!.Player.Flags.SetInvulnerable();
            world.Player.Inventory.Remove("sae_extcam", 99);

            // Tick a few frames so PB_SpawnerBase / PBRandomSpawner finish spawning MAP07 Mancubi & Arachnotrons.
            for (int t = 0; t < 15; t++)
                world.Tick();

            var composer = world.EntityManager.DefinitionComposer;

            // 1. Verify CheckReplacee resolves both ZScript and DECORATE PB boss classes to their canonical Doom boss classes.
            var expectedReplacees = new (string Variant, string Canonical)[]
            {
                ("PB_Mancubus1", "Fatso"),
                ("PB_Daedabus", "Fatso"),
                ("PB_Volcabus", "Fatso"),
                ("PB_Arachnotron1", "Arachnotron"),
                ("PB_Arachnophyte", "Arachnotron"),
                ("PB_EliteArachnotron", "Arachnotron"),
                ("PB_InfernalArachnotron", "Arachnotron"),
                ("PB_Baron1", "BaronOfHell"),
                ("PB_CyberBaron", "BaronOfHell"),
                ("PB_Infernus", "BaronOfHell"),
                ("PB_Belphegor", "BaronOfHell"),
                ("PB_Cyberdemon1", "Cyberdemon"),
                ("PB_Annihilator", "Cyberdemon"),
                ("PB_Mastermind", "SpiderMastermind"),
                ("PB_Demolisher", "SpiderMastermind"),
                ("PB_Juggernaut", "SpiderMastermind"),
            };

            foreach (var (variant, canonical) in expectedReplacees)
            {
                var def = composer.GetByExactName(variant);
                def.Should().NotBeNull($"PB boss actor {variant} must exist");
                world.ResolveBossReplaceeDefinition(def!).Name.Should().BeEquivalentTo(canonical,
                    $"CheckReplacee must map {variant} -> {canonical}");
            }

            // 2. Verify MAP07 boss death specials are deduplicated to Fatso (666) and Arachnotron (667).
            int fatsoId = composer.GetByExactName("Fatso")!.Id;
            int arachId = composer.GetByExactName("Arachnotron")!.Id;
            world.BossDeathSpecials.Count(s => s.EntityDefinitionId == fatsoId).Should().Be(1);
            world.BossDeathSpecials.Count(s => s.EntityDefinitionId == arachId).Should().Be(1);

            var tag666Sectors = world.FindBySectorTag(666);
            var tag667Sectors = world.FindBySectorTag(667);
            tag666Sectors.Should().NotBeEmpty();
            tag667Sectors.Should().NotBeEmpty();
            double initial666Z = tag666Sectors[0].Floor.Z;
            double initial667Z = tag667Sectors[0].Floor.Z;

            // Collect spawned MAP07 Mancubi (Fatso replacees).
            var mancubi = new List<Helion.World.Entities.Entity>();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDead() && world.ResolveBossReplaceeDefinition(e.Definition).Id == fatsoId)
                    mancubi.Add(e);
            }
            output.WriteLine($"MAP07 initial living Mancubi: {mancubi.Count} [{string.Join(", ", mancubi.Select(m => m.Definition.Name))}]");
            mancubi.Count.Should().BeGreaterThan(0, "MAP07 must spawn Mancubus variants");

            // Also spawn a DECORATE PB_Daedabus to verify mixed ZScript+DECORATE sibling variants count together.
            var daedabusDef = composer.GetByExactName("PB_Daedabus")!;
            var extraDaedabus = world.EntityManager.Create(daedabusDef, mancubi[0].Position, 0, 0, 0, default)!;
            extraDaedabus.Should().NotBeNull();
            world.Tick();

            // Kill all originally spawned Mancubi while extraDaedabus is still alive -> tag 666 must NOT lower yet!
            foreach (var manc in mancubi)
                manc.Kill(world.Player);
            for (int t = 0; t < 20; t++)
                world.Tick();

            tag666Sectors[0].ActiveFloorMove.Should().BeNull("tag 666 must not lower while a sibling Mancubus variant (PB_Daedabus) is still alive");
            tag666Sectors[0].Floor.Z.Should().Be(initial666Z);

            // Kill the final Mancubus variant -> tag 666 MUST lower!
            extraDaedabus.Kill(world.Player);
            for (int t = 0; t < 20; t++)
                world.Tick();

            output.WriteLine($"After last Mancubus killed: tag666 activeMove={tag666Sectors[0].ActiveFloorMove != null}, floorZ={tag666Sectors[0].Floor.Z} (was {initial666Z})");
            (tag666Sectors[0].ActiveFloorMove != null || tag666Sectors[0].Floor.Z < initial666Z).Should().BeTrue(
                "killing the last Mancubus variant on MAP07 must trigger the tag 666 floor lowering special");

            // Run floor move to completion.
            for (int t = 0; t < 200 && tag666Sectors[0].ActiveFloorMove != null; t++)
                world.Tick();
            tag666Sectors[0].Floor.Z.Should().BeLessThan(initial666Z, "tag 666 outer wall sectors must lower");

            // 3. Save & reload mid-MAP07, then verify killing all Arachnotron variants (mixed ZScript+DECORATE) raises tag 667!
            var rawModel = world.ToWorldModel();
            byte[] serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                rawModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            var loadedModel = System.Text.Json.JsonSerializer.Deserialize(
                serialized, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP07");
            var map = archives.FindMap("MAP07")!;
            var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP07", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;
            var sk = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

            using var gd = new GlobalData();
            using var loadedWorld = WorldLayer.CreateWorldGeometry(
                gd, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                mapDef, sk, om, null, loadedModel, new DoomRandom(), unitTest: true)!;
            loadedWorld.Start(loadedModel);
            loadedWorld.Finalize(false);
            loadedWorld.Player.Flags.SetInvulnerable();

            var loadedTag667 = loadedWorld.FindBySectorTag(667)[0];
            loadedTag667.Floor.Z.Should().Be(initial667Z);

            var arachnotrons = new List<Helion.World.Entities.Entity>();
            for (var e = loadedWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDead() && loadedWorld.ResolveBossReplaceeDefinition(e.Definition).Id == arachId)
                    arachnotrons.Add(e);
            }
            output.WriteLine($"MAP07 reloaded living Arachnotrons: {arachnotrons.Count} [{string.Join(", ", arachnotrons.Select(a => a.Definition.Name))}]");
            arachnotrons.Count.Should().BeGreaterThan(0, "MAP07 must have living Arachnotron variants after reload");

            // Spawn an extra DECORATE PB_Arachnophyte alongside the ZScript PB_Arachnotron1s.
            var phyteDef = loadedWorld.EntityManager.DefinitionComposer.GetByExactName("PB_Arachnophyte")!;
            var extraPhyte = loadedWorld.EntityManager.Create(phyteDef, arachnotrons[0].Position, 0, 0, 0, default)!;
            extraPhyte.Should().NotBeNull();
            loadedWorld.Tick();

            foreach (var arach in arachnotrons)
                arach.Kill(loadedWorld.Player);
            for (int t = 0; t < 20; t++)
                loadedWorld.Tick();

            loadedTag667.ActiveFloorMove.Should().BeNull("tag 667 must not raise while PB_Arachnophyte is still alive");
            loadedTag667.Floor.Z.Should().Be(initial667Z);

            extraPhyte.Kill(loadedWorld.Player);
            for (int t = 0; t < 30; t++)
                loadedWorld.Tick();

            output.WriteLine($"After last Arachnotron killed: tag667 activeMove={loadedTag667.ActiveFloorMove != null}, floorZ={loadedTag667.Floor.Z} (was {initial667Z})");
            (loadedTag667.ActiveFloorMove != null || loadedTag667.Floor.Z > initial667Z).Should().BeTrue(
                "killing the last Arachnotron variant on MAP07 must trigger the tag 667 step raising special");

            for (int t = 0; t < 200 && loadedTag667.ActiveFloorMove != null; t++)
                loadedWorld.Tick();
            loadedTag667.Floor.Z.Should().BeGreaterThan(initial667Z, "tag 667 exit step must raise");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Invulnerability Sphere and RadSuit auto-activate, render HUD visuals, protect from damaging floors, and survive save/load")]
    public void ProjectBrutality_InvulSphereAndRadSuitActivateRenderVisualsAndProtectPlayer()
    {
        if (!TryLoadProjectBrutalityMap("MAP05", out var archives, out _, out var world))
            return;

        try
        {
            var player = world!.Player;
            var composer = world.EntityManager.DefinitionComposer;
            var rt = world.ZScriptRuntime!;
            player.Health = 100;

            // Advance past visor boot-in so m0to1Float reaches 1.0 and PB_Hud_ZS draws all HUD elements.
            for (int t = 0; t < 60; t++)
            {
                player.Inventory.Remove("sae_extcam", 99);
                world.Tick();
            }

            // Helper: render PB_Hud_ZS and return drawn texture names + texts.
            (List<string> Textures, List<(int Color, string Text)> Texts) RenderHud(SinglePlayerWorld w)
            {
                var wRt = w.ZScriptRuntime!;
                var drawer = new DetailedRecordingScreenDrawer();
                var p = w.Player;
                wRt.RenderOverlay(drawer, new ZScriptVec3(p.Position.X, p.Position.Y, p.Position.Z + p.ViewZ), 0, 0, 0, 1.0, p, hudState: 1);
                var texNames = new List<string>(drawer.TextureCalls.Count);
                foreach (var call in drawer.TextureCalls)
                {
                    if (wRt.TryGetTextureInfo(call.TexIdx, out string name, out _, out _, out _, out _))
                        texNames.Add(name);
                }
                var texts = drawer.TextCalls.Select(c => (c.Color, c.Text)).ToList();
                return (texNames, texts);
            }

            // 1. Pick up PB_Invul (replaces InvulnerabilitySphere)
            var invulDef = composer.GetByName("PB_Invul");
            invulDef.Should().NotBeNull();
            var invulEntity = world.EntityManager.Create(invulDef!, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, invulEntity);

            player.Inventory.IsPowerupActive(PowerupType.Invulnerable).Should().BeTrue(
                "PB_Invul (+INVENTORY.AUTOACTIVATE) must invoke Use(true) -> PB_InvulGiver -> PB_PowerInvul");
            player.IsInvulnerable.Should().BeTrue();
            player.Flags.NoBlood().Should().BeTrue("PB_PowerInvul.InitEffect sets owner.bNOBLOOD = true");
            world.AcsExecutor.Hud.HasActiveFade.Should().BeTrue("PB_Invul.Use applies DarkGreen pickup blend");
            ZScriptWorldRuntime.CountScriptInventory(player, "PB_Invul").Should().Be(0,
                "consumed +AUTOACTIVATE pickup must not stay in ScriptInventory");

            // Verify invulnerability blocks damage
            int hpBeforeHit = player.Health;
            world.DamageEntity(player, null, 50, DamageType.Normal);
            player.Health.Should().Be(hpBeforeHit);

            // Tick a few times so PB_PowerInvul.DoEffect runs and Grin mugshot expires into animated godmode
            for (int t = 0; t < 75; t++)
                world.Tick();

            // Verify HUD draws PWRINVUL icon, countdown timer, and animated godmode mugshot (SGDSG*)
            var (invulTex, invulTexts) = RenderHud(world);
            output.WriteLine($"Invul HUD textures (powerup/mugshot): {string.Join(", ", invulTex.Where(n => n.StartsWith("PWR", StringComparison.OrdinalIgnoreCase) || n.StartsWith("SG", StringComparison.OrdinalIgnoreCase) || n.StartsWith("SF", StringComparison.OrdinalIgnoreCase) || n.StartsWith("STF", StringComparison.OrdinalIgnoreCase)))}");
            output.WriteLine($"Invul HUD texts: {string.Join(" | ", invulTexts.Select(t => $"{t.Text}(col={t.Color})"))}");

            invulTex.Should().Contain(n => n.Equals("PWRINVUL", StringComparison.OrdinalIgnoreCase),
                "PB_DrawPowerups must iterate plr.inv and draw PWRINVUL while PB_PowerInvul is active");
            invulTex.Should().Contain(n => n.StartsWith("SGDSG", StringComparison.OrdinalIgnoreCase),
                "PBHud_DrawSpecialMugshot must render PB animated godmode mugshot (SGDSG*) while invulnerable");
            invulTexts.Should().Contain(t => t.Text.StartsWith("00:2", StringComparison.Ordinal),
                "PB_DrawPowerups must draw the remaining Invulnerability countdown timer");

            // Verify optional Invulnerability post-process shader toggles cleanly via pb_powerup_shaders
            rt.SetOrCreateCVar("pb_powerup_shaders", Helion.Resources.Definitions.ZDoom.CVarInfoType.Bool, "true");
            world.Tick();
            rt.PostProcessShaders.IsEnabled("Invulnerability").Should().BeTrue(
                "PB_PowerInvul.DoEffect enables the Invulnerability shader when pb_powerup_shaders is true");
            archives!.Entries.FindByPath("Shaders/Invulnerability.fp").Should().NotBeNull();
            rt.SetOrCreateCVar("pb_powerup_shaders", Helion.Resources.Definitions.ZDoom.CVarInfoType.Bool, "false");
            world.Tick();
            rt.PostProcessShaders.IsEnabled("Invulnerability").Should().BeFalse();

            // Verify picking up a second PB_Invul refreshes the timer cleanly
            int ticsBeforeRefresh = player.Inventory.GetPowerup(PowerupType.Invulnerable)!.Ticks;
            var invulEntity2 = world.EntityManager.Create(invulDef!, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, invulEntity2);
            player.Inventory.GetPowerup(PowerupType.Invulnerable)!.Ticks.Should().BeGreaterThan(ticsBeforeRefresh);

            // Clear invulnerability before testing RadSuit protection
            player.Inventory.ClearPowerups();
            player.IsInvulnerable.Should().BeFalse();

            // 2. Pick up PB_RadSuit (replaces RadSuit)
            var radDef = composer.GetByName("PB_RadSuit");
            radDef.Should().NotBeNull();
            var radEntity = world.EntityManager.Create(radDef!, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, radEntity);

            player.Inventory.IsPowerupActive(PowerupType.IronFeet).Should().BeTrue(
                "PB_RadSuit (+INVENTORY.AUTOACTIVATE) must invoke Use(true) -> PB_SuitGiver -> PB_PowerIronFeet");
            ZScriptWorldRuntime.CountScriptInventory(player, "PB_PowerIronFeet").Should().Be(1,
                "PB_Hud.zs checks GetAmount(\"PB_PowerIronFeet\") == 1 for the RADSUIT visor overlay");
            ZScriptWorldRuntime.CountScriptInventory(player, "PB_RadSuit").Should().Be(0,
                "consumed PB_RadSuit pickup must not stay in ScriptInventory");

            world.Tick();
            var (radTex, radTexts) = RenderHud(world);
            output.WriteLine($"RadSuit HUD textures (powerup/visor): {string.Join(", ", radTex.Where(n => n.StartsWith("PWR", StringComparison.OrdinalIgnoreCase) || n.Equals("RADSUIT", StringComparison.OrdinalIgnoreCase)))}");
            radTex.Should().Contain(n => n.Equals("PWRRADSU", StringComparison.OrdinalIgnoreCase),
                "PB_DrawPowerups must draw PWRRADSU icon while PB_PowerIronFeet is active");
            radTex.Count(n => n.Equals("RADSUIT", StringComparison.OrdinalIgnoreCase)).Should().Be(2,
                "PB_Hud_ZS must draw the RADSUIT green visor overlay on left and right sides while PB_PowerIronFeet is active");
            radTexts.Should().Contain(t => t.Text.StartsWith("00:5", StringComparison.Ordinal) || t.Text.StartsWith("01:00", StringComparison.Ordinal),
                "PB_DrawPowerups must draw the remaining RadSuit countdown timer");

            // Verify damaging floor protection (both standard and 100%-leaky 20% floor blocked by PB_PowerIronFeet.AbsorbDamage('Slime'))
            player.Health = 100;
            player.Armor = 0;
            player.Position.Z = player.Sector.Floor.Z;
            player.Sector.SetDamageSpecial(new Helion.World.Special.Specials.SectorDamageSpecial(
                world, player.Sector, damage: 20, radSuitLeakChance: 255, damageInterval: 1));

            for (int t = 0; t < 10; t++)
                world.Tick();
            player.Health.Should().Be(100,
                "PB_PowerIronFeet must protect the player from both standard and leaky damaging floors");

            // Verify PB_PowerIronFeet.ModifyDamage / AbsorbDamage also protect against Fire, Poison, Disintegrate, and Drowning
            world.DamageEntity(player, null, 25, DamageType.Normal, customDamageType: "Fire");
            world.DamageEntity(player, null, 25, DamageType.Normal, customDamageType: "Poison");
            world.DamageEntity(player, null, 25, DamageType.Normal, customDamageType: "Disintegrate");
            world.DamageEntity(player, null, 25, DamageType.Drowning, customDamageType: "Drowning");
            player.Health.Should().Be(100,
                "PB_PowerIronFeet.ModifyDamage/AbsorbDamage must negate Fire, Poison, Disintegrate, and Drowning damage");

            // 3. Save & reload with BOTH PB_PowerInvul and PB_PowerIronFeet active -> frame-0 HUD & protection must persist!
            var invulEntity3 = world.EntityManager.Create(invulDef!, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, invulEntity3);
            world.Tick();

            var rawModel = world.ToWorldModel();
            byte[] serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                rawModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            var loadedModel = System.Text.Json.JsonSerializer.Deserialize(
                serialized, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var map = archives.FindMap("MAP05")!;
            var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP05", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;
            var sk = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

            using var gd = new GlobalData();
            using var loadedWorld = WorldLayer.CreateWorldGeometry(
                gd, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                mapDef, sk, om, null, loadedModel, new DoomRandom(), unitTest: true)!;
            loadedWorld.Start(loadedModel);
            loadedWorld.Finalize(false);

            // Render BEFORE ticking to verify frame-0 save/load restoration of ScriptInstance + plr.inv
            var (loadedTex, _) = RenderHud(loadedWorld);
            loadedTex.Should().Contain(n => n.Equals("PWRINVUL", StringComparison.OrdinalIgnoreCase),
                "PWRINVUL must render immediately on frame 0 after loading a saved game");
            loadedTex.Should().Contain(n => n.Equals("PWRRADSU", StringComparison.OrdinalIgnoreCase),
                "PWRRADSU must render immediately on frame 0 after loading a saved game");
            loadedTex.Should().Contain(n => n.Equals("RADSUIT", StringComparison.OrdinalIgnoreCase),
                "RADSUIT visor overlay must render immediately on frame 0 after loading a saved game");

            // Remove invul on loaded world, verify radsuit still protects from damaging floor after reload
            loadedWorld.Player.Inventory.Remove("PB_PowerInvul", 1);
            loadedWorld.Player.IsInvulnerable.Should().BeFalse();
            loadedWorld.Player.Health = 100;
            loadedWorld.Player.Position.Z = loadedWorld.Player.Sector.Floor.Z;
            loadedWorld.Player.Sector.SetDamageSpecial(new Helion.World.Special.Specials.SectorDamageSpecial(
                loadedWorld, loadedWorld.Player.Sector, damage: 20, radSuitLeakChance: 255, damageInterval: 1));
            for (int t = 0; t < 5; t++)
                loadedWorld.Tick();
            loadedWorld.Player.Health.Should().Be(100, "RadSuit floor protection must persist across save/load");

            // Removing RadSuit must immediately resume damaging floor ticks
            loadedWorld.Player.Inventory.Remove("PB_PowerIronFeet", 1);
            loadedWorld.Player.Inventory.IsPowerupActive(PowerupType.IronFeet).Should().BeFalse();
            loadedWorld.Tick();
            loadedWorld.Player.Health.Should().BeLessThan(100, "removing RadSuit must stop protecting from damaging floor");

            // 4. Verify other PB_Inventory +AUTOACTIVATE pickups (PB_Soulsphere, PB_Megasphere) also activate on pickup
            loadedWorld.Player.Sector.SetDamageSpecial(null);
            loadedWorld.Player.Health = 50;
            loadedWorld.Player.Armor = 0;
            var soulDef = loadedWorld.EntityManager.DefinitionComposer.GetByName("PB_Soulsphere")!;
            var soulEntity = loadedWorld.EntityManager.Create(soulDef, loadedWorld.Player.Position, 0, 0, 0, default)!;
            loadedWorld.PerformItemPickup(loadedWorld.Player, soulEntity);
            loadedWorld.Player.Health.Should().Be(150, "PB_Soulsphere.Use(true) must heal +100 up to 200");

            var megaDef = loadedWorld.EntityManager.DefinitionComposer.GetByName("PB_Megasphere")!;
            var megaEntity = loadedWorld.EntityManager.Create(megaDef, loadedWorld.Player.Position, 0, 0, 0, default)!;
            loadedWorld.PerformItemPickup(loadedWorld.Player, megaEntity);
            loadedWorld.Player.Health.Should().Be(200, "PB_Megasphere.Use(true) must heal to 200");
            loadedWorld.Player.Armor.Should().BeGreaterThanOrEqualTo(200, "PB_Megasphere.Use(true) must grant PB_BlueArmor");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Ceiling blood never spawns on sky ceilings, skyflatnum matches F_SKY1, and LineTrace reports TRACE_HasHitSky")]
    public void ProjectBrutality_NoCeilingBloodOnSkyCeilings()
    {
        if (!TryLoadProjectBrutalityMap("MAP07", out var archives, out _, out var world))
            return;

        try
        {
            var rt = world!.ZScriptRuntime!;
            var composer = world.EntityManager.DefinitionComposer;
            var tm = world.ArchiveCollection.TextureManager;

            // Find both a sky-ceiling sector and a solid-ceiling sector with valid interior points on MAP07.
            static bool TryFindSectorPoint(SinglePlayerWorld w, Helion.World.Geometry.Sectors.Sector s, out Vec2D pt)
            {
                var box = s.GetBoundingBox();
                var center = (box.Min + box.Max) * 0.5;
                if (w.ToSubsector(center.X, center.Y).Sector == s)
                {
                    pt = center;
                    return true;
                }
                foreach (var line in s.Lines)
                {
                    var seg = line.Segment;
                    var mid = (seg.Start + seg.End) * 0.5;
                    var dir = seg.Delta.Unit();
                    var perp = new Vec2D(-dir.Y, dir.X) * 4.0;
                    var p1 = mid + perp;
                    if (w.ToSubsector(p1.X, p1.Y).Sector == s) { pt = p1; return true; }
                    var p2 = mid - perp;
                    if (w.ToSubsector(p2.X, p2.Y).Sector == s) { pt = p2; return true; }
                }
                pt = default;
                return false;
            }

            Helion.World.Geometry.Sectors.Sector? skySector = null;
            Vec2D skyCenter = default;
            Helion.World.Geometry.Sectors.Sector? solidSector = null;
            Vec2D solidCenter = default;
            for (int i = 0; i < world.Sectors.Count; i++)
            {
                var s = world.Sectors[i];
                if (s.Ceiling.Z - s.Floor.Z < 64) continue;
                if (skySector == null && tm.IsSkyTexture(s.Ceiling.TextureHandle) && TryFindSectorPoint(world, s, out skyCenter))
                    skySector = s;
                else if (solidSector == null && !tm.IsSkyTexture(s.Ceiling.TextureHandle) && TryFindSectorPoint(world, s, out solidCenter))
                    solidSector = s;
                if (skySector != null && solidSector != null)
                    break;
            }
            skySector.Should().NotBeNull("MAP07 must have an outdoor sky sector");
            solidSector.Should().NotBeNull("MAP07 must have an indoor solid-ceiling sector");

            // 1. skyflatnum must resolve to the actual F_SKY1 flat handle and compare equal via ZScript TextureId equality.
            int skyHandle = rt.ResolveSkyFlatTextureHandle();
            skyHandle.Should().Be(skySector!.Ceiling.TextureHandle,
                "ResolveSkyFlatTextureHandle must resolve F_SKY1 in ResourceNamespace.Flats");
            skyHandle.Should().BeGreaterThan(0);

            var skyTexObj1 = rt.CreateTextureId(skyHandle);
            var skyTexObj2 = rt.CreateTextureId(skyHandle);
            ReferenceEquals(skyTexObj1, skyTexObj2).Should().BeTrue("CreateTextureId caches TextureId wrappers");

            // Verify NashGoreStatics.CheckSky returns true under a sky ceiling and false under a solid ceiling.
            var checkSkyMethod = rt.Program.FindClass("NashGoreStatics")?.FindMethod("CheckSky");
            checkSkyMethod.Should().NotBeNull();

            var probeDef = composer.GetByName("DoomImp") ?? composer.GetByName("PB_BloodSpot")!;
            var skyProbe = world.EntityManager.Create(probeDef, new Vec3D(skyCenter.X, skyCenter.Y, skySector.Ceiling.Z - 1.0), 0, 0, 0, default)!;
            skyProbe.Position.Z = skySector.Ceiling.Z - 1.0;
            bool isSkyResult = rt.Vm.InvokeMethod(checkSkyMethod!, null, [ZScriptValue.FromRef(rt.GetOrWrapEntity(skyProbe))]).AsBool();
            isSkyResult.Should().BeTrue("NashGoreStatics.CheckSky must return true when ceilingpic == skyflatnum");

            var solidProbe = world.EntityManager.Create(probeDef, new Vec3D(solidCenter.X, solidCenter.Y, solidSector.Ceiling.Z - 1.0), 0, 0, 0, default)!;
            solidProbe.Position.Z = solidSector.Ceiling.Z - 1.0;
            bool isSolidSkyResult = rt.Vm.InvokeMethod(checkSkyMethod!, null, [ZScriptValue.FromRef(rt.GetOrWrapEntity(solidProbe))]).AsBool();
            isSolidSkyResult.Should().BeFalse("NashGoreStatics.CheckSky must return false under a solid ceiling");

            // Verify FLineTraceData, TraceResults, and LineTracer expose TRACE_Hit* enum constants
            // (NashGoreBlood.zc checks `t.HitType == t.TRACE_HitCeiling` on an FLineTraceData instance).
            var traceDataCls = rt.Program.FindClass("FLineTraceData")!;
            var traceResultsCls = rt.Program.FindClass("TraceResults")!;
            var lineTracerCls = rt.Program.FindClass("LineTracer")!;
            foreach (var cls in new[] { traceDataCls, traceResultsCls, lineTracerCls })
            {
                cls.TryFindConstant("TRACE_HitNone", out var hitNone).Should().BeTrue();
                hitNone.AsInt().Should().Be(0);
                cls.TryFindConstant("TRACE_HitFloor", out var hitFloor).Should().BeTrue();
                hitFloor.AsInt().Should().Be(1);
                cls.TryFindConstant("TRACE_HitCeiling", out var hitCeil).Should().BeTrue();
                hitCeil.AsInt().Should().Be(2);
                cls.TryFindConstant("TRACE_HitWall", out var hitWall).Should().BeTrue();
                hitWall.AsInt().Should().Be(3);
                cls.TryFindConstant("TRACE_HasHitSky", out var hitSky).Should().BeTrue();
                hitSky.AsInt().Should().Be(6);
            }

            // 2. Actor.LineTrace upward toward a sky ceiling must return TRACE_HasHitSky (6), NOT TRACE_HitCeiling (2).
            var lineTraceMethod = rt.Program.FindClass("Actor")!.FindMethod("LineTrace")!;
            var hitTypeField = traceDataCls.FindField("HitType")!;
            var hitTexField = traceDataCls.FindField("HitTexture")!;

            skyProbe.Position.Z = skySector.Ceiling.Z - 16.0;
            var skyTraceData = traceDataCls.CreateInstance(0);
            rt.Vm.InvokeMethod(lineTraceMethod, rt.GetOrWrapEntity(skyProbe),
            [
                ZScriptValue.FromFloat(0.0),   // angle
                ZScriptValue.FromFloat(32.0),  // distance
                ZScriptValue.FromFloat(-90.0), // straight up (ZDoom pitch < 0 is up)
                ZScriptValue.FromInt(2),       // TRF_THRUACTORS
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromRef(skyTraceData)
            ]);
            skyTraceData.GetScriptField(hitTypeField).AsInt().Should().Be(6,
                "LineTrace hitting a sky ceiling must report TRACE_HasHitSky (6), not TRACE_HitCeiling (2)");
            var hitTexObj = skyTraceData.GetScriptField(hitTexField).RefVal as ZScriptObject;
            hitTexObj.Should().NotBeNull();
            ((int)hitTexObj!.NativeHost!).Should().Be(skyHandle);

            solidProbe.Position.Z = solidSector.Ceiling.Z - 16.0;
            var solidTraceData = traceDataCls.CreateInstance(0);
            rt.Vm.InvokeMethod(lineTraceMethod, rt.GetOrWrapEntity(solidProbe),
            [
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromFloat(32.0),
                ZScriptValue.FromFloat(-90.0),
                ZScriptValue.FromInt(2),
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromFloat(0.0),
                ZScriptValue.FromRef(solidTraceData)
            ]);
            solidTraceData.GetScriptField(hitTypeField).AsInt().Should().Be(2,
                "LineTrace hitting a solid ceiling must still report TRACE_HitCeiling (2)");

            // 3. Invoking NashGoreBloodBase.SpawnCeilingBlood() outdoors (both mid-air where 32-unit traces hit nothing
            //    and right beneath a sky ceiling where upward traces hit F_SKY1) must spawn ZERO PB_BloodSpotCeiling entities.
            //    Advance 1 tick first so NashGoreHandler.WorldTick() initializes maxgore from nashgore_maxgore (matches GZDoom).
            world.Tick();
            var ceilBloodDef = composer.GetByName("PB_BloodSpotCeiling")!;
            var bloodSpawnerDef = composer.GetByName("PB_MuchBlood")!;
            var spawnCeilingBloodMethod = rt.Program.FindClass("NashGoreBloodBase")!.FindMethod("SpawnCeilingBlood")!;

            int CountCeilBlood()
            {
                int c = 0;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && e.Definition.Id == ceilBloodDef.Id)
                        c++;
                return c;
            }

            int beforeSky = CountCeilBlood();
            // 3a. Mid-air under an outdoor sky ceiling (traces hit nothing -> TRACE_HitNone == 0 != t.TRACE_HitCeiling == 2).
            var skyMidAirSource = world.EntityManager.Create(bloodSpawnerDef, new Vec3D(skyCenter.X, skyCenter.Y, skySector.Floor.Z + 16.0), 0, 0, 0, default)!;
            skyMidAirSource.Position.Z = skySector.Floor.Z + 16.0;
            for (int i = 0; i < 40; i++)
                rt.Vm.InvokeMethod(spawnCeilingBloodMethod, rt.GetOrWrapEntity(skyMidAirSource), ReadOnlySpan<ZScriptValue>.Empty);
            CountCeilBlood().Should().Be(beforeSky,
                "SpawnCeilingBlood() in open air when LineTrace hits nothing must never spawn PB_BloodSpotCeiling");

            // 3b. Right beneath a sky ceiling (traces hit F_SKY1 -> TRACE_HasHitSky == 6 != t.TRACE_HitCeiling == 2).
            var skyBloodSource = world.EntityManager.Create(bloodSpawnerDef, new Vec3D(skyCenter.X, skyCenter.Y, skySector.Ceiling.Z - 12.0), 0, 0, 0, default)!;
            skyBloodSource.Position.Z = skySector.Ceiling.Z - 12.0;
            for (int i = 0; i < 40; i++)
                rt.Vm.InvokeMethod(spawnCeilingBloodMethod, rt.GetOrWrapEntity(skyBloodSource), ReadOnlySpan<ZScriptValue>.Empty);
            CountCeilBlood().Should().Be(beforeSky,
                "SpawnCeilingBlood() beneath a sky ceiling must never spawn PB_BloodSpotCeiling");

            // 4. Invoking SpawnCeilingBlood() beneath a solid ceiling MUST spawn PB_BloodSpotCeiling entities.
            int beforeSolid = CountCeilBlood();
            var solidBloodSource = world.EntityManager.Create(bloodSpawnerDef, new Vec3D(solidCenter.X, solidCenter.Y, solidSector.Ceiling.Z - 12.0), 0, 0, 0, default)!;
            solidBloodSource.Position.Z = solidSector.Ceiling.Z - 12.0;
            for (int i = 0; i < 40; i++)
                rt.Vm.InvokeMethod(spawnCeilingBloodMethod, rt.GetOrWrapEntity(solidBloodSource), ReadOnlySpan<ZScriptValue>.Empty);
            CountCeilBlood().Should().BeGreaterThan(beforeSolid,
                "SpawnCeilingBlood() beneath a solid ceiling must still spawn PB_BloodSpotCeiling");

            // 5. Verify ModelRenderer.IsFlatCeilingDecalOnSky allows solid-ceiling decals and culls any pre-existing saved sky-ceiling decals.
            var solidBlood = world.EntityManager.Create(ceilBloodDef, new Vec3D(solidCenter.X, solidCenter.Y, solidSector.Ceiling.Z), 0, 0, 0, default)!;
            world.Tick();
            solidBlood.IsDisposed.Should().BeFalse("PB_BloodSpotCeiling spawned under a solid ceiling must remain alive");

            var bdplIdx = archives!.EntityFrameTable.GetSpriteIndex("BDPL");
            var ceilModel = archives.Models.TryGetModelFrame(ceilBloodDef.Id, bdplIdx, 0)!;
            ceilModel.Should().NotBeNull();
            Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelRenderer.IsFlatCeilingDecalOnSky(solidBlood, ceilModel)
                .Should().BeFalse();

            // Simulate a pre-existing saved PB_BloodSpotCeiling stuck on a sky sector -> renderer must skip it.
            solidBlood.Sector = skySector;
            solidBlood.LowestCeilingZ = skySector.Ceiling.Z;
            solidBlood.Position.Z = skySector.Ceiling.Z;
            Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelRenderer.IsFlatCeilingDecalOnSky(solidBlood, ceilModel)
                .Should().BeTrue("flat ceiling decals already saved on sky ceilings must not render");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Deep below-origin sprites (NashGoreSquishyGibs SQSHA0) keep their anchor offset instead of stretching above ceilings into the sky")]
    public void ProjectBrutality_SquishyGibsSpriteOffsetDoesNotStretchAboveCeiling()
    {
        if (!TryLoadProjectBrutalityMap("MAP07", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;

            // Load the real SQSHA0 sprite from Project Brutality and verify its dimensions/offset.
            var sqshImg = archives!.ImageRetriever.Get("SQSHA0", ResourceNamespace.Sprites);
            sqshImg.Should().NotBeNull("SQSHA0 must exist in Project Brutality");
            sqshImg!.Height.Should().Be(80);
            sqshImg.Offset.Y.Should().Be(49);

            // Spawn NashGoreSquishyGibs in a sector with CeilingZ - FloorZ <= 147 (e.g. 120 units high).
            var squishyDef = composer.GetByName("NashGoreSquishyGibs");
            squishyDef.Should().NotBeNull();
            Helion.World.Geometry.Sectors.Sector? testSec = null;
            Vec2D testPt = default;
            for (int i = 0; i < world.Sectors.Count; i++)
            {
                var s = world.Sectors[i];
                double h = s.Ceiling.Z - s.Floor.Z;
                if (h >= 64 && h <= 140)
                {
                    var box = s.GetBoundingBox();
                    var c = (box.Min + box.Max) * 0.5;
                    if (world.ToSubsector(c.X, c.Y).Sector == s)
                    {
                        testSec = s;
                        testPt = c;
                        break;
                    }
                }
            }
            testSec.Should().NotBeNull("MAP07 must have a sector between 64 and 140 units tall");

            // Advance 1 tick so NashGoreHandler.WorldTick() initializes maxgore from nashgore_maxgore (matches GZDoom).
            world.Tick();
            var gib = world.EntityManager.Create(squishyDef!, new Vec3D(testPt.X, testPt.Y, testSec!.Floor.Z), 0, 0, 0, default)!;
            world.Tick();
            gib.IsDisposed.Should().BeFalse("NashGoreSquishyGibs must remain alive when CeilingZ - FloorZ <= 147");

            double expectedHeight = testSec.Ceiling.Z - testSec.Floor.Z;
            gib.Scale.Y.Should().BeApproximately(expectedHeight / 49.0, 1e-4);

            // ComputeSpriteOffsetZ must preserve SQSHA0's -31px offset rather than clamping it to -1px.
            int offsetZ = Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ComputeSpriteOffsetZ(
                sqshImg.Height,
                sqshImg.Offset.Y,
                sqshImg.BlankRowsFromBottom,
                texScaleY: 1.0,
                entityScaleY: gib.Scale.Y,
                zAboveFloor: gib.Position.Z - gib.HighestFloorSector.Floor.Z,
                skipClip: false,
                isInventoryPickup: false,
                spriteClip: true,
                spriteClipMin: 16,
                spriteClipFactorMax: 0.02f);

            offsetZ.Should().Be(sqshImg.Offset.Y - sqshImg.Height,
                "SQSHA0 intentionally sinks 31px below origin so its top aligns flush to CeilingZ");

            double renderedTopZ = gib.Position.Z + (offsetZ + sqshImg.Height) * gib.Scale.Y;
            renderedTopZ.Should().BeApproximately(testSec.Ceiling.Z, 0.01,
                "NashGoreSquishyGibs top must match CeilingZ rather than overshooting above ceilings into the sky");

            // Standard Doom sprites with small foot-sinks (<= 10px) must STILL receive normal sprite-clip lifting.
            int impOffsetZ = Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ComputeSpriteOffsetZ(
                textureHeight: 56, textureOffsetY: 50, blankRowsFromBottom: 0, texScaleY: 1.0, entityScaleY: 1.0,
                zAboveFloor: 0, skipClip: false, isInventoryPickup: false, spriteClip: true, spriteClipMin: 16, spriteClipFactorMax: 0.02f);
            impOffsetZ.Should().Be(-1, "normal Doom monster small foot-sink (6px) must still be lifted by sprite-clip");

            int spidCorpseOffsetZ = Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ComputeSpriteOffsetZ(
                textureHeight: 38, textureOffsetY: 31, blankRowsFromBottom: 0, texScaleY: 1.0, entityScaleY: 1.0,
                zAboveFloor: 0, skipClip: false, isInventoryPickup: false, spriteClip: true, spriteClipMin: 16, spriteClipFactorMax: 0.02f);
            spidCorpseOffsetZ.Should().Be(0, "normal Doom corpse small foot-sink (7px) must still be lifted by sprite-clip");

            // High-res sprite scaled down via texScaleY (20px * 0.25 = 5 world units <= 10) must still be lifted.
            int hdOffsetZ = Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ComputeSpriteOffsetZ(
                textureHeight: 200, textureOffsetY: 180, blankRowsFromBottom: 0, texScaleY: 0.25, entityScaleY: 1.0,
                zAboveFloor: 0, skipClip: false, isInventoryPickup: false, spriteClip: true, spriteClipMin: 16, spriteClipFactorMax: 0.02f);
            hdOffsetZ.Should().Be(-4, "HD sprite with small world-space sink (5 units) must still be lifted");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: ZScript ammo subclasses resolve via GetParentAmmo, pick up cleanly into base ammo, and migrate legacy savegame duplicates")]
    public void ProjectBrutality_AmmoSubclassesResolveViaGetParentAmmoAndPickUpCleanly()
    {
        if (!TryLoadProjectBrutalityMap("MAP07", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;

            // 1. Verify GetParentAmmo-driven BaseInventoryName resolution for all PB ammo families and weapon magazines.
            var expectedMappings = new (string Subclass, string ExpectedBase)[]
            {
                ("PB_Shell", "PB_Shell"),
                ("PB_ShellBox", "PB_Shell"),
                ("PB_SingleShell", "PB_Shell"),
                ("PB_SingleShellSlug", "PB_Shell"),
                ("PB_SingleShellDragonsBreath", "PB_Shell"),
                ("PB_LowCalMag", "PB_LowCalMag"),
                ("PB_LowCalBox", "PB_LowCalMag"),
                ("PB_LowCalRound", "PB_LowCalMag"),
                ("PB_MagnumRound", "PB_LowCalMag"),
                ("PB_HighCalMag", "PB_HighCalMag"),
                ("PB_HighCalBox", "PB_HighCalMag"),
                ("PB_HighCalRound", "PB_HighCalMag"),
                ("PB_HigherCalRound", "PB_HighCalMag"),
                ("PB_MissileRound", "PB_HighCalMag"),
                ("PB_RocketAmmo", "PB_RocketAmmo"),
                ("PB_RocketBox", "PB_RocketAmmo"),
                ("PB_SGLAmmo", "PB_RocketAmmo"),
                ("PB_SGLAmmoAcid", "PB_RocketAmmo"),
                ("PB_SGLAmmoCryo", "PB_RocketAmmo"),
                ("PB_SGLAmmoFire", "PB_RocketAmmo"),
                ("PB_SGLAmmoSticky", "PB_RocketAmmo"),
                ("PB_Cell", "PB_Cell"),
                ("PB_CellPack", "PB_Cell"),
                ("PB_DTech", "PB_DTech"),
                ("PB_DTechLarge", "PB_DTech"),
                ("PB_PermaDTech", "PB_DTech"),
                ("PB_PermaDTechLarge", "PB_DTech"),
                // PB_WeaponAmmo subclasses must stay distinct weapon magazines, NOT collapse into PB_WeaponAmmo.
                ("ShotgunAmmo", "ShotgunAmmo"),
                ("DeagleAmmo", "DeagleAmmo"),
                ("RevolverAmmo", "RevolverAmmo"),
                ("PlasmaAmmo", "PlasmaAmmo"),
            };

            foreach (var (sub, expectedBase) in expectedMappings)
            {
                var def = composer.GetByExactName(sub);
                def.Should().NotBeNull($"Project Brutality must define {sub}");
                Helion.World.Entities.Inventories.Inventory.GetBaseInventoryName(def!).Should().BeEquivalentTo(expectedBase,
                    $"{sub} must resolve its parent ammo to {expectedBase} via GetParentAmmo()");
            }

            // 2. Picking up PB_Backpack must not create separate PB_ShellBox / PB_SingleShell / PB_SGLAmmo inventory items.
            var backpackDef = composer.GetByExactName("PB_Backpack")!;
            var backpackEnt = world.EntityManager.Create(backpackDef, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, backpackEnt);

            var invModel = new Helion.Models.InventoryModel { Items = [], Weapons = [], Powerups = [] };
            player.Inventory.ToInventoryModel(invModel);
            invModel.Items.Select(x => x.Name).Should().NotContain(
                n => n.Equals("PB_ShellBox", StringComparison.OrdinalIgnoreCase) ||
                     n.Equals("PB_SingleShell", StringComparison.OrdinalIgnoreCase) ||
                     n.Equals("PB_SGLAmmo", StringComparison.OrdinalIgnoreCase),
                "PB_Backpack must store ammo under canonical base ammo classes, not subclass boxes");

            // 3. With PB_Shell at 43/100 (matching the bug report), picking up two PB_ShellBox items must add +12 each (43 -> 55 -> 67).
            var shellDef = composer.GetByExactName("PB_Shell")!;
            var shellBoxDef = composer.GetByExactName("PB_ShellBox")!;
            player.Inventory.SetAmount(shellDef, 43);
            player.Inventory.Amount(shellDef).Should().Be(43);

            string? lastPickupMsg = null;
            world.PlayerMessage += (_, e) => lastPickupMsg = e.Args.Message;

            var box1 = world.EntityManager.Create(shellBoxDef, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, box1);
            box1.IsDisposed.Should().BeTrue("first PB_ShellBox must be picked up when PB_Shell is 43/100");
            player.Inventory.Amount(shellDef).Should().Be(55);
            lastPickupMsg.Should().Be("+12 Shotgun Shells");

            var box2 = world.EntityManager.Create(shellBoxDef, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, box2);
            box2.IsDisposed.Should().BeTrue("second PB_ShellBox must be picked up when PB_Shell is 55/100");
            player.Inventory.Amount(shellDef).Should().Be(67);

            // At full 100/100 shells, PB_ShellBox must NOT be picked up.
            player.Inventory.SetAmount(shellDef, 100);
            var boxFull = world.EntityManager.Create(shellBoxDef, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, boxFull);
            boxFull.IsDisposed.Should().BeFalse("PB_ShellBox must remain on the ground when PB_Shell is already full (100/100)");
            player.Inventory.Amount(shellDef).Should().Be(100);

            // Also verify PB_RocketBox -> PB_RocketAmmo, PB_LowCalBox -> PB_LowCalMag, PB_HighCalBox -> PB_HighCalMag, PB_CellPack -> PB_Cell.
            var boxChecks = new (string BoxName, string BaseName, int ExpectedGain)[]
            {
                ("PB_RocketBox", "PB_RocketAmmo", 6),
                ("PB_LowCalBox", "PB_LowCalMag", 60),
                ("PB_HighCalBox", "PB_HighCalMag", 60),
                ("PB_CellPack", "PB_Cell", 100),
            };
            foreach (var (boxName, baseName, gain) in boxChecks)
            {
                var baseDef = composer.GetByExactName(baseName)!;
                var boxDef = composer.GetByExactName(boxName)!;
                player.Inventory.SetAmount(baseDef, 10);
                var boxEnt = world.EntityManager.Create(boxDef, player.Position, 0, 0, 0, default)!;
                world.PerformItemPickup(player, boxEnt);
                boxEnt.IsDisposed.Should().BeTrue($"{boxName} must be picked up into {baseName}");
                player.Inventory.Amount(baseDef).Should().Be(10 + gain);
            }

            // 4. Verify legacy savegame migration (stale PB_ShellBox=100 alongside PB_Shell=43, and PB_SGLAmmo=100 before PB_RocketAmmo=68).
            var legacyModel = new Helion.Models.PlayerModel
            {
                Inventory = new Helion.Models.InventoryModel
                {
                    Items =
                    [
                        new Helion.Models.InventoryItemModel { Name = "PB_Backpack", Amount = 1 },
                        new Helion.Models.InventoryItemModel { Name = "PB_SGLAmmo", Amount = 100 },
                        new Helion.Models.InventoryItemModel { Name = "PB_Shell", Amount = 43 },
                        new Helion.Models.InventoryItemModel { Name = "PB_ShellBox", Amount = 100 },
                        new Helion.Models.InventoryItemModel { Name = "PB_SingleShell", Amount = 100 },
                        new Helion.Models.InventoryItemModel { Name = "PB_RocketAmmo", Amount = 68 },
                    ],
                    Weapons = [],
                    Powerups = []
                }
            };

            var migrated = new Helion.World.Entities.Inventories.Inventory(legacyModel, player, composer);
            migrated.Amount("PB_Shell").Should().Be(43, "canonical PB_Shell=43 must not be overwritten by stale PB_ShellBox=100");
            migrated.Amount("PB_ShellBox").Should().Be(43, "querying PB_ShellBox must read canonical PB_Shell amount");
            migrated.Amount("PB_RocketAmmo").Should().Be(68, "canonical PB_RocketAmmo=68 must win even when stale PB_SGLAmmo=100 appeared earlier");
            migrated.Add(shellBoxDef, 12).Should().BeTrue("picking up PB_ShellBox after loading a legacy save must succeed");
            migrated.Amount("PB_Shell").Should().Be(55);
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Health and armor pickups report exact gain messages, obey caps, and never attach shadow inventory")]
    public void ProjectBrutality_HealthAndArmorPickupMessagesAndCaps()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            string? lastMsg = null;
            world.PlayerMessage += (_, e) => lastMsg = e.Args.Message;

            (bool PickedUp, string? Message, int NewHp, int NewArmor) TryPick(string className, int hp, int armor, string? armorDefName = null)
            {
                player.Health = hp;
                player.Armor = armor;
                player.ArmorDefinition = armorDefName != null ? composer.GetByExactName(armorDefName) : null;
                lastMsg = null;
                var def = composer.GetByExactName(className);
                def.Should().NotBeNull($"{className} must exist");
                var ent = world.EntityManager.Create(def!, player.Position, 0, 0, 0, default)!;
                if (ent.Definition.HasScriptTouch)
                    world.ZScriptRuntime?.InvokeTouch(ent, player);
                world.PerformItemPickup(player, ent);
                bool pickedUp = ent.IsDisposed;
                if (!pickedUp)
                    world.EntityManager.Destroy(ent);
                output.WriteLine($"  {className} @ HP={hp}, AP={armor} ({armorDefName ?? "none"}) => pickedUp={pickedUp}, msg='{lastMsg}', HP->{player.Health}, AP->{player.Armor}");
                return (pickedUp, lastMsg, player.Health, player.Armor);
            }

            // 1. Overhealed state (matching quicksave24: HP=289, AP=437 PB_BlueArmor):
            // PB_Stimpack & PB_Medikit must NOT be picked up (no negative "+-189 HP" messages!) and must never attach shadow inventory.
            var stimOver = TryPick("PB_Stimpack", 289, 437, "PB_BlueArmor");
            stimOver.PickedUp.Should().BeFalse("PB_Stimpack must not be picked up when already overhealed at 289 HP");
            stimOver.Message.Should().BeNull();
            stimOver.NewHp.Should().Be(289);

            var mediOver = TryPick("PB_Medikit", 289, 437, "PB_BlueArmor");
            mediOver.PickedUp.Should().BeFalse("PB_Medikit must not be picked up when already overhealed at 289 HP");
            mediOver.Message.Should().BeNull();
            mediOver.NewHp.Should().Be(289);

            // 2. Hurt & low-HP states: Medikit LowMessage formatting + repeated pickups must all consume cleanly.
            var mediLow = TryPick("PB_Medikit", 15, 0);
            mediLow.PickedUp.Should().BeTrue();
            mediLow.NewHp.Should().Be(40);
            mediLow.Message.Should().Be("Medikit (+25 much needed HP)");

            var mediMid = TryPick("PB_Medikit", 50, 0);
            mediMid.PickedUp.Should().BeTrue("2nd PB_Medikit must be consumed cleanly, not blocked by a shadow item");
            mediMid.NewHp.Should().Be(75);
            mediMid.Message.Should().Be("Medikit (+25 HP)");

            var mediCap = TryPick("PB_Medikit", 90, 0);
            mediCap.PickedUp.Should().BeTrue();
            mediCap.NewHp.Should().Be(100);
            mediCap.Message.Should().Be("Medikit (+10 HP)");

            var mediFull = TryPick("PB_Medikit", 100, 0);
            mediFull.PickedUp.Should().BeFalse("PB_Medikit must not be picked up at 100 HP");
            mediFull.Message.Should().BeNull();

            var stim1 = TryPick("PB_Stimpack", 50, 0);
            stim1.PickedUp.Should().BeTrue();
            stim1.NewHp.Should().Be(60);
            stim1.Message.Should().Be("Stimpack (+10 HP)");

            var stim2 = TryPick("PB_Stimpack", 95, 0);
            stim2.PickedUp.Should().BeTrue("2nd PB_Stimpack must be consumed cleanly");
            stim2.NewHp.Should().Be(100);
            stim2.Message.Should().Be("Stimpack (+5 HP)");

            var stimFull = TryPick("PB_Stimpack", 100, 0);
            stimFull.PickedUp.Should().BeFalse();
            stimFull.Message.Should().BeNull();

            // 3. Health bonuses (+ALWAYSPICKUP vs dropped/demon/cruelty -ALWAYSPICKUP).
            var hb1 = TryPick("PB_HealthBonus", 289, 437, "PB_BlueArmor");
            hb1.PickedUp.Should().BeTrue();
            hb1.NewHp.Should().Be(291);
            hb1.Message.Should().Be("Health Bonus (+2 HP)");

            var hbNearCap = TryPick("PB_HealthBonus", 499, 437, "PB_BlueArmor");
            hbNearCap.PickedUp.Should().BeTrue();
            hbNearCap.NewHp.Should().Be(500);
            hbNearCap.Message.Should().Be("Health Bonus (+1 HP)");

            var hbAtCap = TryPick("PB_HealthBonus", 500, 437, "PB_BlueArmor");
            hbAtCap.PickedUp.Should().BeTrue("map PB_HealthBonus has +INVENTORY.ALWAYSPICKUP");
            hbAtCap.NewHp.Should().Be(500);
            hbAtCap.Message.Should().Be("Health Bonus (+0 HP)");

            foreach (var (clsName, gain) in new[] { ("PB_HealthBonusDropped", 2), ("PB_DemonHPBonus", 2), ("PB_CrueltyHPBonus", 1) })
            {
                var p1 = TryPick(clsName, 289, 437, "PB_BlueArmor");
                p1.PickedUp.Should().BeTrue($"{clsName} 1st pickup below 500 HP must succeed");
                p1.NewHp.Should().Be(289 + gain);
                p1.Message.Should().Be($"Health Bonus (+{gain} HP)");

                var p2 = TryPick(clsName, 291, 437, "PB_BlueArmor");
                p2.PickedUp.Should().BeTrue($"{clsName} 2nd pickup below 500 HP must also be consumed");
                p2.NewHp.Should().Be(291 + gain);
                p2.Message.Should().Be($"Health Bonus (+{gain} HP)");

                var pFull = TryPick(clsName, 500, 437, "PB_BlueArmor");
                pFull.PickedUp.Should().BeFalse($"{clsName} has -INVENTORY.ALWAYSPICKUP and must not be picked up at 500 HP");
                pFull.Message.Should().BeNull();
            }

            // 4. Armor bonuses (+ALWAYSPICKUP vs dropped/demon/cruelty -ALWAYSPICKUP) and BasicArmorBonus SavePercent.
            var ab0 = TryPick("PB_ArmorBonus", 100, 0);
            ab0.PickedUp.Should().BeTrue();
            ab0.NewArmor.Should().Be(2);
            ab0.Message.Should().Be("Armor Bonus (+2 AP)");
            player.ArmorDefinition.Should().NotBeNull();
            player.ArmorDefinition!.Properties.Armor.SavePercent.Should().BeGreaterThan(30.0,
                "BasicArmorBonus must grant ~33.335% save percent, not 0.333333%");

            var abMid = TryPick("PB_ArmorBonus", 289, 437, "PB_BlueArmor");
            abMid.PickedUp.Should().BeTrue();
            abMid.NewArmor.Should().Be(439);
            abMid.Message.Should().Be("Armor Bonus (+2 AP)");
            player.ArmorDefinition!.Name.Should().Be("PB_BlueArmor");

            var abNearCap = TryPick("PB_ArmorBonus", 289, 499, "PB_BlueArmor");
            abNearCap.PickedUp.Should().BeTrue();
            abNearCap.NewArmor.Should().Be(500);
            abNearCap.Message.Should().Be("Armor Bonus (+1 AP)");

            var abAtCap = TryPick("PB_ArmorBonus", 289, 500, "PB_BlueArmor");
            abAtCap.PickedUp.Should().BeTrue("map PB_ArmorBonus inherits +INVENTORY.ALWAYSPICKUP");
            abAtCap.NewArmor.Should().Be(500);
            abAtCap.Message.Should().Be("Armor Bonus (+0 AP)");

            foreach (var (clsName, gain) in new[] { ("PB_ArmorBonusDropped", 2), ("PB_DemonAPBonus", 2), ("PB_CrueltyAPBonus", 1) })
            {
                var p1 = TryPick(clsName, 289, 437, "PB_BlueArmor");
                p1.PickedUp.Should().BeTrue($"{clsName} 1st pickup below 500 AP must succeed");
                p1.NewArmor.Should().Be(437 + gain);
                p1.Message.Should().Be($"Armor Bonus (+{gain} AP)");

                var p2 = TryPick(clsName, 289, 439, "PB_BlueArmor");
                p2.PickedUp.Should().BeTrue($"{clsName} 2nd pickup below 500 AP must also be consumed cleanly");
                p2.NewArmor.Should().Be(439 + gain);
                p2.Message.Should().Be($"Armor Bonus (+{gain} AP)");

                var pFull = TryPick(clsName, 289, 500, "PB_BlueArmor");
                pFull.PickedUp.Should().BeFalse($"{clsName} has -INVENTORY.ALWAYSPICKUP and must not be picked up at 500 AP");
                pFull.Message.Should().BeNull();
            }

            // 5. Armor vests (PB_GreenArmor, PB_BlueArmor): TryPickup runs BEFORE native give with real SavePercent/SaveAmount.
            var gaFresh = TryPick("PB_GreenArmor", 100, 0);
            gaFresh.PickedUp.Should().BeTrue("PB_GreenArmor at 0 AP must be picked up and consumed");
            gaFresh.NewArmor.Should().Be(100);
            gaFresh.Message.Should().Be("Light Recon Armor (100 AP)");
            player.ArmorDefinition!.Name.Should().Be("PB_GreenArmor");

            var baUpgrade = TryPick("PB_BlueArmor", 100, 50, "PB_GreenArmor");
            baUpgrade.PickedUp.Should().BeTrue("PB_BlueArmor must upgrade from 50 AP PB_GreenArmor");
            baUpgrade.NewArmor.Should().Be(200);
            baUpgrade.Message.Should().Be("Heavy Assault Armor (200 AP)");
            player.ArmorDefinition!.Name.Should().Be("PB_BlueArmor");

            var gaDowngrade = TryPick("PB_GreenArmor", 100, 100, "PB_BlueArmor");
            gaDowngrade.PickedUp.Should().BeFalse("PB_Armor.TryPickup must reject weaker Green Armor when wearing 100 Blue Armor");
            gaDowngrade.NewArmor.Should().Be(100);
            player.ArmorDefinition!.Name.Should().Be("PB_BlueArmor");

            var baOver = TryPick("PB_BlueArmor", 289, 437, "PB_BlueArmor");
            baOver.PickedUp.Should().BeFalse("PB_BlueArmor must not be picked up when already at 437 AP");
            baOver.NewArmor.Should().Be(437);

            // Wearing 90 Green Armor (>80% capacity): rejected automatically, accepted when holding USE.
            var gaRedundant = TryPick("PB_GreenArmor", 100, 90, "PB_GreenArmor");
            gaRedundant.PickedUp.Should().BeFalse("PB_GreenArmor at 90 AP (<20 delta) must be rejected without USE");
            gaRedundant.NewArmor.Should().Be(90);

            player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Use);
            try
            {
                var gaManual = TryPick("PB_GreenArmor", 100, 90, "PB_GreenArmor");
                gaManual.PickedUp.Should().BeTrue("holding USE must allow manually picking up PB_GreenArmor at 90 AP");
                gaManual.NewArmor.Should().Be(100);
                gaManual.Message.Should().Be("Light Recon Armor (100 AP)");
            }
            finally
            {
                player.TickCommand.Clear();
            }

            // 6. Powerup pickups (PB_Berserk, PB_Soulsphere, PB_Megasphere).
            var zerkLow = TryPick("PB_Berserk", 15, 0);
            zerkLow.PickedUp.Should().BeTrue();
            zerkLow.NewHp.Should().Be(100);
            zerkLow.Message.Should().Be("Berserk Pack (+85 much needed HP)");

            var zerkOver = TryPick("PB_Berserk", 289, 437, "PB_BlueArmor");
            zerkOver.PickedUp.Should().BeTrue();
            zerkOver.NewHp.Should().Be(289);
            zerkOver.Message.Should().Be("Berserk Pack (+0 HP)");

            var soulLow = TryPick("PB_Soulsphere", 15, 0);
            soulLow.PickedUp.Should().BeTrue();
            soulLow.NewHp.Should().Be(115);
            soulLow.Message.Should().Be("Soulsphere (+100 much needed HP)");

            var soulPartial = TryPick("PB_Soulsphere", 150, 0);
            soulPartial.PickedUp.Should().BeTrue();
            soulPartial.NewHp.Should().Be(200);
            soulPartial.Message.Should().Be("Soulsphere (+50 HP)");

            var mega = TryPick("PB_Megasphere", 50, 0);
            mega.PickedUp.Should().BeTrue();
            mega.NewHp.Should().Be(200);
            mega.NewArmor.Should().Be(200);
            mega.Message.Should().Be("Megasphere (200 HP/AP)");

            // 7. No shadow Health / BasicArmorPickup / BasicArmorBonus items should ever linger in player.ScriptInventory.
            var shadowHpAp = (player.ScriptInventory ?? [])
                .Where(inv => !inv.IsDestroyed &&
                    (inv.Class.IsDescendantOf("Health") ||
                     inv.Class.IsDescendantOf("BasicArmorPickup") ||
                     inv.Class.IsDescendantOf("BasicArmorBonus")))
                .Select(inv => inv.Class.Name)
                .ToList();
            shadowHpAp.Should().BeEmpty("instant-consume Health and Armor pickups must never attach shadow ScriptInventory objects");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Dynamic ammo pickup sprites (PB_Ammo) persist across save/load and recover on legacy saves")]
    public void ProjectBrutality_AmmoPickupScriptSpritesPersistAndRecoverOnSaveLoad()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var frameTable = world.ArchiveCollection.EntityFrameTable;
            int invisibleIdx = frameTable.InvisibleSpriteIndex;

            var ammoCases = new (string ClassName, string ExpectedSprite)[]
            {
                ("PB_ShellBox", "SB0X"),
                ("PB_Shell", "SHE1"),
                ("PB_RocketBox", "BR0K"),
                ("PB_RocketAmmo", "R0CK"),
                ("PB_LowCalMag", "MBLK"),
                ("PB_LowCalBox", "AMOK"),
                ("PB_HighCalMag", "CL1P"),
                ("PB_HighCalBox", "AMM0"),
            };

            var spawnedIds = new Dictionary<int, (string ClassName, string ExpectedSprite)>();
            for (int i = 0; i < ammoCases.Length; i++)
            {
                var (clsName, expectedSprite) = ammoCases[i];
                var def = composer.GetByExactName(clsName);
                def.Should().NotBeNull($"{clsName} must exist");
                var pos = world.Player.Position + new Vec3D(256 + i * 32, 0, 0);
                var ent = world.EntityManager.Create(def!, pos, 0, 0, 0, default)!;
                spawnedIds[ent.Id] = (clsName, expectedSprite);
            }

            // Advance 3 ticks so PB_Ammo runs `TNT1 A 1 PB_SetAmmoSprite` -> `#### A -1` (KeepSprite).
            for (int t = 0; t < 3; t++)
                world.Tick();

            foreach (var (id, (clsName, expectedSprite)) in spawnedIds)
            {
                var ent = world.EntityManager.FindById(id)!;
                ent.FrameState.Frame.KeepSprite.Should().BeTrue($"{clsName} should rest on #### A -1");
                frameTable.GetSpriteName(ent.ScriptSpriteIndex).Should().Be(expectedSprite,
                    $"{clsName} must set ScriptSpriteIndex to {expectedSprite}");
                Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer
                    .IsEntitySpriteInvisible(ent, invisibleIdx).Should().BeFalse();
            }

            // Serialize WorldModel
            var rawModel = world.ToWorldModel();
            byte[] serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                rawModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);

            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var map = archives.FindMap("MAP01")!;
            var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;
            var sk = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

            // 1. New save/load round-trip: EntityModel.ScriptSprite must persist and restore exact sprites on frame 0.
            var newModel = System.Text.Json.JsonSerializer.Deserialize(
                serialized, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
            foreach (var (id, (clsName, expectedSprite)) in spawnedIds)
            {
                var em = newModel.Entities.First(e => e.Id == id);
                em.ScriptSprite.Should().Be(expectedSprite, $"EntityModel for {clsName} must serialize ScriptSprite");
            }

            using (var gd = new GlobalData())
            using (var loadedWorld = WorldLayer.CreateWorldGeometry(
                gd, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                mapDef, sk, om, null, newModel, new DoomRandom(), unitTest: true)!)
            {
                loadedWorld.Start(newModel);
                loadedWorld.Finalize(false);
                var loadedFrameTable = loadedWorld.ArchiveCollection.EntityFrameTable;
                var loadedTm = loadedWorld.ArchiveCollection.TextureManager;
                foreach (var (id, (clsName, expectedSprite)) in spawnedIds)
                {
                    var ent = loadedWorld.EntityManager.FindById(id)!;
                    loadedFrameTable.GetSpriteName(ent.ScriptSpriteIndex).Should().Be(expectedSprite,
                        $"{clsName} must restore ScriptSpriteIndex={expectedSprite} on frame 0 after save/load");
                    loadedTm.HasSprite(ent.ScriptSpriteIndex).Should().BeTrue();
                    loadedTm.GetSpriteDefinition(ent.ScriptSpriteIndex).Should().NotBeNull();
                }
            }

            // 2. Legacy savegame recovery (matching quicksave24.hsg where ScriptSprite/ScriptFrame were not serialized):
            // Stripping ScriptSprite/ScriptFrame before loading must still recover every PB_Ammo sprite from ZScriptState.
            var legacyModel = System.Text.Json.JsonSerializer.Deserialize(
                serialized, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
            foreach (var em in legacyModel.Entities)
            {
                em.ScriptSprite = null;
                em.ScriptFrame = null;
            }

            using (var gdLegacy = new GlobalData())
            using (var legacyWorld = WorldLayer.CreateWorldGeometry(
                gdLegacy, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                mapDef, sk, om, null, legacyModel, new DoomRandom(), unitTest: true)!)
            {
                legacyWorld.Start(legacyModel);
                legacyWorld.Finalize(false);
                var legacyFrameTable = legacyWorld.ArchiveCollection.EntityFrameTable;
                var legacyTm = legacyWorld.ArchiveCollection.TextureManager;
                foreach (var (id, (clsName, expectedSprite)) in spawnedIds)
                {
                    var ent = legacyWorld.EntityManager.FindById(id)!;
                    legacyFrameTable.GetSpriteName(ent.ScriptSpriteIndex).Should().Be(expectedSprite,
                        $"legacy save without ScriptSprite must recover {expectedSprite} for {clsName} from restored ZScript state");
                    legacyTm.HasSprite(ent.ScriptSpriteIndex).Should().BeTrue();
                    legacyTm.GetSpriteDefinition(ent.ScriptSpriteIndex).Should().NotBeNull();
                }
            }
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Dual-wield PB_SSG stays visible across weapon switches, map transitions, and legacy savegames")]
    public void ProjectBrutality_DualWieldSSGPreservesAkimboAcrossWeaponSwitchMapTransitionAndLegacySaveLoad()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            var rt = world.ZScriptRuntime!;

            // Give two PB_SSGs, shells, RespectSSG (skip respect animation), and PB_RocketLauncher with LockOn mode
            var ssgDef = composer.GetByExactName("PB_SSG")!;
            var pistolDef = composer.GetByExactName("PB_Pistol")!;
            var rlDef = composer.GetByExactName("PB_RocketLauncher")!;
            var shellDef = composer.GetByExactName("PB_Shell")!;
            var respectSsgDef = composer.GetByExactName("RespectSSG")!;
            var respectDmrDef = composer.GetByExactName("RespectDMR")!;
            var respectPistolDef = composer.GetByExactName("RespectPistol")!;
            var ssgAmmoDef = composer.GetByExactName("SSGAmmoCounter")!;
            var leftSsgAmmoDef = composer.GetByExactName("LeftSSGAmmo")!;

            player.Inventory.SetAmount(shellDef, 50);
            player.Inventory.SetAmount(ssgAmmoDef, 2);
            player.Inventory.SetAmount(leftSsgAmmoDef, 2);
            player.GiveItem(respectSsgDef, null);
            player.GiveItem(respectDmrDef, null);
            player.GiveItem(respectPistolDef, null);
            player.GiveWeapon(ssgDef, giveDefaultAmmo: false, autoSwitch: false, amount: 2);
            player.GiveWeapon(rlDef, giveDefaultAmmo: false, autoSwitch: false, amount: 1);

            for (int t = 0; t < 40; t++)
                world.Tick();

            var ssg = player.Inventory.Weapons.GetWeapon("PB_SSG")!;
            var pistol = player.Inventory.Weapons.GetWeapon("PB_Pistol")!;
            var rl = player.Inventory.Weapons.GetWeapon("PB_RocketLauncher")!;
            ssg.Amount.Should().Be(2);

            // Set rocketLauncherMode = "LockOn" to also verify non-akimbo weapon mode persistence across map change
            var rlInst = rt.WrapWeapon(rl)!;
            var rlModeField = rlInst.Class.FindField("rocketLauncherMode")!;
            rlInst.SetScriptField(rlModeField, ZScriptValue.FromString("LockOn"));

            // Switch to PB_SSG (wait for initial PB_DMR WeaponRespect to complete if running) and enable dual wield
            player.ChangeWeapon(ssg);
            for (int t = 0; t < 200; t++)
            {
                world.Tick();
                if (player.Weapon == ssg && ssg.ReadyState)
                    break;
            }
            player.Weapon.Should().BeSameAs(ssg);

            rt.GiveScriptInventory(player, "GoWeaponSpecialAbility", 1);
            for (int t = 0; t < 40; t++)
                world.Tick();

            var ssgInst = rt.WrapWeapon(ssg)!;
            var akimboField = ssgInst.Class.FindField("akimboMode")!;
            output.WriteLine($"After special: wep={player.Weapon?.Definition.Name} frame={ssg.FrameState.Frame} idx={ssg.FrameState.FrameIndex} akimbo={ssgInst.GetScriptField(akimboField).AsBool()} dualInv={player.Inventory.CheckInventory("DualWieldingSSG")} goSpec={player.Inventory.CheckInventory("GoWeaponSpecialAbility")} overlays={(ssg.Overlays != null ? string.Join(",", ssg.Overlays.Keys) : "null")}");
            ssgInst.GetScriptField(akimboField).AsBool().Should().BeTrue("special action must enable akimboMode on PB_SSG");
            player.Inventory.CheckInventory("DualWieldingSSG").Should().Be(1);
            ssg.Overlays.Should().NotBeNull();
            ssg.Overlays!.ContainsKey(10).Should().BeTrue("dual-wield PB_SSG must have left overlay (layer 10)");
            ssg.Overlays!.ContainsKey(11).Should().BeTrue("dual-wield PB_SSG must have right overlay (layer 11)");

            // 1. Same-map switch away to PB_Pistol and back to PB_SSG: must remain visible with layers 10 & 11
            player.ChangeWeapon(pistol);
            for (int t = 0; t < 40; t++)
                world.Tick();
            player.Weapon.Should().BeSameAs(pistol);

            player.ChangeWeapon(ssg);
            for (int t = 0; t < 40; t++)
                world.Tick();
            player.Weapon.Should().BeSameAs(ssg);
            ssgInst.GetScriptField(akimboField).AsBool().Should().BeTrue();
            ssg.Overlays.Should().NotBeNull();
            ssg.Overlays!.ContainsKey(10).Should().BeTrue("switching back to dual PB_SSG must restore left overlay");
            ssg.Overlays!.ContainsKey(11).Should().BeTrue("switching back to dual PB_SSG must restore right overlay");

            // 2. Map transition (MAP01 -> MAP02 with existingPlayer): akimboMode & rocketLauncherMode must carry over!
            var map2Def = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var map2 = archives.FindMap("MAP02")!;
            var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
            zdbsp.RunZdbsp(map2.ArchivePath, "MAP02", out var om2).Should().BeTrue();
            om2!.Behavior = map2.Behavior;
            var sk = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

            byte[] serialized;
            using (var world2 = WorldLayer.CreateWorldGeometry(
                globalData!, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                map2Def, sk, om2, existingPlayer: player, worldModel: null, new DoomRandom(), unitTest: true)!)
            {
                world.Dispose();
                world = null;
                world2.Start(null);
                world2.Finalize(false);

                var player2 = world2.Player;
                var rt2 = world2.ZScriptRuntime!;
                var ssg2 = player2.Inventory.Weapons.GetWeapon("PB_SSG")!;
                var pistol2 = player2.Inventory.Weapons.GetWeapon("PB_Pistol")!;
                var rl2 = player2.Inventory.Weapons.GetWeapon("PB_RocketLauncher")!;

                ssg2.Amount.Should().Be(2);
                var ssg2Inst = rt2.WrapWeapon(ssg2)!;
                ssg2Inst.GetScriptField(ssg2Inst.Class.FindField("akimboMode")!).AsBool().Should().BeTrue(
                    "PB_SSG akimboMode must survive map transitions");
                var rl2Inst = rt2.WrapWeapon(rl2)!;
                rl2Inst.GetScriptField(rl2Inst.Class.FindField("rocketLauncherMode")!).AsString().Should().Be("LockOn",
                    "PB_RocketLauncher rocketLauncherMode must survive map transitions");

                // Tick on MAP02, switch to Pistol and back to SSG -> dual-wield overlays must be present (weapon never hidden!)
                for (int t = 0; t < 40; t++)
                    world2.Tick();
                ssg2.Overlays.Should().NotBeNull();
                ssg2.Overlays!.ContainsKey(10).Should().BeTrue("dual PB_SSG must render left overlay after map transition");
                ssg2.Overlays!.ContainsKey(11).Should().BeTrue("dual PB_SSG must render right overlay after map transition");

                player2.ChangeWeapon(pistol2);
                for (int t = 0; t < 40; t++)
                    world2.Tick();
                player2.ChangeWeapon(ssg2);
                for (int t = 0; t < 40; t++)
                    world2.Tick();
                ssg2.Overlays.Should().NotBeNull();
                ssg2.Overlays!.ContainsKey(10).Should().BeTrue("switching back to dual PB_SSG on MAP02 must not hide weapon");
                ssg2.Overlays!.ContainsKey(11).Should().BeTrue("switching back to dual PB_SSG on MAP02 must not hide weapon");

                // 3. Legacy desynced savegame (matching quicksave26.hsg: DualWieldingSSG=1, Amount=2, akimboMode=false,
                //    stuck on ReadyToFireDualWield with overlays 10/11 cleared): loading must reconcile & restore overlays!
                ssg2Inst.SetScriptField(ssg2Inst.Class.FindField("akimboMode")!, ZScriptValue.FromBool(false));
                ssg2.ClearOverlays(10, 11);
                ssg2.FrameState.SetState(player2, ssg2.Definition, "ReadyToFireDualWield");

                var legacyModel = world2.ToWorldModel();
                serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    legacyModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            }
            var reloadedModel = System.Text.Json.JsonSerializer.Deserialize(
                serialized, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

            using var world3 = WorldLayer.CreateWorldGeometry(
                globalData!, WorldAllocator.CreateConfig(), new MockAudioSystem(), archives, new Profiler(),
                map2Def, sk, om2, existingPlayer: null, worldModel: reloadedModel, new DoomRandom(), unitTest: true)!;
            world3.Start(reloadedModel);
            world3.Finalize(false);

            var ssg3 = world3.Player.Inventory.Weapons.GetWeapon("PB_SSG")!;
            var ssg3Inst = world3.ZScriptRuntime!.WrapWeapon(ssg3)!;
            ssg3Inst.GetScriptField(ssg3Inst.Class.FindField("akimboMode")!).AsBool().Should().BeTrue(
                "loading a legacy desynced savegame must reconcile akimboMode from DualWieldingSSG");
            ssg3.Overlays.Should().NotBeNull();
            ssg3.Overlays!.ContainsKey(10).Should().BeTrue("loading a legacy desynced savegame must restore left SSG overlay");
            ssg3.Overlays!.ContainsKey(11).Should().BeTrue("loading a legacy desynced savegame must restore right SSG overlay");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: MENUDEF inverted OptionValues, STAT_STATIC PB_GlobalStats carryover, and PBRandomSpawner tiered weapon/monster spawning")]
    public void ProjectBrutality_TieredProgressionSpawnersMenuOptionsAndGlobalStatsCarryover()
    {
        SinglePlayerWorld? world1 = null;
        SinglePlayerWorld? world2 = null;
        SinglePlayerWorld? world3 = null;
        SinglePlayerWorld? world4 = null;
        GlobalData? globalData = null;
        ArchiveCollection? archives = null;
        try
        {
            var cfg1 = WorldAllocator.CreateConfig();
            cfg1.SetSavedCVarValue("SpawnBalance", "671"); // Tiered Progression
            cfg1.SetSavedCVarValue("levelsToPlay", "4");   // lvtp = 1: T1<=1, T2<=2, T3<=3, T4>3
            cfg1.SetSavedCVarValue("pb_SSGRandomSpawn", "false");
            cfg1.SetSavedCVarValue("pb_shotgun_filter", "0");
            cfg1.SetSavedCVarValue("pb_pistol_filter", "0");
            cfg1.SetSavedCVarValue("pb_chaingun_filter", "0");
            cfg1.SetSavedCVarValue("pb_bfg_filter", "0");
            cfg1.SetSavedCVarValue("pb_imp_filter", "0");
            cfg1.SetSavedCVarValue("pb_imp_override", "Disabled");

            string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
            string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
            if (pbPath == null || doom2Path == null)
                return;

            archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pbPath);

            // 1. Verify MENUDEF built-in OptionValue resolution (OffOn / NoYes are inverted in GZDoom!)
            var menuDef = archives.Definitions.MenuDef;
            menuDef.ResolveOptionValues("OffOn").Should().Equal([("0", "On"), ("1", "Off")]);
            menuDef.ResolveOptionValues("NoYes").Should().Equal([("0", "Yes"), ("1", "No")]);
            menuDef.ResolveOptionValues("OnOff").Should().Equal([("0", "Off"), ("1", "On")]);
            menuDef.ResolveOptionValues("YesNo").Should().Equal([("0", "No"), ("1", "Yes")]);

            menuDef.OptionMenus.Should().ContainKey("WeaponSpawns");
            var asgItem = menuDef.OptionMenus["WeaponSpawns"].Items.First(i =>
                i.Kind == Helion.Resources.Definitions.ZDoom.MenuDefItemKind.FlagOption &&
                i.CommandOrCVar.Equals("pb_shotgun_filter", StringComparison.OrdinalIgnoreCase) &&
                i.FlagBit == 0);
            asgItem.OptionValuesName.Should().Be("OffOn", "PB weapon filters clear bit=0 as On (Enabled) and set bit=1 as Off (Disabled)");

            menuDef.OptionMenus.Should().ContainKey("MonsterSpawns");
            var savageImpItem = menuDef.OptionMenus["MonsterSpawns"].Items.First(i =>
                i.Kind == Helion.Resources.Definitions.ZDoom.MenuDefItemKind.FlagOption &&
                i.CommandOrCVar.Equals("pb_imp_filter", StringComparison.OrdinalIgnoreCase) &&
                i.FlagBit == 1);
            savageImpItem.OptionValuesName.Should().Be("NoYes", "PB monster filters clear bit=0 as Yes (Enabled) and set bit=1 as No (Disabled)");

            // Helper to load a map on the shared GlobalData session
            var sk = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            SinglePlayerWorld LoadMap(string mapName, GlobalData gd, Helion.Util.Configs.IConfig cfg, Player? existingPlayer = null, Helion.Models.WorldModel? wm = null)
            {
                var md = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
                var om = SharedModTestCache.GetOrBuildMap(archives, mapName);
                var w = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), archives, new Profiler(),
                    md, sk, om, existingPlayer, wm, new DoomRandom(42), unitTest: true)!;
                w.Start(wm);
                if (!gd.VisitedMaps.Any(m => m.MapName.Equals(md.MapName, StringComparison.OrdinalIgnoreCase)))
                    gd.VisitedMaps.Add(md);
                w.Finalize(wm != null);
                return w;
            }

            static (int LevelsCompleted, List<string> Progressed) ReadGlobalStats(SinglePlayerWorld w)
            {
                var stats = w.ZScriptRuntime!.Thinkers.Thinkers.FirstOrDefault(t =>
                    !t.IsDestroyed && t.StatNum == ZScriptThinker.StatStatic &&
                    t.Class.Name.Equals("PB_GlobalStats", StringComparison.OrdinalIgnoreCase));
                stats.Should().NotBeNull("PB_GlobalStats STAT_STATIC thinker must exist");
                var cf = stats!.Class.FindField("Counters")!;
                var pf = stats.Class.FindField("ProgressedMaps")!;
                var counters = (ZScriptArray)stats.RefFields[cf.SlotIndex]!;
                var progressed = (ZScriptArray)stats.GetScriptField(pf).RefVal!;
                var maps = new List<string>();
                for (int i = 0; i < progressed.Size; i++)
                    maps.Add(progressed.Items[i].AsString());
                return (counters.Items[0].AsInt(), maps);
            }

            static List<Helion.World.Entities.Entity> SpawnThroughSpawner(SinglePlayerWorld w, string spawnerName, int count = 6)
            {
                var beforeIds = new HashSet<int>();
                for (var e = w.EntityManager.Head; e != null; e = e.Next)
                    beforeIds.Add(e.Id);

                var basePos = w.Player.Position;
                for (int i = 0; i < count; i++)
                {
                    var pos = new Vec3D(basePos.X + (i + 1) * 16.0, basePos.Y, basePos.Z);
                    w.EntityManager.Create(spawnerName, pos);
                }

                // Tick enough for PB_SpawnerBase (tick 1) -> PBRandomSpawner (tick 2) -> Fallback chain (tick 3-5)
                for (int t = 0; t < 8; t++)
                    w.Tick();

                var spawned = new List<Helion.World.Entities.Entity>();
                for (var e = w.EntityManager.Head; e != null; e = e.Next)
                {
                    if (!e.IsDisposed && !beforeIds.Contains(e.Id) &&
                        !e.Definition.IsRandomSpawner &&
                        !e.Definition.Name.Contains("Spawner", StringComparison.OrdinalIgnoreCase))
                    {
                        spawned.Add(e);
                    }
                }
                return spawned;
            }

            // 2. MAP01 (New Game -> Count == 1 <= lvtp(1) -> Tier 1)
            globalData = new GlobalData();
            world1 = LoadMap("MAP01", globalData, cfg1);
            for (int t = 0; t < 10; t++) world1.Tick();

            var (c1, p1) = ReadGlobalStats(world1);
            output.WriteLine($"MAP01: LevelsCompleted={c1}, Progressed=[{string.Join(",", p1)}]");
            c1.Should().Be(1, "NewGame must initialize Counter_LevelsCompleted to 1");

            var t1Shotguns = SpawnThroughSpawner(world1, "PBShotgunSpawner", 4);
            output.WriteLine($"MAP01 PBShotgunSpawner -> [{string.Join(", ", t1Shotguns.Select(e => e.Definition.Name))}]");
            t1Shotguns.Should().NotBeEmpty();
            t1Shotguns.Should().OnlyContain(e => e.Definition.Name.Equals("PB_Shotgun", StringComparison.OrdinalIgnoreCase),
                "Tier 1 shotgun spawner must spawn PB_Shotgun");

            // Exit MAP01 -> transition to MAP02 (Count == 2 <= lvtp*2(2) -> Tier 2)
            world1.ExitLevel(ExitLevelArgs.NextMap());
            globalData.PersistentZScriptState.Should().NotBeNullOrEmpty("Exiting a level must persist STAT_STATIC thinkers in GlobalData");

            world2 = LoadMap("MAP02", globalData, cfg1, existingPlayer: world1.Player);
            world1.Dispose();
            world1 = null;
            for (int t = 0; t < 10; t++) world2.Tick();

            var (c2, p2) = ReadGlobalStats(world2);
            output.WriteLine($"MAP02: LevelsCompleted={c2}, Progressed=[{string.Join(",", p2)}]");
            c2.Should().Be(2, "PB_GlobalStats must carry across MAP01 -> MAP02 transition and increment Counter_LevelsCompleted");
            p2.Should().Contain(m => m.Equals("MAP01", StringComparison.OrdinalIgnoreCase));

            var t2Weapons = SpawnThroughSpawner(world2, "PBShotgunSpawner", 8);
            output.WriteLine($"MAP02 PBShotgunSpawner (enabled) -> [{string.Join(", ", t2Weapons.Select(e => e.Definition.Name))}]");
            t2Weapons.Should().NotBeEmpty();
            t2Weapons.Should().OnlyContain(e =>
                e.Definition.Name.Equals("PB_Autoshotgun", StringComparison.OrdinalIgnoreCase) ||
                e.Definition.Name.Equals("PB_Revolver", StringComparison.OrdinalIgnoreCase),
                "Tier 2 shotgun spawner with filters=0 (Enabled) must spawn Tier 2 weapons");

            int totalMonstersBefore = world2.LevelStats.TotalMonsters;
            var t2Imps = SpawnThroughSpawner(world2, "PBImpSpawner", 4);
            output.WriteLine($"MAP02 PBImpSpawner (enabled) -> [{string.Join(", ", t2Imps.Select(e => $"{e.Definition.Name}(friendly={e.Flags.Friendly()})")) }], TotalMonsters {totalMonstersBefore}->{world2.LevelStats.TotalMonsters}");
            t2Imps.Should().HaveCount(4);
            t2Imps.Should().OnlyContain(e => e.Definition.Name.Equals("PB_InfectedImp", StringComparison.OrdinalIgnoreCase) && !e.Flags.Friendly(),
                "Tier 2 imp spawner with filters=0 (Enabled) must spawn hostile PB_InfectedImp");
            world2.LevelStats.TotalMonsters.Should().BeGreaterThanOrEqualTo(totalMonstersBefore + 4,
                "Monsters spawned by PBRandomSpawner must be counted in LevelStats.TotalMonsters");

            // Disable Tier 2 imps & shotguns via filter bits (bit = 1 means Disabled in PB) -> must fall back to Tier 1!
            world2.ZScriptRuntime!.GetCVar("pb_imp_filter")!.SetInt(1 << 1); // DisablePB_InfectedImp
            world2.ZScriptRuntime!.GetCVar("pb_shotgun_filter")!.SetInt(1 << 0); // DisablePB_Autoshotgun
            world2.ZScriptRuntime!.GetCVar("pb_pistol_filter")!.SetInt(1 << 0);  // DisablePB_Revolver

            var t2FallbackImps = SpawnThroughSpawner(world2, "PBImpSpawner", 4);
            output.WriteLine($"MAP02 PBImpSpawner (T2 disabled) -> [{string.Join(", ", t2FallbackImps.Select(e => e.Definition.Name))}]");
            t2FallbackImps.Should().HaveCount(4);
            t2FallbackImps.Should().NotContain(e => e.Definition.Name.Equals("PB_InfectedImp", StringComparison.OrdinalIgnoreCase),
                "Setting DisablePB_InfectedImp bit must suppress PB_InfectedImp and fall back to Tier 1");

            var t2FallbackShotguns = SpawnThroughSpawner(world2, "PBShotgunSpawner", 4);
            output.WriteLine($"MAP02 PBShotgunSpawner (T2 disabled) -> [{string.Join(", ", t2FallbackShotguns.Select(e => e.Definition.Name))}]");
            t2FallbackShotguns.Should().HaveCount(4);
            t2FallbackShotguns.Should().OnlyContain(e => e.Definition.Name.Equals("PB_Shotgun", StringComparison.OrdinalIgnoreCase),
                "Disabling both Tier 2 shotgun-slot weapons must fall back to Tier 1 PB_Shotgun");

            // Restore filters to Enabled (0) and verify pb_imp_override works when set to a monster class name
            world2.ZScriptRuntime!.GetCVar("pb_imp_filter")!.SetInt(0);
            world2.ZScriptRuntime!.GetCVar("pb_shotgun_filter")!.SetInt(0);
            world2.ZScriptRuntime!.GetCVar("pb_pistol_filter")!.SetInt(0);
            world2.ZScriptRuntime!.GetCVar("pb_imp_override")!.SetString("PB_DarkImpVoid");
            var overriddenImps = SpawnThroughSpawner(world2, "PBImpSpawner", 3);
            overriddenImps.Should().HaveCount(3);
            overriddenImps.Should().OnlyContain(e => e.Definition.Name.Equals("PB_DarkImpVoid", StringComparison.OrdinalIgnoreCase),
                "PBRandomSpawner.SpawnOverride must spawn the configured override class");
            world2.ZScriptRuntime!.GetCVar("pb_imp_override")!.SetString("Disabled");

            // 3. Exit MAP02 -> MAP03 (Count == 3 <= lvtp*3(3) -> Tier 3)
            world2.ExitLevel(ExitLevelArgs.NextMap());
            world3 = LoadMap("MAP03", globalData, cfg1, existingPlayer: world2.Player);
            world2.Dispose();
            world2 = null;
            for (int t = 0; t < 10; t++) world3.Tick();

            var (c3, p3) = ReadGlobalStats(world3);
            output.WriteLine($"MAP03: LevelsCompleted={c3}, Progressed=[{string.Join(",", p3)}]");
            c3.Should().Be(3);

            var t3Imps = SpawnThroughSpawner(world3, "PBImpSpawner", 6);
            output.WriteLine($"MAP03 PBImpSpawner (T3) -> [{string.Join(", ", t3Imps.Select(e => e.Definition.Name))}]");
            t3Imps.Should().HaveCount(6);
            t3Imps.Should().OnlyContain(e => e.Definition.Name.StartsWith("PB_DarkImp", StringComparison.OrdinalIgnoreCase),
                "Tier 3 imp spawner must spawn Dark Imps");

            var t3Weapons = SpawnThroughSpawner(world3, "PBShotgunSpawner", 8);
            output.WriteLine($"MAP03 PBShotgunSpawner (T3) -> [{string.Join(", ", t3Weapons.Select(e => e.Definition.Name))}]");
            t3Weapons.Should().NotBeEmpty();
            t3Weapons.Should().OnlyContain(e =>
                e.Definition.Name.Equals("PB_SGMagazine", StringComparison.OrdinalIgnoreCase) ||
                e.Definition.Name.Equals("PB_SMG", StringComparison.OrdinalIgnoreCase),
                "Tier 3 shotgun spawner must spawn Tier 3 weapons (PB_SGMagazine / PB_SMG)");

            // 4. Exit MAP03 -> MAP04 (Count == 4 > lvtp*3(3) -> Tier 4)
            world3.ExitLevel(ExitLevelArgs.NextMap());
            world4 = LoadMap("MAP04", globalData, cfg1, existingPlayer: world3.Player);
            world3.Dispose();
            world3 = null;
            for (int t = 0; t < 10; t++) world4.Tick();

            var (c4, p4) = ReadGlobalStats(world4);
            output.WriteLine($"MAP04: LevelsCompleted={c4}, Progressed=[{string.Join(",", p4)}]");
            c4.Should().Be(4);

            var t4Weapons = SpawnThroughSpawner(world4, "PBShotgunSpawner", 8);
            output.WriteLine($"MAP04 PBShotgunSpawner (T4) -> [{string.Join(", ", t4Weapons.Select(e => e.Definition.Name))}]");
            t4Weapons.Should().NotBeEmpty();
            t4Weapons.Should().OnlyContain(e =>
                e.Definition.Name.Equals("PB_AutoshotgunUpgrade", StringComparison.OrdinalIgnoreCase) ||
                e.Definition.Name.Equals("PB_Deagle", StringComparison.OrdinalIgnoreCase),
                "Tier 4 shotgun spawner must spawn Tier 4 weapons (PB_AutoshotgunUpgrade / PB_Deagle)");

            // 5. Legacy savegame recovery: simulate savegame7.hsg (VisitedMaps = MAP01..MAP04, PB_GlobalStats reset to 0/empty)
            var stats4 = world4.ZScriptRuntime!.Thinkers.Thinkers.First(t =>
                !t.IsDestroyed && t.StatNum == ZScriptThinker.StatStatic &&
                t.Class.Name.Equals("PB_GlobalStats", StringComparison.OrdinalIgnoreCase));
            ((ZScriptArray)stats4.RefFields[stats4.Class.FindField("Counters")!.SlotIndex]!).Items[0] = ZScriptValue.FromInt(0);
            ((ZScriptArray)stats4.GetScriptField(stats4.Class.FindField("ProgressedMaps")!).RefVal!).Clear();

            var legacyModel = world4.ToWorldModel();
            byte[] legacyJson = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                legacyModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            var reloadedModel = System.Text.Json.JsonSerializer.Deserialize(
                legacyJson, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

            world4.Dispose();
            world4 = null;

            using var gdReload = new GlobalData();
            using var worldReload = LoadMap("MAP04", gdReload, cfg1, wm: reloadedModel);
            var (cReload, pReload) = ReadGlobalStats(worldReload);
            output.WriteLine($"Legacy save reload MAP04: LevelsCompleted={cReload}, Progressed=[{string.Join(",", pReload)}]");
            cReload.Should().Be(4, "loading a legacy savegame with VisitedMaps=MAP01..MAP04 must recover Counter_LevelsCompleted=4");
            pReload.Should().HaveCount(3, "ProgressedMaps must recover the 3 prior completed maps (MAP01..MAP03)");
        }
        finally
        {
            world1?.Dispose();
            world2?.Dispose();
            world3?.Dispose();
            world4?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality PB_Nailgun primary/hold/alt fire, overheat/cooling, hot bouncing nails, ripping damage, and Javelin mode switch all work")]
    public void ProjectBrutality_NailgunPrimaryAltOverheatJavelinAndProjectilesWork()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            var player = w.Player;
            var rt = w.ZScriptRuntime!;
            var composer = w.EntityManager.DefinitionComposer;

            // Equip PB_Nailgun with full ammo and skip intro/respect animations
            player.GiveItem(composer.GetByName("IntroductionSequence")!, null);
            player.GiveItem(composer.GetByName("RespectNailgun")!, null);
            player.GiveItem(composer.GetByName("PB_Nailgun")!, null);
            var nailAmmoDef = composer.GetByName("PB_NailgunAmmo")!;
            var highCalDef = composer.GetByName("PB_HighCalMag")!;
            player.Inventory.SetAmount(nailAmmoDef, 120);
            player.Inventory.SetAmount(highCalDef, 400);

            var nailgun = player.Inventory.Weapons.GetWeapon("PB_Nailgun");
            nailgun.Should().NotBeNull();
            player.ChangeWeapon(nailgun!);

            // Clear monsters in start room and aim down the open MAP01 starting corridor (+Y)
            for (var n = w.EntityManager.Head; n != null; n = n.Next)
            {
                if (!n.IsDisposed && n.Flags.IsMonster() && !n.IsPlayer)
                    n.Kill(null);
            }
            double aimRad = player.AngleRadians;
            var fwdDir = new Vec3D(Math.Cos(aimRad), Math.Sin(aimRad), 0);
            player.PitchRadians = 0.0;

            void TickWithCommand(TickCommands cmd, int tics)
            {
                for (int i = 0; i < tics; i++)
                {
                    player.TickCommand.Clear();
                    if (cmd != TickCommands.None)
                        player.TickCommand.Add(cmd);
                    w.Tick();
                }
                player.TickCommand.Clear();
            }

            int GetOverheat()
            {
                var wepObj = rt.WrapWeapon(player.Weapon!)!;
                var f = wepObj.Class.FindField("overheat")!;
                return wepObj.GetScriptField(f).AsInt();
            }

            void SetOverheat(int value)
            {
                var wepObj = rt.WrapWeapon(player.Weapon!)!;
                var f = wepObj.Class.FindField("overheat")!;
                wepObj.SetScriptField(f, ZScriptValue.FromInt(value));
            }

            // Verify PB Unicode directory fonts load Latin-1 Supplement glyphs like ° (U+00B0 for "0°C" overheat HUD) and ² (U+00B2 for "O²:")
            var pbFont = archives!.GetFont("PBFONT");
            pbFont.Should().NotBeNull();
            pbFont!.TryGet('\u00B0', out var degGlyph).Should().BeTrue("PBFONT must load 00B0.png ('°') so nailgun heat renders as 0°C instead of 0?C");
            degGlyph.Area.Width.Should().BeGreaterThan(0);
            var pbBoldFont = archives.GetFont("PBBOLD");
            pbBoldFont.Should().NotBeNull();
            pbBoldFont!.TryGet('\u00B2', out var sup2Glyph).Should().BeTrue("PBBOLD must load 00B2.png ('²') so underwater air renders as O²:");
            sup2Glyph.Area.Width.Should().BeGreaterThan(0);

            // Raise nailgun to Ready3
            TickWithCommand(TickCommands.None, 80);
            player.Weapon!.Definition.Name.Should().BeEquivalentTo("PB_Nailgun");
            player.Weapon.ReadyState.Should().BeTrue("PB_Nailgun should reach Ready3 cleanly");

            // === 1. Primary Fire: PB_MGNail must rip & damage multiple monsters in line AND increase overheat ===
            var imp1 = w.EntityManager.Create("PB_Imp", player.Position + fwdDir * 112.0)!;
            var imp2 = w.EntityManager.Create("PB_Imp", player.Position + fwdDir * 192.0)!;
            imp1.Health = 200;
            imp2.Health = 200;
            int ammoBeforePrimary = player.Inventory.Amount("PB_NailgunAmmo");

            TickWithCommand(TickCommands.Attack, 12);
            TickWithCommand(TickCommands.None, 15);

            int ammoAfterPrimary = player.Inventory.Amount("PB_NailgunAmmo");
            int overheatAfterPrimary = GetOverheat();
            output.WriteLine($"Primary fire: ammo {ammoBeforePrimary}->{ammoAfterPrimary}, overheat={overheatAfterPrimary}, imp1HP={imp1.Health}, imp2HP={imp2.Health}");
            ammoAfterPrimary.Should().BeLessThan(ammoBeforePrimary, "Primary fire must consume PB_NailgunAmmo");
            overheatAfterPrimary.Should().BeGreaterThan(0, "Primary fire must accumulate overheat");
            imp1.Health.Should().BeLessThan(200, "PB_MGNail (PB_ProjectileAlt) must deal real damage via SpecialMissileHit");
            imp2.Health.Should().BeLessThan(200, "PB_MGNail (+RIPPER) must rip through the first enemy and damage the second");

            imp1.Dispose();
            imp2.Dispose();

            // === 1b. Ripper stop on boss (+NOBOSSRIP -> SpecialMissileHit returns 0 -> ExplodeMissile sets Tracer & enters XDeath) ===
            var boss = w.EntityManager.Create("PB_Cyberdemon", player.Position + fwdDir * 140.0)!;
            int bossStartHp = boss.Health;
            var bossNail = w.FireProjectile(player, aimRad, 0.0, 2048.0, false, composer.GetByName("PB_MGNail")!, out _)!;
            for (int t = 0; t < 10 && !bossNail.IsDisposed; t++)
                w.Tick();
            output.WriteLine($"Boss hit: bossHP {bossStartHp}->{boss.Health}, nailMissile={bossNail.Flags.Missile()}, nailTracer={bossNail.Tracer()?.Definition.Name}");
            boss.Health.Should().BeLessThan(bossStartHp, "PB_MGNail must damage boss before stopping");
            bossNail.Flags.Missile().Should().BeFalse("PB_MGNail must stop ripping and explode on +BOSS when SpecialMissileHit returns 0");
            bossNail.Tracer().Should().BeSameAs(boss, "ExplodeMissile must set Tracer on +HITTRACER missiles");
            boss.Dispose();
            bossNail.Dispose();

            // === 2. Overheat >= 600 -> HeatOverlayIdle glows, PB_MGNailHot spawns, bounces off wall & floor, then cools ===
            TickWithCommand(TickCommands.None, 25);
            SetOverheat(700);
            TickWithCommand(TickCommands.None, 3);
            player.Weapon.Overlays.Should().NotBeNull();
            player.Weapon.Overlays!.ContainsKey(999).Should().BeTrue("HeatOverlayIdle overlay (layer 999) should be active");
            player.Weapon.Overlays.ContainsKey(3).Should().BeTrue("Cooling overlay (layer 3) should be active");

            // Fire while overheated -> must spawn PB_MGNailHot
            bool sawHotNail = false;
            for (int t = 0; t < 10; t++)
            {
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
                for (var n = w.EntityManager.Head; n != null; n = n.Next)
                {
                    if (!n.IsDisposed && n.Definition.Name.Equals("PB_MGNailHot", StringComparison.OrdinalIgnoreCase))
                        sawHotNail = true;
                }
            }
            player.TickCommand.Clear();
            sawHotNail.Should().BeTrue("Firing with overheat >= 600 must fire PB_MGNailHot");

            // Floor bounce test for PB_MGNailHot (+BOUNCEONFLOORS, BounceCount 2, +USEBOUNCESTATE)
            var floorHotNail = w.FireProjectile(player, aimRad, -0.6, 2048.0, false, composer.GetByName("PB_MGNailHot")!, out _)!;
            bool bouncedUpFromFloor = false;
            for (int t = 0; t < 30 && !floorHotNail.IsDisposed; t++)
            {
                w.Tick();
                if (floorHotNail.Flags.Missile() && floorHotNail.Velocity.Z > 0.5)
                    bouncedUpFromFloor = true;
            }
            output.WriteLine($"Floor hot nail: bouncedUp={bouncedUpFromFloor}, vel=({floorHotNail.Velocity.X:F1},{floorHotNail.Velocity.Y:F1},{floorHotNail.Velocity.Z:F1}), missile={floorHotNail.Flags.Missile()}");
            bouncedUpFromFloor.Should().BeTrue("PB_MGNailHot must bounce upward off the floor via BouncePlane");

            // Wall bounce test for PB_MGNailHot (+BOUNCEONWALLS, BounceCount 2, +USEBOUNCESTATE)
            var wallHotNail = w.FireProjectile(player, 0.0, 0.0, 2048.0, false, composer.GetByName("PB_MGNailHot")!, out _)!;
            Vec2D initWallVel = wallHotNail.Velocity.XY;
            bool bouncedOffWall = false;
            for (int t = 0; t < 20 && !wallHotNail.IsDisposed; t++)
            {
                w.Tick();
                if (t < 6)
                    output.WriteLine($"  WallHotNail t={t}: pos=({wallHotNail.Position.X:F1},{wallHotNail.Position.Y:F1},{wallHotNail.Position.Z:F1}) vel=({wallHotNail.Velocity.X:F1},{wallHotNail.Velocity.Y:F1},{wallHotNail.Velocity.Z:F1}) missile={wallHotNail.Flags.Missile()} sprite={wallHotNail.FrameState.Frame.Sprite}");
                if (wallHotNail.Flags.Missile())
                {
                    Vec2D curVel = wallHotNail.Velocity.XY;
                    if (curVel.Length() > 1.0 && (curVel.X * initWallVel.X + curVel.Y * initWallVel.Y) / (curVel.Length() * initWallVel.Length()) < 0.85)
                        bouncedOffWall = true;
                }
            }
            output.WriteLine($"Wall hot nail: bouncedOffWall={bouncedOffWall}, initVel=({initWallVel.X:F1},{initWallVel.Y:F1}), curVel=({wallHotNail.Velocity.X:F1},{wallHotNail.Velocity.Y:F1}), missile={wallHotNail.Flags.Missile()}");
            bouncedOffWall.Should().BeTrue("PB_MGNailHot must reflect velocity off walls via BounceWall");

            // Wait for Cooling overlay to reduce overheat
            TickWithCommand(TickCommands.None, 30);
            int overheatBeforeCool = GetOverheat();
            TickWithCommand(TickCommands.None, 40);
            int overheatAfterCool = GetOverheat();
            output.WriteLine($"Cooling: overheat {overheatBeforeCool}->{overheatAfterCool}");
            overheatAfterCool.Should().BeLessThan(overheatBeforeCool, "Cooling overlay must reduce overheat while idle in Ready3");

            // === 3. Alt-Fire: 21-nail shotgun fan blast, 20 ammo consumed, +300 overheat, damages target ===
            player.Inventory.SetAmount(nailAmmoDef, 120);
            SetOverheat(0);
            var altTarget = w.EntityManager.Create("PB_Baron", player.Position + fwdDir * 128.0)
                ?? w.EntityManager.Create("BaronOfHell", player.Position + fwdDir * 128.0)!;
            altTarget.Health = 1000;
            int spawnedAltNails = 0;
            var seenAltIds = new HashSet<int>();
            for (int t = 0; t < 80; t++)
            {
                player.TickCommand.Clear();
                if (t < 3)
                    player.TickCommand.Add(TickCommands.AltAttack);
                w.Tick();
                for (var n = w.EntityManager.Head; n != null; n = n.Next)
                {
                    if (!n.IsDisposed && n.Definition.Name.Equals("PB_MGNail", StringComparison.OrdinalIgnoreCase) && seenAltIds.Add(n.Id))
                        spawnedAltNails++;
                }
            }
            player.TickCommand.Clear();
            int ammoAfterAlt = player.Inventory.Amount("PB_NailgunAmmo");
            output.WriteLine($"Alt-fire: spawnedNails={spawnedAltNails}, ammo=120->{ammoAfterAlt}, targetHP=1000->{altTarget.Health}, ready={player.Weapon.ReadyState}");
            spawnedAltNails.Should().BeGreaterThanOrEqualTo(15, "PB_NailgunAltFire must spawn the 21-nail horizontal fan");
            ammoAfterAlt.Should().Be(100, "Alt-fire must consume 20 PB_NailgunAmmo");
            altTarget.Health.Should().BeLessThan(900, "Alt-fire nail blast must deal substantial damage");
            player.Weapon.ReadyState.Should().BeTrue("Nailgun must return cleanly to Ready3 after AltFire");
            altTarget.Dispose();

            // === 4. Mode Switch to Javelin Mode: SetAmmoCapacity(6), Javelin Fire & AltFire, ReloadJavelin, Switch Back (120) ===
            player.Inventory.SetAmount(nailAmmoDef, 120);
            player.Inventory.SetAmount(highCalDef, 400);
            player.GiveItem(composer.GetByName("GoWeaponSpecialAbility")!, null);
            TickWithCommand(TickCommands.None, 160);

            int javelinFlag = player.Inventory.Amount("JavelinMode");
            int javelinCap = player.GetAmmoCapacity(nailAmmoDef);
            int javelinAmmo = player.Inventory.Amount("PB_NailgunAmmo");
            output.WriteLine($"Javelin mode: JavelinMode={javelinFlag}, cap={javelinCap}, ammo={javelinAmmo}, ready={player.Weapon.ReadyState}");
            javelinFlag.Should().Be(1, "GoWeaponSpecialAbility must switch PB_Nailgun into JavelinMode");
            javelinCap.Should().Be(6, "SwitchToJavelin must call SetAmmoCapacity(\"PB_NailgunAmmo\", 6)");
            javelinAmmo.Should().Be(6, "120 nails must convert into 6 javelins");
            player.Weapon.ReadyState.Should().BeTrue("Nailgun must return to Ready3 after SwitchToJavelin");

            // Fire Javelin Primary (PB_JavelinProjectile -> 360+ damage)
            player.AngleRadians = aimRad;
            player.PitchRadians = 0.0;
            var javTarget = w.EntityManager.Create("PB_Baron", player.Position + fwdDir * 128.0)!;
            javTarget.Health = 1200;
            Helion.World.Entities.Entity? spawnedJav = null;
            for (int t = 0; t < 68; t++)
            {
                player.TickCommand.Clear();
                if (t < 3)
                    player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
                if (spawnedJav == null)
                {
                    for (var n = w.EntityManager.Head; n != null; n = n.Next)
                    {
                        if (!n.IsDisposed && n.Definition.Name.Equals("PB_JavelinProjectile", StringComparison.OrdinalIgnoreCase))
                        {
                            spawnedJav = n;
                            var jObj = rt.GetOrWrapEntity(n);
                            var tdField = jObj.Class.FindField("truedamage");
                            double td = tdField != null ? jObj.GetScriptField(tdField).AsDouble() : -1.0;
                            output.WriteLine($"  Spawned PB_JavelinProjectile: truedamage={td}, pos=({n.Position.X:F1},{n.Position.Y:F1},{n.Position.Z:F1}), target={javTarget.Definition.Name} hp={javTarget.Health}");
                            break;
                        }
                    }
                }
            }
            player.TickCommand.Clear();
            int ammoAfterJavFire = player.Inventory.Amount("PB_NailgunAmmo");
            output.WriteLine($"Javelin primary: ammo 6->{ammoAfterJavFire}, targetHP 1200->{javTarget.Health}, ready={player.Weapon.ReadyState}");
            ammoAfterJavFire.Should().Be(5, "Javelin primary fire must consume 1 javelin");
            javTarget.Health.Should().BeLessThanOrEqualTo(960, "PB_JavelinProjectile (BaseDamage 360, >= 0.7x limb mult = 252) must deal heavy damage");
            player.Weapon.ReadyState.Should().BeTrue("Nailgun must return to Ready3 after FireJavelin");

            // Fire Javelin Alt-Fire (PB_JavelinProjectile_Hot -> 420+ damage)
            player.AngleRadians = aimRad;
            player.PitchRadians = 0.0;
            javTarget.UnlinkFromWorld();
            javTarget.Position = player.Position + fwdDir * 128.0;
            javTarget.Velocity = Vec3D.Zero;
            javTarget.FrozenTics = 60;
            w.Link(javTarget);
            int hpBeforeHotJav = javTarget.Health;
            TickWithCommand(TickCommands.AltAttack, 3);
            TickWithCommand(TickCommands.None, 90);
            int ammoAfterJavAlt = player.Inventory.Amount("PB_NailgunAmmo");
            output.WriteLine($"Javelin altfire: ammo 5->{ammoAfterJavAlt}, targetHP {hpBeforeHotJav}->{javTarget.Health}, ready={player.Weapon.ReadyState}");
            ammoAfterJavAlt.Should().Be(4, "Javelin altfire must consume 1 javelin");
            javTarget.Health.Should().BeLessThanOrEqualTo(hpBeforeHotJav - 280, "PB_JavelinProjectile_Hot (BaseDamage 420, >= 0.7x limb mult = 294) must deal heavy damage");
            player.Weapon.ReadyState.Should().BeTrue("Nailgun must return to Ready3 after AltFireJavelin");
            javTarget.Dispose();

            // ReloadJavelin: refill 4 -> 6 javelins (BT_RELOAD = 0x40)
            player.ScriptUserButtons |= 0x40;
            player.PendingScriptUserButtons |= 0x40;
            TickWithCommand(TickCommands.None, 3);
            player.ScriptUserButtons &= ~0x40;
            player.PendingScriptUserButtons &= ~0x40;
            TickWithCommand(TickCommands.None, 160);
            int ammoAfterJavReload = player.Inventory.Amount("PB_NailgunAmmo");
            output.WriteLine($"ReloadJavelin: ammo 4->{ammoAfterJavReload}, ready={player.Weapon.ReadyState}");
            ammoAfterJavReload.Should().Be(6, "ReloadJavelin must refill javelin magazine back to 6");
            player.Weapon.ReadyState.Should().BeTrue("Nailgun must return to Ready3 after ReloadJavelin");

            // Verify Reload does NOT trigger when full (6/6) thanks to GetAmmoCapacity returning 6
            player.ScriptUserButtons |= 0x40;
            player.PendingScriptUserButtons |= 0x40;
            TickWithCommand(TickCommands.None, 3);
            player.ScriptUserButtons &= ~0x40;
            player.PendingScriptUserButtons &= ~0x40;
            TickWithCommand(TickCommands.None, 5);
            player.Weapon.ReadyState.Should().BeTrue("Full Javelin magazine (6/6) must stay ready and not reload when BT_RELOAD is pressed");

            // Switch back to Nail Mode: SetAmmoCapacity(120)
            player.GiveItem(composer.GetByName("GoWeaponSpecialAbility")!, null);
            TickWithCommand(TickCommands.None, 180);
            int nailFlag = player.Inventory.Amount("JavelinMode");
            int nailCap = player.GetAmmoCapacity(nailAmmoDef);
            int nailAmmoRestored = player.Inventory.Amount("PB_NailgunAmmo");
            output.WriteLine($"Back to Nail mode: JavelinMode={nailFlag}, cap={nailCap}, ammo={nailAmmoRestored}, ready={player.Weapon.ReadyState}");
            nailFlag.Should().Be(0, "SwitchToNailgun must clear JavelinMode");
            nailCap.Should().Be(120, "SwitchToNailgun must restore PB_NailgunAmmo capacity to 120");
            nailAmmoRestored.Should().Be(120, "6 javelins must convert back to 120 nails");
            player.Weapon.ReadyState.Should().BeTrue("Nailgun must return to Ready3 after SwitchToNailgun");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: PB_Railgun scope aligns WeaponOffset.X=0 with screen center, hides HUD crosshair via A_SetCrosshair(-1), and restores crosshair on ZoomOut")]
    public void ProjectBrutality_RailgunScopeCenterAlignsWithCrosshairAndHidesHudCrosshair()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            var player = w.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = w.EntityManager.DefinitionComposer;

            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Railgun")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Cell")!, null, amount: 200, pickupFlash: false);
            player.GiveItem(composer.GetByName("RailgunAmmo")!, null, amount: 60, pickupFlash: false);

            var railgun = player.Inventory.Weapons.GetWeapon("PB_Railgun");
            railgun.Should().NotBeNull();
            player.Weapon = railgun;
            player.AnimationWeapon = railgun;
            player.PendingWeapon = null;
            railgun!.FrameState.SetState(player, railgun.Definition, "Ready3", warn: false);

            for (int t = 0; t < 15; t++)
            {
                player.Health = 500;
                w.Tick();
            }

            railgun.ReadyState.Should().BeTrue();
            player.WeaponOffset.X.Should().Be(0.0, "ZDoom A_WeaponReady must center WeaponOffset.X at 0 instead of vanilla Doom's 1");
            player.WeaponOffset.Y.Should().Be(Constants.WeaponTop);

            // Hold AltFire to enter and hold Railgun scope (pb_toggle_aim_hold defaults to true -> ZoomIn -> ReadyToFire_Scoped, R028F0).
            for (int t = 0; t < 20; t++)
            {
                player.Health = 500;
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.AltAttack);
                w.Tick();
            }

            player.Inventory.Amount("Zoomed").Should().Be(1, "holding AltFire on PB_Railgun must enter and stay in Zoomed scope mode");
            player.ScriptZoomFactor.Should().BeApproximately(4.0, 0.01);
            player.ScriptCrosshair.Should().Be(-1, "RAILGUN ZoomIn calls A_SetCrosshair(-1) to hide the HUD crosshair while scoped");
            player.WeaponNoBob.Should().BeTrue("ReadyToFire_Scoped passes WRF_NOBOB");
            player.WeaponOffset.X.Should().Be(0.0, "ReadyToFire_Scoped must keep WeaponOffset.X at 0 so the scope reticle does not shift right");
            player.WeaponOffset.Y.Should().Be(Constants.WeaponTop);
            railgun.FrameState.Frame.Sprite.Should().BeEquivalentTo("R028");
            railgun.FrameState.Frame.Frame.Should().Be('F' - 'A');

            // Verify PlayerModel serialization preserves ScriptCrosshair = -1.
            var savedPlayer = player.ToPlayerModel(Helion.Models.PlayerModel.Create());
            savedPlayer.ScriptCrosshair.Should().Be(-1);

            // Verify actual HUD weapon quad math for R028F0 (500x250, grAb=(89,57), reticle center pixel=(249,125))
            // and R038Q0 (500x250, grAb=(90,57), reticle center pixel=(250,125)) across windowed and HD viewports.
            foreach (var (vw, vh) in new[] { (862, 622), (1280, 720), (1920, 1080) })
            {
                var box = WorldLayer.ComputeWeaponHudBox((vw, vh),
                    -89 + player.WeaponOffset.X,
                    -57 + player.WeaponOffset.Y,
                    500, 250);
                double centerPixelMinX = box.Min.X + (249.0 / 500.0) * (box.Max.X - box.Min.X);
                double centerPixelMaxX = box.Min.X + (250.0 / 500.0) * (box.Max.X - box.Min.X);
                double centerPixelMinY = box.Min.Y + (125.0 / 250.0) * (box.Max.Y - box.Min.Y);
                double centerPixelMaxY = box.Min.Y + (126.0 / 250.0) * (box.Max.Y - box.Min.Y);
                double aimX = vw / 2.0;
                double aimY = vh / 2.0;

                // Exact aim center (W/2, H/2) must fall directly on the reticle's central pixel (249, 125).
                aimX.Should().BeInRange(centerPixelMinX - 0.5, centerPixelMaxX + 0.5,
                    $"viewport {vw}x{vh}: aim center X ({aimX}) must land on R028F0 central pixel [{centerPixelMinX:F2}, {centerPixelMaxX:F2}]");
                aimY.Should().BeInRange(centerPixelMinY - 0.5, centerPixelMaxY + 0.5,
                    $"viewport {vw}x{vh}: aim center Y ({aimY}) must land on R028F0 central pixel [{centerPixelMinY:F2}, {centerPixelMaxY:F2}]");

                // Symmetric grAb=(90,57) frame R038Q0 must place texel 250 dead-center on W/2 within <= 0.5px.
                var fireBox = WorldLayer.ComputeWeaponHudBox((vw, vh), -90, -57 + Constants.WeaponTop, 500, 250);
                double fireMidX = fireBox.Min.X + 0.5 * (fireBox.Max.X - fireBox.Min.X);
                Math.Abs(fireMidX - aimX).Should().BeLessThanOrEqualTo(0.5,
                    $"viewport {vw}x{vh}: symmetric scope frame R038Q0 center ({fireMidX:F2}) must match W/2 ({aimX:F2})");
            }

            // Release AltFire -> ZoomOut must restore ScriptCrosshair (>= 0) and ScriptZoomFactor (1.0).
            player.TickCommand.Clear();
            for (int t = 0; t < 20; t++)
            {
                player.Health = 500;
                w.Tick();
            }

            player.Inventory.Amount("Zoomed").Should().Be(0, "releasing AltFire in hold-to-aim mode must exit Railgun scope");
            player.ScriptZoomFactor.Should().BeApproximately(1.0, 0.01);
            player.ScriptCrosshair.Should().BeGreaterThanOrEqualTo(0, "ZoomOut calls PB_HandleCrosshair(77) to restore crosshair visibility");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: PB_Autoshotgun ammo consumption and reload stop at barrel capacity (12) with PB_Backpack")]
    public void ProjectBrutality_AutoshotgunReloadCapsAtBarrelCapacityWithBackpack()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            var rt = w.ZScriptRuntime!;
            var player = w.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = w.EntityManager.DefinitionComposer;

            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Backpack")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Autoshotgun")!, null, amount: 1, pickupFlash: false);
            var shellDef = composer.GetByName("PB_Shell")!;
            var asgAmmoDef = composer.GetByName("AutoShotgunAmmo")!;
            var leftAsgAmmoDef = composer.GetByName("LeftASGAmmo")!;

            // 1. Backpack must raise PB_Shell capacity to 100 (BackpackMaxAmount=100), but MUST NOT double
            // magazine ammo capacities that omit Ammo.BackpackMaxAmount (AutoShotgunAmmo / LeftASGAmmo stay 12).
            player.GetAmmoCapacity(shellDef).Should().Be(100);
            player.GetAmmoCapacity(asgAmmoDef).Should().Be(12);
            player.GetAmmoCapacity(leftAsgAmmoDef).Should().Be(12);

            player.Inventory.SetAmount(shellDef, 80);
            player.Inventory.SetAmount(asgAmmoDef, 12);

            var asg = player.Inventory.Weapons.GetWeapon("PB_Autoshotgun")!;
            player.Weapon = asg;
            player.AnimationWeapon = asg;
            player.PendingWeapon = null;
            asg.FrameState.SetState(player, asg.Definition, "Ready3", warn: false);

            var asgObj = rt.WrapWeapon(asg)!;
            var chField = asgObj.Class.FindField("chamberEmpty")!;
            var meField = asgObj.Class.FindField("magEmpty")!;
            var ammoType1Field = asgObj.Class.FindField("AmmoType1")!;
            var ammoType2Field = asgObj.Class.FindField("AmmoType2")!;
            var ammoTypeLeftField = asgObj.Class.FindField("AmmoTypeLeft")!;

            // 2. Pure-DECORATE ammo classes referenced by Weapon.AmmoType1/2 and PB_WeaponBase.AmmoTypeLeft must resolve.
            var ammo1Cls = ammoType1Field.NativeGetter!(rt.Vm, asgObj).RefVal as ZScriptClass;
            var ammo2Cls = ammoType2Field.NativeGetter!(rt.Vm, asgObj).RefVal as ZScriptClass;
            var ammoLeftCls = asgObj.GetScriptField(ammoTypeLeftField).RefVal as ZScriptClass;
            ammo1Cls.Should().NotBeNull();
            ammo1Cls!.Name.Should().BeEquivalentTo("PB_Shell");
            ammo1Cls.IsDescendantOf("Ammo").Should().BeTrue();
            ammo2Cls.Should().NotBeNull();
            ammo2Cls!.Name.Should().BeEquivalentTo("AutoShotgunAmmo");
            ammo2Cls.IsDescendantOf("Ammo").Should().BeTrue();
            ammoLeftCls.Should().NotBeNull();
            ammoLeftCls!.Name.Should().BeEquivalentTo("LeftASGAmmo");
            ammoLeftCls.IsDescendantOf("Ammo").Should().BeTrue();

            asgObj.SetScriptField(chField, ZScriptValue.FromBool(false));
            asgObj.SetScriptField(meField, ZScriptValue.FromBool(false));
            for (int t = 0; t < 5; t++) { player.Health = 500; w.Tick(); }

            void WaitReady(int maxTicks = 250)
            {
                for (int t = 0; t < maxTicks; t++)
                {
                    player.Health = 500;
                    w.Tick();
                    if (t > 2 && asg.ReadyState && asg.ReadyToFire)
                        break;
                }
            }

            void PressReloadAndWait()
            {
                player.ScriptUserButtons |= 0x40;
                player.PendingScriptUserButtons |= 0x40;
                for (int t = 0; t < 5; t++)
                {
                    player.Health = 500;
                    if (t == 2) { player.ScriptUserButtons &= ~0x40; player.PendingScriptUserButtons &= ~0x40; }
                    w.Tick();
                }
                WaitReady(350);
            }

            // 3. Fire (1 shell) and AltFire (2 shells) must actually deduct AutoShotgunAmmo via PB_TakeAmmo.
            player.TickCommand.Clear();
            player.TickCommand.Add(TickCommands.Attack);
            w.Tick();
            player.TickCommand.Clear();
            WaitReady(60);
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(11, "primary fire must deduct 1 shell from AutoShotgunAmmo");
            asgObj.GetScriptField(chField).AsBool().Should().BeFalse();
            asgObj.GetScriptField(meField).AsBool().Should().BeFalse();

            player.TickCommand.Clear();
            player.TickCommand.Add(TickCommands.AltAttack);
            w.Tick();
            player.TickCommand.Clear();
            WaitReady(60);
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(9, "alt-fire flak burst must deduct 2 shells from AutoShotgunAmmo");
            asgObj.GetScriptField(chField).AsBool().Should().BeFalse();
            asgObj.GetScriptField(meField).AsBool().Should().BeFalse();

            // 4. Partial reload (9/12 with 80 reserve PB_Shell) must stop at exactly 12/12 and consume only 3 PB_Shell.
            PressReloadAndWait();
            asg.ReadyState.Should().BeTrue();
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(12, "partial reload must stop at barrel capacity 12");
            player.Inventory.Amount("PB_Shell").Should().Be(77, "partial reload of 3 shells must only consume 3 PB_Shell");

            // Pressing Reload when already full (12/12) must not reload or consume any shells.
            PressReloadAndWait();
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(12);
            player.Inventory.Amount("PB_Shell").Should().Be(77);

            // 5. Empty reload (fire down to 0/12, then reload) must refill cleanly to 12/12 and consume exactly 12 PB_Shell.
            for (int shot = 0; shot < 12; shot++)
            {
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
                player.TickCommand.Clear();
                WaitReady(60);
            }
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(0, "12 primary shots must empty AutoShotgunAmmo");
            asgObj.GetScriptField(chField).AsBool().Should().BeTrue();
            asgObj.GetScriptField(meField).AsBool().Should().BeTrue();

            PressReloadAndWait();
            asg.ReadyState.Should().BeTrue();
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(12, "empty reload must stop at barrel capacity 12 without looping past 12");
            player.Inventory.Amount("PB_Shell").Should().Be(65, "empty reload of 12 shells must consume exactly 12 PB_Shell (77 -> 65)");
            asgObj.GetScriptField(chField).AsBool().Should().BeFalse();
            asgObj.GetScriptField(meField).AsBool().Should().BeFalse();

            // 6. Picking up PB_AutoshotgunUpgrade explicitly calls SetAmmoCapacity(..., 24) and must raise capacity to 24.
            var upgradeDef = composer.GetByName("PB_AutoshotgunUpgrade")!;
            w.ExecuteCustomInventoryPickup(player, upgradeDef).Should().BeTrue();
            player.Inventory.Amount("AutoshotgunDrumMag").Should().Be(1);
            player.GetAmmoCapacity(asgAmmoDef).Should().Be(24);
            player.GetAmmoCapacity(leftAsgAmmoDef).Should().Be(24);
            player.Inventory.Amount("AutoShotgunAmmo").Should().Be(24);
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: PB_SufferingElemental WARPF_MOVEPTR orbits PB_Phantasms around itself instead of moving in circles through walls")]
    public void ProjectBrutality_SufferingElementalOrbitsPhantasmsWithWarpMovePtr()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            var rt = w.ZScriptRuntime!;
            var player = w.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = w.EntityManager.DefinitionComposer;

            // Spawn PB_SufferingElemental in an open area with no target so it does not A_Chase.
            var elemPos = player.Position + new Vec3D(256, 0, 32);
            var elem = w.EntityManager.Create("PB_SufferingElemental", elemPos, skipReplacement: true)!;
            elem.Should().NotBeNull();
            elem.SetTarget(null);
            elem.FrameState.SetState(elem, elem.Definition, "Spawn", warn: false);

            var elemObj = rt.GetOrWrapEntity(elem);
            var deployMethod = elemObj.Class.FindMethod("PB_DeploySouls")!;
            rt.Vm.InvokeMethod(deployMethod, elemObj, [ZScriptValue.FromInt(3), ZScriptValue.FromInt(6), ZScriptValue.FromString(string.Empty)]);

            var lostSoulsArr = (ZScriptArray)elemObj.GetScriptField(elemObj.Class.FindField("LostSouls")!).RefVal!;
            lostSoulsArr.Size.Should().Be(3, "PB_DeploySouls(3) should spawn 3 orbiting PB_Phantasms");

            var souls = new List<Helion.World.Entities.Entity>();
            var initialSoulPos = new List<Vec3D>();
            for (int i = 0; i < lostSoulsArr.Size; i++)
            {
                var soulObj = (ZScriptObject)lostSoulsArr.Get(i).RefVal!;
                var soulEnt = (Helion.World.Entities.Entity)soulObj.NativeHost!;
                soulEnt.Definition.Name.Should().BeEquivalentTo("PB_Phantasm");
                souls.Add(soulEnt);
                initialSoulPos.Add(soulEnt.Position);
            }

            // Tick 35 times while keeping elemental idle (no target):
            // WARPF_MOVEPTR must move the Phantasms in orbit around the Suffering Elemental,
            // NOT move the Suffering Elemental in circles around its Phantasms.
            var elemStartPos = elem.Position;
            for (int t = 0; t < 35; t++)
            {
                player.Health = 500;
                elem.SetTarget(null);
                w.Tick();
            }

            elem.Position.Distance(elemStartPos).Should().BeLessThan(1.0,
                "PB_SufferingElemental must stay anchored when calling Warp(LostSouls[i], ..., WARPF_MOVEPTR)");

            int movedSouls = 0;
            for (int i = 0; i < souls.Count; i++)
            {
                var soul = souls[i];
                double movedDist = soul.Position.Distance(initialSoulPos[i]);
                if (movedDist > 20.0)
                    movedSouls++;

                double distFromElem = soul.Position.Distance(elem.Position);
                distFromElem.Should().BeInRange(35.0, 85.0,
                    "orbiting PB_Phantasm must stay at ~60 unit orbit radius around PB_SufferingElemental");
                soul.Sector.Should().BeSameAs(w.ToSubsector(soul.Position.X, soul.Position.Y).Sector,
                    "warped PB_Phantasm must be properly re-linked into its current sector");
            }
            movedSouls.Should().Be(3, "all 3 orbiting PB_Phantasms must move around PB_SufferingElemental");

            // While orbiting a living PB_Elemental, PB_LSoul.isOrbiting() is true.
            var isOrbitingMethod = rt.GetOrWrapEntity(souls[0]).Class.FindMethod("isOrbiting")!;
            rt.Vm.InvokeMethod(isOrbitingMethod, rt.GetOrWrapEntity(souls[0]), ReadOnlySpan<ZScriptValue>.Empty).AsBool().Should().BeTrue();

            // Once PB_SufferingElemental is killed, orbiting Phantasms must immediately release from orbit,
            // leave Idle state, and take full normal/Ice damage cleanly.
            w.DamageEntity(elem, player, 2000, DamageType.AlwaysApply).Should().BeTrue();
            elem.IsDead().Should().BeTrue();
            for (int t = 0; t < 10; t++)
            {
                player.Health = 500;
                w.Tick();
            }

            for (int i = 0; i < souls.Count; i++)
            {
                var soul = souls[i];
                soul.IsDisposed.Should().BeFalse();
                rt.Vm.InvokeMethod(isOrbitingMethod, rt.GetOrWrapEntity(soul), ReadOnlySpan<ZScriptValue>.Empty).AsBool().Should().BeFalse(
                    "PB_Phantasm must no longer be orbiting after its master PB_SufferingElemental dies");

                int hpBefore = soul.Health;
                w.DamageEntity(soul, player, 25, DamageType.Normal, customDamageType: i == 0 ? "Ice" : null).Should().BeTrue();
                soul.Health.Should().BeLessThan(hpBefore,
                    "released PB_Phantasm must take damage normally once its master is dead");

                w.DamageEntity(soul, player, 200, DamageType.Normal, customDamageType: i == 0 ? "Ice" : null).Should().BeTrue();
                soul.IsDead().Should().BeTrue("released PB_Phantasm must die cleanly");
            }

            // Standalone PB_Phantasm (not orbiting) must also take damage and die cleanly.
            var loneSoul = w.EntityManager.Create("PB_Phantasm", player.Position + new Vec3D(192, 64, 32), skipReplacement: true)!;
            int loneHp = loneSoul.Health;
            w.DamageEntity(loneSoul, player, 20, DamageType.Normal).Should().BeTrue();
            loneSoul.Health.Should().Be(loneHp - 20);
            w.DamageEntity(loneSoul, player, 200, DamageType.Normal).Should().BeTrue();
            loneSoul.IsDead().Should().BeTrue();
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: PB_Minigun displays properly in all RPM modes with accurate overlays")]
    public void ProjectBrutality_MinigunDisplaysInAllRpmModes()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            var player = w.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = w.EntityManager.DefinitionComposer;
            var frameTable = w.ArchiveCollection.EntityFrameTable;
            int mg08SpriteIdx = frameTable.GetSpriteIndex("MG08");
            mg08SpriteIdx.Should().BeGreaterThanOrEqualTo(0);

            var mgDef = composer.GetByName("PB_Minigun")!;
            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("RespectMiniGun")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_HighCalMag")!, null, amount: 367, pickupFlash: false);
            player.GiveItem(mgDef, null, amount: 1, pickupFlash: false);
            var mg = player.Inventory.Weapons.GetWeapon("PB_Minigun")!;
            player.Weapon = mg;
            player.AnimationWeapon = mg;
            player.PendingWeapon = null;
            mg.FrameState.SetState(player, mg.Definition, "Ready3", warn: false);

            // 1. Un-upgraded PB_Minigun (Gatling mode): Layer 1 must display CHAG, overlays 3 & 4 aligned at (0, 0).
            for (int t = 0; t < 15; t++) { player.Health = 500; w.Tick(); }
            mg.FrameState.Frame.Sprite.Should().Be("CHAG");
            var wMeta = mg.OverlayMeta != null && mg.OverlayMeta.TryGetValue(1, out var m1) ? m1 : Helion.World.Entities.Inventories.Weapon.OverlayMetadata.DefaultWeapon;
            wMeta.SpriteIndexOverride.Should().Be(-1, "layer 1 must never be overridden by overlay sprite calls");
            mg.Overlays.Should().ContainKey(4);
            mg.Overlays![4].Frame.Sprite.Should().Be("MG07");
            mg.OverlayMeta![4].SpriteIndexOverride.Should().Be(-1);
            mg.OverlayMeta[4].Offset.Should().Be(Vec2D.Zero);
            mg.Overlays.Should().ContainKey(3);
            mg.Overlays[3].Frame.Sprite.Should().Be("MG05");
            mg.OverlayMeta[3].Offset.Should().Be(Vec2D.Zero);

            // 2. Upgraded PB_Minigun (Gatling & Chaingun modes): Layer 1 must display UCHG while Overlay 4 gets MG08 via OverlayID().
            player.GiveItem(composer.GetByName("MinigunUpgraded")!, null, amount: 1, pickupFlash: false);
            for (int t = 0; t < 15; t++) { player.Health = 500; w.Tick(); }
            mg.FrameState.Frame.Sprite.Should().Be("UCHG");
            wMeta = mg.OverlayMeta.TryGetValue(1, out m1) ? m1 : Helion.World.Entities.Inventories.Weapon.OverlayMetadata.DefaultWeapon;
            wMeta.SpriteIndexOverride.Should().Be(-1, "A_SetWeaponSpriteEx('MG08') on overlay 4 must NOT overwrite weapon layer 1");
            mg.Overlays.Should().ContainKey(4);
            mg.OverlayMeta[4].SpriteIndexOverride.Should().Be(mg08SpriteIdx, "OverlayID() must return 4 so AmmoBeltIdle switches to MG08");
            mg.OverlayMeta[4].Offset.Should().Be(Vec2D.Zero);

            player.GiveItem(composer.GetByName("SelectMinigun_Chaingun")!, null, amount: 1, pickupFlash: false);
            mg.FrameState.SetState(player, mg.Definition, "WeaponSpecial", warn: false);
            for (int t = 0; t < 20; t++) { player.Health = 500; w.Tick(); }
            mg.FrameState.Frame.Sprite.Should().Be("UCHG");
            wMeta = mg.OverlayMeta.TryGetValue(1, out m1) ? m1 : Helion.World.Entities.Inventories.Weapon.OverlayMetadata.DefaultWeapon;
            wMeta.SpriteIndexOverride.Should().Be(-1);
            mg.OverlayMeta[4].SpriteIndexOverride.Should().Be(mg08SpriteIdx);

            // 3. 6300 RPM Triple-Barrel (DeathDealer) mode: Layer 1 displays 8HAF, overlay 4 stays at (22, 0),
            // overlay 3 stays at (-27, 0), overlay 5 (AmmoMeterOverlaySwitch) terminates cleanly on Stop, and overlay 10 displays DEDC.
            player.GiveItem(composer.GetByName("SelectMinigun_Triple")!, null, amount: 1, pickupFlash: false);
            mg.FrameState.SetState(player, mg.Definition, "WeaponSpecial", warn: false);
            for (int t = 0; t < 60; t++) { player.Health = 500; w.Tick(); }
            mg.FrameState.Frame.Sprite.Should().Be("8HAF");
            wMeta = mg.OverlayMeta.TryGetValue(1, out m1) ? m1 : Helion.World.Entities.Inventories.Weapon.OverlayMetadata.DefaultWeapon;
            wMeta.SpriteIndexOverride.Should().Be(-1, "layer 1 must display 8HAF in 6300 RPM mode");
            mg.Overlays.Should().NotContainKey(5, "AmmoMeterOverlaySwitch must terminate cleanly when hitting Stop");
            mg.Overlays.Should().ContainKey(4);
            mg.OverlayMeta[4].SpriteIndexOverride.Should().Be(mg08SpriteIdx);
            mg.OverlayMeta[4].Offset.Should().Be(new Vec2D(22, 0), "A_Overlay resets offset before A_OverlayOffset(4, 22, 0, WOF_ADD) so it must not drift off-screen");
            mg.Overlays.Should().ContainKey(3);
            mg.Overlays[3].Frame.Sprite.Should().Be("MG05");
            mg.OverlayMeta[3].Offset.Should().Be(new Vec2D(-27, 0));
            mg.Overlays.Should().ContainKey(10);
            mg.Overlays[10].Frame.Sprite.Should().Be("DEDC");
            mg.OverlayMeta[10].Offset.Should().Be(Vec2D.Zero);

            // 4. Switching back from 6300 RPM to Gatling mode restores UCHG, removes switch overlay 5, and resets offsets to (0, 0).
            player.GiveItem(composer.GetByName("SelectMinigun_Gatling")!, null, amount: 1, pickupFlash: false);
            mg.FrameState.SetState(player, mg.Definition, "WeaponSpecial", warn: false);
            for (int t = 0; t < 60; t++) { player.Health = 500; w.Tick(); }
            mg.FrameState.Frame.Sprite.Should().Be("UCHG");
            wMeta = mg.OverlayMeta.TryGetValue(1, out m1) ? m1 : Helion.World.Entities.Inventories.Weapon.OverlayMetadata.DefaultWeapon;
            wMeta.SpriteIndexOverride.Should().Be(-1);
            mg.Overlays.Should().NotContainKey(5);
            mg.OverlayMeta[4].Offset.Should().Be(Vec2D.Zero);
            mg.OverlayMeta[3].Offset.Should().Be(Vec2D.Zero);
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality + Cosmogenesis MAP01: player starts cleanly with weapon, HUD, offscreen legs, and working voodoo dolls")]
    public void ProjectBrutality_CosmogenesisMap01Startup()
    {
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        if (pbPath == null || doom2Path == null || cosmoPath == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pbPath, cosmoPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
        var outputMap = SharedModTestCache.GetOrBuildMap(archives, "MAP01");
        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(12345), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var rt = world.ZScriptRuntime!;
        var drawer = new RecordingScreenDrawer();
        var p = world.Player;
        output.WriteLine($"Initial: Player.Id={p.Id} Def={p.Definition.Name} Disposed={p.IsDisposed} Voodoo={p.IsVooDooDoll} Pos={p.Position} HP={p.Health} Pitch={p.PitchRadians}");
        output.WriteLine($"Players={world.EntityManager.Players.Count} VoodooDolls={world.EntityManager.VoodooDolls.Count} DisposedVoodoo={world.EntityManager.VoodooDolls.Count(v => v.IsDisposed)}");

        // Real player must remain in EntityManager.Players (destroying PB_PlayerPrawn voodoo dolls in PostBeginPlay must NOT remove real player via Player.Equals).
        world.EntityManager.Players.Should().HaveCount(1);
        ReferenceEquals(world.EntityManager.Players[0], p).Should().BeTrue();
        p.IsDisposed.Should().BeFalse();
        p.IsVooDooDoll.Should().BeFalse();

        // All 15 voodoo dolls must be promoted to live PB_VoodooDoll Player instances in VoodooDolls.
        world.EntityManager.VoodooDolls.Should().HaveCount(15);
        world.EntityManager.VoodooDolls.Should().OnlyContain(v =>
            !v.IsDisposed && v.IsVooDooDoll && v.Definition.Name.Equals("PB_VoodooDoll", StringComparison.OrdinalIgnoreCase));
        ReferenceEquals(rt.WrapPlayer(p)?.NativeHost, p).Should().BeTrue();

        // Tick 260 tics so PB's HelmetAnimation intro completes, weapon becomes ready, and PB_Hud_ZS renders.
        for (int t = 1; t <= 260; t++)
        {
            p.TickCommand.Clear();
            world.Tick();

            var activeWep = p.AnimationWeapon ?? p.Weapon;
            if (activeWep?.Overlays != null && activeWep.Overlays.ContainsKey(-1000) &&
                activeWep.OverlayMeta != null && activeWep.OverlayMeta.TryGetValue(-1000, out var legMeta))
            {
                // FirstPersonLegsStand must never interpolate from PrevOffset.Y = 0 across the center of the screen at pitch 0.
                legMeta.Offset.Y.Should().BeGreaterThanOrEqualTo(200, $"tick {t} leg overlay Offset.Y must be below screen at level pitch");
                legMeta.PrevOffset.Y.Should().BeGreaterThanOrEqualTo(200, $"tick {t} leg overlay PrevOffset.Y must be snapped offscreen on creation");
            }
        }

        var finalWep = p.AnimationWeapon ?? p.Weapon;
        finalWep.Should().NotBeNull();
        finalWep!.FrameState.Frame.Sprite.Should().NotBe("TNT1", "weapon must advance past initial TNT1 frame into visible ready state");
        p.Inventory.Amount("sae_extcam").Should().Be(0, "HelmetAnimation intro must finish and drop sae_extcam");
        ReferenceEquals(rt.WrapPlayer(p)?.NativeHost, p).Should().BeTrue();

        rt.RenderOverlay(drawer, new ZScriptVec3(p.Position.X, p.Position.Y, p.Position.Z + p.ViewZ), 0, 0, 0, 1.0, p, 1);
        output.WriteLine($"After 260 tics: Wep={finalWep.Definition.Name} Frame={finalWep.FrameState.Frame.Sprite}/{finalWep.FrameState.Frame.Frame} Ready={finalWep.ReadyState} HUD DrawCalls={drawer.DrawCalls} VoodooDolls={world.EntityManager.VoodooDolls.Count}");
        drawer.DrawCalls.Should().BeGreaterThan(10, "PB_Hud_ZS must render HUD after HelmetAnimation completes");
    }

    [Fact(DisplayName = "Project Brutality: overhead health bars render on enemies and barrels, not body parts, corpses, or hitboxes")]
    public void ProjectBrutality_HealthBarsShowOnEnemiesAndBarrelsNotBodyParts()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            // Advance 1 tick so NashGoreHandler initializes maxgore before spawning PB_GibBase/PB_LimbBase actors.
            world!.Tick();
            var em = world.EntityManager;
            var pos = new Vec3D(0, 0, 0);

            // Real enemies (including Lost Soul, BossBrain, and dying thrashing enemies) + explosive barrels MUST show health bars.
            string[] expectedShown =
            [
                "PB_Zombieman",
                "PB_LostSoul",
                "PB_BossBrain",
                "ExplosiveBarrel",
                "PB_NukageBarrel",
                "PB_FlameBarrel",
                "PB_IceBarrel",
                "KickedBarrelResting",
                "DyingZombieman",
                "DyingSergeant",
            ];

            foreach (string name in expectedShown)
            {
                var def = em.DefinitionComposer.GetByName(name);
                def.Should().NotBeNull($"expected PB actor '{name}' to exist");
                var ent = em.Create(def!, pos, 0, 0, 0, default)!;
                ent.IsDisposed.Should().BeFalse($"expected '{name}' to remain alive after spawn");
                Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ShouldRenderHealthBar(ent, 0)
                    .Should().BeTrue($"health bar must render on enemy/barrel '{name}' (resolved '{ent.Definition.Name}')");
                ent.Dispose();
            }

            // Severed heads, limbs, gibs, shootable corpses, hitboxes, barrel remains, and thrown barrels must NOT show health bars.
            string[] expectedHidden =
            [
                "ZombiemanHead",
                "HellKnightHead",
                "XDeathBaronHead",
                "PB_GibBase",
                "PB_LimbBase",
                "CurbstompedMarine",
                "DeadKnight",
                "DeadFat",
                "PB_HeadshotHitbox",
                "PB_LegHitbox",
                "HeadshotTargetBase",
                "LegTargetBase",
                "MasterMindHitBox",
                "BaronHoldingBarrel",
                "BarrelRemains",
                "ThrownBarrel",
            ];

            foreach (string name in expectedHidden)
            {
                var def = em.DefinitionComposer.GetByName(name);
                def.Should().NotBeNull($"expected PB body-part/hitbox actor '{name}' to exist");
                var ent = em.Create(def!, pos, 0, 0, 0, default)!;
                ent.IsDisposed.Should().BeFalse($"expected '{name}' to remain alive after spawn");
                Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ShouldRenderHealthBar(ent, 0)
                    .Should().BeFalse($"health bar must NOT render on body part/corpse/hitbox '{name}' (resolved '{ent.Definition.Name}')");
                ent.Dispose();
            }

            Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ShouldRenderHealthBar(world.Player, 0)
                .Should().BeFalse("health bar must NOT render on player");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Cyberdemon and all other enemy variants deal accurate direct, splash, piercing, and action damage")]
    public void ProjectBrutality_EnemyVariantsDealAccurateDamageAndImpact()
    {
        if (!TryLoadProjectBrutalityMap("MAP07", out var archives, out var globalData, out var world))
            return;

        try
        {
            // Clear starting entities and advance 2 tics so PB startup scripts finish
            for (var e = world!.EntityManager.Head; e != null; )
            {
                var nxt = e.Next;
                if (!e.IsPlayer)
                    world.EntityManager.Destroy(e);
                e = nxt;
            }
            world.Tick();
            world.Tick();

            var player = world.Player;
            const double shooterX = -320, shooterY = -256;
            const double playerX = -128, playerY = -256;

            void ResetPlayer(double x = playerX, double y = playerY)
            {
                player.Flags.ClearInvulnerable();
                player.ScriptCheatsMask = 0;
                player.Inventory.Powerups.Clear();
                player.Armor = 0;
                player.Health = 1000;
                player.Velocity = Vec3D.Zero;
                player.UnlinkFromWorld();
                player.Position = new Vec3D(x, y, 0);
                world.Link(player);
                player.Position.Z = player.HighestFloorZ;
                player.Flags.SetShootable();
                player.Flags.SetSolid();
            }

            void CleanupNonPlayers()
            {
                for (var e = world.EntityManager.Head; e != null; )
                {
                    var nxt = e.Next;
                    if (!e.IsPlayer)
                        world.EntityManager.Destroy(e);
                    e = nxt;
                }
            }

            Helion.World.Entities.Entity SpawnDormantShooter(string name, double x = shooterX, double y = shooterY)
            {
                var def = world.EntityManager.DefinitionComposer.GetByName(name)!;
                var ent = world.EntityManager.Create(def, new Vec3D(x, y, 0), 0, 0, 0, default)!;
                ent.Position.Z = ent.HighestFloorZ;
                ent.SetTarget(player);
                return ent;
            }

            int FireAndMeasure(string shooterName, string projName, int ticks = 45)
            {
                ResetPlayer();
                var shooter = SpawnDormantShooter(shooterName);
                int before = player.Health;
                Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(shooter, projName, 32, 0, 0, 0, 0);
                shooter.Flags.SetDormant();
                for (int t = 0; t < ticks; t++)
                    world.Tick();
                int dealt = before - player.Health;
                CleanupNonPlayers();
                return dealt;
            }

            // 1. Cyberdemon & variants: CyberBalls (24 direct + splash >= 40), CyberDemonLaserCannon (>= 48), CyberKnightMissile (>= 36), CyberKnightCryoRifle (DECORATE Damage 5 clears ZScript DamageFunction + splash)
            FireAndMeasure("PB_Cyberdemon1", "CyberBalls").Should().BeGreaterThanOrEqualTo(40, "CyberBalls must deal 24 direct + near-full CyberDRocketExplosion splash");
            FireAndMeasure("PB_Cyberdemon1", "CyberDemonLaserCannon").Should().BeGreaterThanOrEqualTo(48, "CyberDemonLaserCannon FastProjectile must deal proper A_Explode(64, 80) splash");
            FireAndMeasure("PB_CyberKnight", "CyberKnightMissile").Should().BeGreaterThanOrEqualTo(36, "CyberKnightMissile must deal near-full A_Explode(40, 120) splash");
            var cryoDef = world.EntityManager.DefinitionComposer.GetByName("CyberKnightCryoRifle")!;
            cryoDef.ScriptDamageFunction.Should().BeNull("DECORATE Damage 5 on CyberKnightCryoRifle must clear inherited ZScript DamageFunction");
            FireAndMeasure("PB_CyberKnight", "CyberKnightCryoRifle").Should().BeGreaterThanOrEqualTo(20, "CyberKnightCryoRifle must deal DECORATE Damage 5 + A_Explode(15, 16) splash");

            // 2. Baron of Hell variants: BaronMeteor & BaronMeteorStraight must explode on MHIT_DESTROY (32 splash instead of 0!)
            FireAndMeasure("PB_Baron1", "BaronMeteor").Should().Be(32, "BaronMeteor MHIT_DESTROY must enter Death and deal full 32 A_Explode splash");
            FireAndMeasure("PB_Baron1", "BaronMeteorStraight").Should().Be(32, "BaronMeteorStraight MHIT_DESTROY must enter Death and deal full 32 A_Explode splash");

            // 3. Arachnotron & variants: ArachnoRailGun pierces through targets without getting stuck; PurplePlasmaBall, RedPlasmaBall, AracnorbBall deal proper splash
            {
                ResetPlayer(playerX, playerY);
                var shooter = SpawnDormantShooter("PB_Arachnotron1", shooterX, shooterY);
                var blockerDef = world.EntityManager.DefinitionComposer.GetByName("PB_Imp")!;
                var blocker = world.EntityManager.Create(blockerDef, new Vec3D(-224, shooterY, 0), 0, 0, 0, default)!;
                blocker.Position.Z = blocker.HighestFloorZ;
                blocker.Health = 500;
                int pBefore = player.Health;
                int bBefore = blocker.Health;
                Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(shooter, "ArachnoRailGun", 32, 0, 0, 0, 0);
                shooter.Flags.SetDormant();
                for (int t = 0; t < 6; t++)
                    world.Tick();
                (bBefore - blocker.Health).Should().BeInRange(24, 37, "ArachnoRailGun must deal 24..37 to monster target");
                (pBefore - player.Health).Should().BeInRange(13, 19, "ArachnoRailGun (MHIT_PASS) must pierce first target and hit player behind it");
                CleanupNonPlayers();
            }
            FireAndMeasure("PB_EliteArachnotron", "PurplePlasmaBall").Should().BeGreaterThanOrEqualTo(18, "PurplePlasmaBall must deal proper A_Explode(24, 40) splash");
            FireAndMeasure("PB_Arachnophyte", "RedPlasmaBall").Should().BeGreaterThanOrEqualTo(12, "RedPlasmaBall must deal proper A_Explode(20, 30) splash");
            FireAndMeasure("Aracnorb", "AracnorbBall").Should().BeGreaterThanOrEqualTo(13, "AracnorbBall must deal proper A_Explode(15, 50) splash");

            // 4. BeamRevenant: RevanentBeam (Speed 120, Radius 2, Damage 1 + A_Explode(random(10,13), 8)) must deal splash damage too
            FireAndMeasure("PB_BeamRev", "RevanentBeam").Should().BeGreaterThanOrEqualTo(10, "RevanentBeam must deal direct + A_Explode(10..13, 8) splash");

            // 5. Spider Mastermind: PB_MasterMindTracer deals 11 direct + 2 splash = 13
            FireAndMeasure("PB_Mastermind", "PB_MasterMindTracer").Should().Be(13, "PB_MasterMindTracer must deal 11 BaseDamage + 2 A_Explode(2, 36) splash");

            // 6. DarkImpNami, DarkImpST, Infernus: A_ComboAttack at range fires MissileType
            foreach (string comboMonster in new[] { "PB_DarkImpNami", "PB_DarkImpST", "PB_Infernus" })
            {
                ResetPlayer();
                var m = SpawnDormantShooter(comboMonster);
                int before = player.Health;
                Helion.World.Entities.Definition.States.EntityActionFunctions.Find("A_ComboAttack")!(m);
                m.Flags.SetDormant();
                for (int t = 0; t < 35; t++)
                    world.Tick();
                (before - player.Health).Should().BeGreaterThan(0, $"{comboMonster} A_ComboAttack at range must fire MissileType and damage player");
                CleanupNonPlayers();
            }

            // 7. PB_Watcher A_MeleeAttack with MeleeDamage=0 must not deal bogus fallback damage
            {
                ResetPlayer();
                var watcher = SpawnDormantShooter("PB_Watcher", playerX - 48, playerY);
                int before = player.Health;
                Helion.World.Entities.Definition.States.EntityActionFunctions.Find("A_MeleeAttack")!(watcher);
                (before - player.Health).Should().Be(0, "PB_Watcher A_MeleeAttack with MeleeDamage=0 must deal 0");
                CleanupNonPlayers();
            }

            // 8. PB_LostSoul Skullfly must evaluate Damage (random(10, 15)) directly (10..15, never 12 * 1..8)
            {
                for (int trial = 0; trial < 4; trial++)
                {
                    ResetPlayer();
                    var soul = SpawnDormantShooter("PB_LostSoul", playerX - 96, playerY);
                    int before = player.Health;
                    Helion.World.Entities.Definition.States.EntityActionFunctions.A_SkullAttack(soul);
                    for (int t = 0; t < 15; t++)
                        world.Tick();
                    (before - player.Health).Should().BeInRange(10, 15, "PB_LostSoul Skullfly must deal Damage (random(10, 15))");
                    CleanupNonPlayers();
                }
            }

            // 9. PB_Hellion A_VileAttack("vile/stop", 15, 50) must apply ZDoom falloff (59, not 65)
            {
                ResetPlayer();
                var hellion = SpawnDormantShooter("PB_Hellion");
                var fireDef = world.EntityManager.DefinitionComposer.GetByName("ArchvileFire")!;
                var fire = world.EntityManager.Create(fireDef, player.Position, 0, 0, 0, default)!;
                hellion.SetTracer(fire);
                int vileFrameIdx = -1;
                var frames = world.ArchiveCollection.EntityFrameTable.Frames;
                var vileFn = Helion.World.Entities.Definition.States.EntityActionFunctions.Find("A_VileAttack");
                for (int i = 0; i < frames.Count; i++)
                {
                    if (frames[i].ActionFunction == vileFn && frames[i].Args.Count >= 3)
                    {
                        vileFrameIdx = i;
                        break;
                    }
                }
                vileFrameIdx.Should().BeGreaterThanOrEqualTo(0);
                int before = player.Health;
                hellion.FrameState.SetFrameIndex(hellion, vileFrameIdx);
                (before - player.Health).Should().Be(59, "PB_Hellion A_VileAttack(\"vile/stop\", 15, 50) must deal 15 + 44 = 59");
                CleanupNonPlayers();
            }
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: ITYTD (0.5x HP, 0.25x dmg, TotalInfighting) and Nightmare (1.5x HP, 1.5x dmg, InstantReaction, Aggressiveness) apply correctly including infighting")]
    public void ProjectBrutality_SkillHealthDamageTotalInfightingAndNightmareAggression()
    {
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pbPath == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        var archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pbPath);
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP07");
        var outputMap = SharedModTestCache.GetOrBuildMap(archives, "MAP07");

        // 1. Skill baby (ITYTD): MonsterHealth=0.5, DamageFactor=0.25, TotalInfighting=true
        var babySkill = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.VeryEasy)!;
        babySkill.MonsterHealthFactor.Should().BeApproximately(0.5, 1e-6);
        babySkill.DamageFator.Should().BeApproximately(0.25, 1e-6);
        babySkill.TotalInfighting.Should().BeTrue();

        using (var gd = new GlobalData())
        using (var world = WorldLayer.CreateWorldGeometry(gd, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, babySkill, outputMap, null, null, new DoomRandom(12345), unitTest: true)!)
        {
            world.Start(null);
            world.Finalize(false);
            world.Tick();
            world.Tick();

            world.IsTotalInfighting.Should().BeTrue("PB Skill baby sets TotalInfighting");
            var impDef = world.EntityManager.DefinitionComposer.GetByName("PB_Imp")!;
            int baseImpHp = impDef.Properties.Health;
            var impA = world.EntityManager.Create(impDef, new Vec3D(-320, -256, 0), 0, 0, 0, default)!;
            var impB = world.EntityManager.Create(impDef, new Vec3D(-192, -256, 0), 0, 0, 0, default)!;
            impA.Position.Z = impA.HighestFloorZ;
            impB.Position.Z = impB.HighestFloorZ;

            impA.Health.Should().Be(Math.Max(1, (int)(baseImpHp * 0.5)), "PB_Imp on ITYTD must spawn at 0.5x HP");
            impA.GetSpawnHealth().Should().Be(impA.Health);

            // Same-species infighting works on Skill baby due to TotalInfighting, with UNSCALED (1.0x) monster damage
            impB.Health = 500;
            impB.SetTarget(null);
            var fireballDef = world.EntityManager.DefinitionComposer.GetByName("FireBall_")!;
            var fb = world.EntityManager.Create(fireballDef, impB.Position, 0, 0, 0, default)!;
            fb.SetOwner(impA);
            world.DamageEntity(impB, fb, 20, DamageType.Normal).Should().BeTrue("same-species PB_Imp projectile must damage PB_Imp under Skill baby TotalInfighting");
            (500 - impB.Health).Should().Be(20, "monster-vs-monster infighting must NOT apply player's 0.25x skill DamageFactor");
            impB.Target().Should().BeSameAs(impA, "same-species PB_Imp must retaliate under Skill baby TotalInfighting");

            // Player takes min-1 damage from 2-dmg hit under 0.25x DamageFactor (never truncated to 0)
            var p = world.Player;
            p.Flags.ClearInvulnerable();
            p.ScriptCheatsMask = 0;
            p.Inventory.Powerups.Clear();
            p.Armor = 0;
            p.Health = 100;
            world.DamageEntity(p, impA, 2, DamageType.AlwaysApply);
            (100 - p.Health).Should().Be(1, "2-dmg hit on player at 0.25x ITYTD DamageFactor must clamp to 1");
        }

        // 2. Skill HELL (Nightmare): MonsterHealth=1.5, DamageFactor=1.5, Aggressiveness=0.5, InstantReaction=true
        var hellSkill = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Nightmare)!;
        hellSkill.MonsterHealthFactor.Should().BeApproximately(1.5, 1e-6);
        hellSkill.DamageFator.Should().BeApproximately(1.5, 1e-6);
        hellSkill.MonsterAggressiveness.Should().BeApproximately(0.5, 1e-6);
        hellSkill.InstantReaction.Should().BeTrue();

        using (var gd = new GlobalData())
        using (var world = WorldLayer.CreateWorldGeometry(gd, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, hellSkill, outputMap, null, null, new DoomRandom(12345), unitTest: true)!)
        {
            world.Start(null);
            world.Finalize(false);
            world.Tick();
            world.Tick();

            var impDef = world.EntityManager.DefinitionComposer.GetByName("PB_Imp")!;
            int baseImpHp = impDef.Properties.Health;
            var imp = world.EntityManager.Create(impDef, new Vec3D(-320, -256, 0), 0, 0, 0, default)!;
            var hkDef = world.EntityManager.DefinitionComposer.GetByName("PB_HellKnight")!;
            var hk = world.EntityManager.Create(hkDef, new Vec3D(-192, -256, 0), 0, 0, 0, default)!;

            imp.Health.Should().Be((int)(baseImpHp * 1.5), "PB_Imp on Nightmare must spawn at 1.5x HP");
            imp.GetSpawnHealth().Should().Be(imp.Health);
            imp.ReactionTime.Should().Be(0, "PB Nightmare InstantReaction must initialize ReactionTime to 0");

            // Player takes 1.5x damage (20 -> 30), while monster-vs-monster infighting stays 1.0x (20 -> 20)
            var p = world.Player;
            p.Flags.ClearInvulnerable();
            p.ScriptCheatsMask = 0;
            p.Inventory.Powerups.Clear();
            p.Armor = 0;
            p.Health = 100;
            world.DamageEntity(p, imp, 20, DamageType.AlwaysApply);
            (100 - p.Health).Should().Be(30, "player on PB Nightmare must take 1.5x skill DamageFactor (20 -> 30)");

            int hkBefore = hk.Health;
            world.DamageEntity(hk, imp, 20, DamageType.AlwaysApply);
            (hkBefore - hk.Health).Should().Be(20, "monster-vs-monster infighting on PB Nightmare must deal unscaled 1.0x damage (20)");
        }
    }

    [Fact]
    public void ProjectBrutality_DmrConsumesFiniteAmmoAndHudTracksAmmoAfterRespawn()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var rt = world!.ZScriptRuntime!;
            var player = world.Player;
            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 500;
            var composer = world.EntityManager.DefinitionComposer;

            void Give(string name, int amount) => rt.GiveScriptInventory(player, name, amount);
            void TakeAll(string name) => rt.TakeScriptInventory(player, name, 9999);

            Give("IntroductionSequence", 1);
            Give("RespectDMR", 1);
            Give("PB_DMR", 2);

            var dmrDef = composer.GetByName("PB_DMR")!;
            var dmr = player.Inventory.Weapons.GetWeapon("PB_DMR")!;
            player.Weapon = dmr;
            player.AnimationWeapon = dmr;
            player.PendingWeapon = null;
            dmr.FrameState.SetState(player, dmrDef, "Ready3", warn: false);
            for (int t = 0; t < 5; t++) { player.Health = 500; world.Tick(); }

            var dmrObj = rt.WrapWeapon(dmr)!;
            var fChamber = dmrObj.Class.FindField("chamberEmpty")!;
            var fLeftChamber = dmrObj.Class.FindField("leftChamberEmpty")!;
            var fMagEmpty = dmrObj.Class.FindField("magEmpty")!;
            var fLeftMagEmpty = dmrObj.Class.FindField("leftMagEmpty")!;
            var fAkimbo = dmrObj.Class.FindField("akimboMode")!;

            // 1. Single-wield PB_DMR with 5 rounds in mag and 0 reserve MUST fire exactly 5 shots and stop (not infinite ammo).
            TakeAll("PB_HighCalMag");
            TakeAll("DMRAmmo");
            Give("DMRAmmo", 5);
            dmrObj.SetScriptField(fChamber, ZScriptValue.FromBool(false));
            dmrObj.SetScriptField(fMagEmpty, ZScriptValue.FromBool(false));

            int singleShots = 0;
            for (int t = 0; t < 80; t++)
            {
                player.Health = 500;
                player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                if (dmr.FrameState.Frame.Sprite == "R0F8" && dmr.FrameState.Frame.Frame == 0)
                    singleShots++;
            }
            player.TickCommand.Clear();

            singleShots.Should().Be(5, "single-wield PB_DMR with 5 DMRAmmo and 0 reserve must fire exactly 5 shots and stop via PB_JumpIfNoAmmo");
            player.Inventory.Amount("DMRAmmo").Should().Be(0);
            player.Inventory.Amount("PB_HighCalMag").Should().Be(0);
            dmrObj.GetScriptField(fChamber).AsBool().Should().BeTrue();

            // 2. Single-wield reload from 10 reserve loads 10 rounds, consumes reserve to 0, then fires exactly 10 shots and stops.
            Give("PB_HighCalMag", 10);
            dmr.FrameState.SetState(player, dmrDef, "Reload", warn: false);
            for (int t = 0; t < 120; t++) { player.Health = 500; world.Tick(); }
            player.Inventory.Amount("DMRAmmo").Should().Be(10);
            player.Inventory.Amount("PB_HighCalMag").Should().Be(0);
            dmrObj.GetScriptField(fChamber).AsBool().Should().BeFalse();

            int reloadShots = 0;
            for (int t = 0; t < 90; t++)
            {
                player.Health = 500;
                player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                if (dmr.FrameState.Frame.Sprite == "R0F8" && dmr.FrameState.Frame.Frame == 0)
                    reloadShots++;
            }
            player.TickCommand.Clear();
            // Tick once with Attack released so ScriptButtons clears before entering dual-wield ready loop.
            player.Health = 500;
            world.Tick();
            reloadShots.Should().Be(10, "single-wield PB_DMR after reloading 10 rounds must fire exactly 10 shots and stop");
            player.Inventory.Amount("DMRAmmo").Should().Be(0);

            // 3. Dual-wield PB_DMR with 3/3/0 fires both rifles down to 0/0 and stops.
            TakeAll("PB_HighCalMag");
            TakeAll("DMRAmmo");
            TakeAll("LeftDMRAmmo");
            Give("DMRAmmo", 3);
            Give("LeftDMRAmmo", 3);
            Give("DualWieldingDMRs", 1);
            dmrObj.SetScriptField(fChamber, ZScriptValue.FromBool(false));
            dmrObj.SetScriptField(fLeftChamber, ZScriptValue.FromBool(false));
            dmrObj.SetScriptField(fMagEmpty, ZScriptValue.FromBool(false));
            dmrObj.SetScriptField(fLeftMagEmpty, ZScriptValue.FromBool(false));
            dmrObj.SetScriptField(fAkimbo, ZScriptValue.FromBool(true));
            dmr.FrameState.SetState(player, dmrDef, "ReadyDualWield", warn: false);
            for (int t = 0; t < 3; t++) { player.Health = 500; world.Tick(); }

            int dualLeftShots = 0;
            int dualRightShots = 0;
            for (int t = 0; t < 60; t++)
            {
                player.Health = 500;
                player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                if (dmr.Overlays != null && dmr.Overlays.TryGetValue(10, out var o10) && o10.Frame.Sprite == "R2F4" && o10.Frame.Frame == 0)
                    dualLeftShots++;
                if (dmr.Overlays != null && dmr.Overlays.TryGetValue(11, out var o11) && o11.Frame.Sprite == "R2F5" && o11.Frame.Frame == 0)
                    dualRightShots++;
            }
            player.TickCommand.Clear();
            dualLeftShots.Should().Be(3);
            dualRightShots.Should().Be(3);
            player.Inventory.Amount("DMRAmmo").Should().Be(0);
            player.Inventory.Amount("LeftDMRAmmo").Should().Be(0);
            dmrObj.GetScriptField(fChamber).AsBool().Should().BeTrue();
            dmrObj.GetScriptField(fLeftChamber).AsBool().Should().BeTrue();

            // 4. Solo-Net respawn: PB_Hud Primary (PB_HighCalMag), Secondary (DMRAmmo), Left (LeftDMRAmmo), and plr
            //    must immediately rebind to the respawned player while old corpse exists AND after corpse disposal,
            //    and a refilled starting magazine must clear stale empty-chamber flags so the rifle fires normally.
            Give("PB_HighCalMag", 90);
            rt.TickUi();

            var sb = rt.StatusBarObject!;
            var fPrimary = sb.Class.FindField("Primary")!;
            var fSecondary = sb.Class.FindField("Secondary")!;
            var fLeft = sb.Class.FindField("Left")!;
            var fPlr = sb.Class.FindField("plr")!;

            var oldPlayer = world.Player;
            var newPlayer = world.RespawnPlayer(oldPlayer)!;
            newPlayer.Health = 500;
            for (int t = 0; t < 15; t++) { newPlayer.Health = 500; world.Tick(); }

            (sb.GetScriptField(fPlr).RefVal as ZScriptObject)?.NativeHost.Should().BeSameAs(newPlayer,
                "PB_Hud.plr must rebind to respawned player immediately");
            var newDmr = newPlayer.Inventory.Weapons.GetWeapon("PB_DMR")!;
            var newDmrObj = rt.WrapWeapon(newDmr)!;
            newDmrObj.GetScriptField(fChamber).AsBool().Should().BeFalse(
                "respawned PB_DMR with refilled DMRAmmo=31 must clear stale chamberEmpty from dead player");
            newDmrObj.GetScriptField(fLeftChamber).AsBool().Should().BeFalse(
                "respawned PB_DMR with refilled LeftDMRAmmo=31 must clear stale leftChamberEmpty from dead player");

            // Dispose the old corpse (corpse-queue eviction) and verify PB_Hud still reports live 90 / 31 / 31 (never 0 / 0 / 31).
            world.EntityManager.Destroy(oldPlayer);
            newPlayer.Health = 500;
            world.Tick();

            ((sb.GetScriptField(fPrimary).RefVal as ZScriptObject)?.NativeHost as ZScriptPlayerAmmoProxy)?.Amount.Should().Be(90,
                "PB_Hud Primary (PB_HighCalMag) must not drop to 0 after pre-respawn corpse is disposed");
            ((sb.GetScriptField(fSecondary).RefVal as ZScriptObject)?.NativeHost as ZScriptPlayerAmmoProxy)?.Amount.Should().Be(31,
                "PB_Hud Secondary (DMRAmmo) must not drop to 0 after pre-respawn corpse is disposed");
            var leftHost = (sb.GetScriptField(fLeft).RefVal as ZScriptObject)?.NativeHost;
            int leftAmt = leftHost is ZScriptAttachedInventory att ? att.Amount : (leftHost as ZScriptPlayerAmmoProxy)?.Amount ?? -1;
            leftAmt.Should().Be(31);
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality player death and Solo-Net Use-respawn with active overlays produces zero ZScript aborts")]
    public void ProjectBrutality_PlayerDeathAndRespawnWithActiveOverlaysHasZeroZScriptAborts()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        var memTarget = new MemoryTarget("pb_death_diag") { Layout = "${level}|${message}" };
        var rule = new LoggingRule("*", LogLevel.Error, memTarget);
        LogManager.Configuration ??= new LoggingConfiguration();
        LogManager.Configuration.AddTarget(memTarget);
        LogManager.Configuration.LoggingRules.Add(rule);
        LogManager.ReconfigExistingLoggers();

        try
        {
            world!.Config.Game.SoloNet.Set(true);
            // Rebuild world with SoloNet = true using the cached archives so m_worldType == Cooperative
            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var outputMap = SharedModTestCache.GetOrBuildMap(archives, "MAP01");
            var soloConfig = WorldAllocator.CreateConfig();
            soloConfig.Game.SoloNet.Set(true);
            world.Dispose();
            world = null;
            using var gd = new GlobalData();
            using var soloWorld = WorldLayer.CreateWorldGeometry(gd, soloConfig, new MockAudioSystem(), archives, new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(12345), unitTest: true)!;
            soloWorld.Start(null);
            soloWorld.Finalize(true);

            var rt = soloWorld.ZScriptRuntime!;
            var player = soloWorld.Player;
            var dmrDef = soloWorld.EntityManager.DefinitionComposer.GetByName("PB_DMR")!;
            rt.GiveScriptInventory(player, "PB_DMR", 1);
            player.GiveWeapon(dmrDef, giveDefaultAmmo: true, autoSwitch: true);
            for (int t = 0; t < 40; t++)
            {
                player.Health = 100;
                soloWorld.Tick();
            }

            // Kill player with Revenant melee punch and let FirstPersonLegs enter FirstPersonLegsCrouch (__state_115)
            rt.TakeScriptInventory(player, "PB_NoEffectInvul", 99);
            player.Inventory.Remove("PB_NoEffectInvul", 99);
            var revDef = soloWorld.EntityManager.DefinitionComposer.GetByName("PB_Revenant")!;
            var rev = soloWorld.EntityManager.Create(revDef, player.Position + new Vec3D(32, 0, 0), 0, 0, 0, default, initSpawn: true)!;
            player.Armor = 0;
            player.Health = 10;
            soloWorld.DamageEntity(player, rev, 15, DamageType.Normal, customDamageType: "RVFT");
            player.IsDead().Should().BeTrue();

            for (int t = 0; t < 15; t++)
                soloWorld.Tick();

            // Press Use while dead in Solo-Net to respawn inside TickPlayers()
            player.TickCommand.Add(TickCommands.Use);
            soloWorld.Tick();
            var newPlayer = soloWorld.Player;
            newPlayer.Should().NotBeSameAs(player, "pressing Use while dead in Solo-Net must respawn the player");
            player.Weapon.Should().BeNull("replaced corpse must detach Weapon on Solo-Net respawn");
            player.AnimationWeapon.Should().BeNull("replaced corpse must detach AnimationWeapon on Solo-Net respawn");

            for (int t = 0; t < 20; t++)
            {
                newPlayer.Health = 100;
                soloWorld.Tick();
            }

            newPlayer.AnimationWeapon.Should().NotBeNull("respawned player must bring up their active PB weapon");
            newPlayer.AnimationWeapon!.Overlays.Should().ContainKey(-1000, "respawned PB weapon must keep FirstPersonLegs overlay active");

            memTarget.Logs.Should().BeEmpty("dying and pressing Use to respawn in Solo-Net must not trigger ZScript VM aborts");
        }
        finally
        {
            LogManager.Configuration?.LoggingRules.Remove(rule);
            LogManager.Configuration?.RemoveTarget("pb_death_diag");
            LogManager.ReconfigExistingLoggers();
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality EnemyNail expires, PB_Afrit plasma corpse falls, Possessed imps unfreeze sprite, and PB_EmptyBrass resolves CAS3")]
    public void ProjectBrutality_EnemyNailAfritPossessionAndCasingSpritesWorkCorrectly()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var origin = world!.Player.Position;
            world.Player.Health = 99999;

            // 1. EnemyNail embedded in a wall/blocked spot must decrement USER_LIFETIME and fade out cleanly
            var nailDef = world.EntityManager.DefinitionComposer.GetByName("EnemyNail")!;
            var nail = world.EntityManager.Create(nailDef, new Vec3D(origin.X + 32, origin.Y, origin.Z + 32), 0, 0, 0, default, initSpawn: true)!;
            nail.FrameState.SetState(nail, nailDef, "Death");
            nail.GetUserVar("USER_LIFETIME").Should().Be(10.0);
            for (int t = 0; t < 240; t++)
            {
                world.Player.Health = 99999;
                world.Tick();
                if (nail.IsDisposed)
                    break;
            }
            nail.IsDisposed.Should().BeTrue("EnemyNail must decrement USER_LIFETIME and fade out instead of hanging mid-air forever");

            // 2. PB_Afrit (+DONTFALL +NOGRAVITY +FLOAT) killed by Plasma damage must run bNoGravity = False and fall to the floor
            var afritDef = world.EntityManager.DefinitionComposer.GetByName("PB_Afrit")!;
            var afrit = world.EntityManager.Create(afritDef, new Vec3D(origin.X + 80, origin.Y, origin.Z + 72), 0, 0, 0, default, initSpawn: true)!;
            afrit.Flags.NoGravity().Should().BeTrue();
            world.DamageEntity(afrit, world.Player, 5000, DamageType.Normal, customDamageType: "Plasma");
            afrit.IsDead().Should().BeTrue();
            afrit.Flags.NoGravity().Should().BeFalse("PB_Afrit Death.Plasma bNoGravity = False must clear NoGravity");
            afrit.Flags.Float().Should().BeFalse("PB_Afrit Death.Plasma bFloat = False must clear Float");
            for (int t = 0; t < 50; t++)
            {
                world.Player.Health = 99999;
                world.Tick();
            }
            afrit.OnGround.Should().BeTrue("PB_Afrit killed by Plasma must fall to the ground instead of hovering mid-air");
            afrit.Position.Z.Should().BeApproximately(afrit.Sector.Floor.Z, 0.5);

            // 3. DNImpVariant1 and PB_Imp1 entering Possession ("####" "#" 35) must clear ScriptSpriteIndex/ScriptFrame upon leaving
            foreach (string impName in new[] { "DNImpVariant1", "PB_Imp1" })
            {
                var impDef = world.EntityManager.DefinitionComposer.GetByName(impName)!;
                var imp = world.EntityManager.Create(impDef, new Vec3D(origin.X + 128, origin.Y, origin.Z), 0, 0, 0, default, initSpawn: true)!;
                imp.FrameState.SetState(imp, impDef, "Possession");
                for (int t = 0; t < 48; t++)
                {
                    world.Player.Health = 99999;
                    world.Tick();
                }
                imp.ScriptSpriteIndex.Should().Be(-1, $"{impName} must clear ScriptSpriteIndex after leaving Possession \"####\" \"#\"");
                imp.ScriptFrame.Should().Be(-1, $"{impName} must clear ScriptFrame after leaving Possession \"####\" \"#\"");
            }

            // 4. PB_EmptyBrass must resolve PB_CasingBase.CasingSprite 'CAS3' to sprite name "CAS3" (not numeric Name ID)
            var brassDef = world.EntityManager.DefinitionComposer.GetByName("PB_EmptyBrass")!;
            var brass = world.EntityManager.Create(brassDef, new Vec3D(origin.X + 64, origin.Y, origin.Z + 16), 0, 0, 0, default, initSpawn: true)!;
            brass.ScriptSpriteIndex.Should().BeGreaterThanOrEqualTo(0);
            world.ArchiveCollection.EntityFrameTable.GetSpriteName(brass.ScriptSpriteIndex)
                .Should().Be("CAS3", "PB_EmptyBrass must coerce Name literal 'CAS3' property default to string \"CAS3\"");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality PB_BarrelHeatSmoke terminates cleanly, savegame serializes without Infinity errors, and dropped miniguns pick up for ammo in Solo-Net")]
    public void ProjectBrutality_BarrelHeatSmokeTerminatesSaveGameSerializesAndDroppedMinigunsGiveAmmoInSoloNet()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var outputMap = SharedModTestCache.GetOrBuildMap(archives, "MAP01");
            var soloConfig = WorldAllocator.CreateConfig();
            soloConfig.Game.SoloNet.Set(true);
            world!.Dispose();
            world = null;

            using var gd = new GlobalData();
            using var soloWorld = WorldLayer.CreateWorldGeometry(gd, soloConfig, new MockAudioSystem(), archives, new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(12345), unitTest: true)!;
            soloWorld.Start(null);
            soloWorld.Finalize(true);
            soloWorld.WorldType.Should().Be(WorldType.Cooperative);

            var player = soloWorld.Player;
            var origin = player.Position;

            // 1. PB_BarrelHeatSmoke must terminate via A_FadeOut instead of stalling at subnormal alpha (~3e-45) and growing scale to +Infinity
            var smokeDef = soloWorld.EntityManager.DefinitionComposer.GetByName("PB_BarrelHeatSmoke")!;
            var smoke = soloWorld.EntityManager.Create(smokeDef, origin + new Vec3D(32, 0, 32), 0, 0, 0, default, initSpawn: false)!;
            if (smoke.ScriptInstance != null && smoke.ScriptInstance.Class.FindField("fadeSpeed") is { } fsField)
                smoke.ScriptInstance.SetScriptField(fsField, ZScriptValue.FromFloat(0.4));
            for (int t = 0; t < 140 && !smoke.IsDisposed; t++)
            {
                player.Health = 99999;
                soloWorld.Tick();
            }
            smoke.IsDisposed.Should().BeTrue("PB_BarrelHeatSmoke must fade out and dispose rather than leaking forever and overflowing Scale to Infinity");

            // Simulate a legacy save entity already stuck at subnormal Alpha = 3e-45 and huge Scale = 1e67
            var stuckSmoke = soloWorld.EntityManager.Create(smokeDef, origin + new Vec3D(40, 0, 32), 0, 0, 0, default, initSpawn: false)!;
            stuckSmoke.Alpha = 3e-45f;
            stuckSmoke.Scale = new Vec2D(1e67, 1e67);
            soloWorld.Tick();
            stuckSmoke.IsDisposed.Should().BeTrue("legacy subnormal-alpha PB_BarrelHeatSmoke loaded from a save must self-clean on the next tick");

            // Savegame WorldModel JSON serialization must succeed cleanly
            byte[] savedBytes = Helion.World.Save.SaveGame.SerializeWorldModel(soloWorld.ToWorldModel());
            savedBytes.Length.Should().BeGreaterThan(0);

            // 2. Player already owns PB_Minigun + MinigunUpgraded and has 0 PB_HighCalMag in Solo-Net (Cooperative)
            var minigunDef = soloWorld.EntityManager.DefinitionComposer.GetByName("PB_Minigun")!;
            player.GiveWeapon(minigunDef, giveDefaultAmmo: false, autoSwitch: false);
            soloWorld.GiveInventory(player, "MinigunUpgraded", 1);
            player.Inventory.Remove("PB_HighCalMag", 999);
            player.Inventory.Amount("PB_HighCalMag").Should().Be(0);

            // 2a. Commando drop (PB_ChaingunGuyDrop1 -> ZScript Spawn("PB_Minigun") + wpdp.ammogive1 = 15)
            var beforeDrop1Ids = new HashSet<int>();
            for (var e = soloWorld.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed) beforeDrop1Ids.Add(e.Id);
            var drop1Def = soloWorld.EntityManager.DefinitionComposer.GetByName("PB_ChaingunGuyDrop1")!;
            soloWorld.EntityManager.Create(drop1Def, origin + new Vec3D(64, 0, 0), 0, 0, 0, default, initSpawn: false, beforeInit: e => e.Flags.SetDropped());
            Helion.World.Entities.Entity? floorMinigun1 = null;
            for (var e = soloWorld.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed && !beforeDrop1Ids.Contains(e.Id) && e.Definition == minigunDef)
                    floorMinigun1 = e;
            floorMinigun1.Should().NotBeNull("PB_ChaingunGuyDrop1 must spawn a floor PB_Minigun");
            floorMinigun1!.Flags.Dropped().Should().BeTrue("PB_Minigun spawned by PB_ChaingunGuyDrop1 must be marked Dropped so Solo-Net picks it up");
            floorMinigun1.ScriptWeaponAmmoGive1.Should().Be(15, "PB_ChaingunGuyDrop1 must scale dropped PB_Minigun AmmoGive1 to 15");
            soloWorld.ShouldItemStay(floorMinigun1).Should().BeFalse();
            soloWorld.PerformItemPickup(player, floorMinigun1);
            floorMinigun1.IsDisposed.Should().BeTrue("dropped PB_Minigun must be consumed on pickup in Solo-Net");
            player.Inventory.Amount("PB_HighCalMag").Should().Be(15, "picking up PB_ChaingunGuyDrop1 PB_Minigun must add 15 High Caliber Rounds");

            // 2b. NailgunMajor / HelmetCommando drop (DropedMinigun -> DECORATE A_SpawnItemEx("PB_Minigun", ...))
            var beforeDrop2Ids = new HashSet<int>();
            for (var e = soloWorld.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed) beforeDrop2Ids.Add(e.Id);
            var dropedMgDef = soloWorld.EntityManager.DefinitionComposer.GetByName("DropedMinigun")!;
            soloWorld.EntityManager.Create(dropedMgDef, origin + new Vec3D(80, 0, 0), 0, 0, 0, default, initSpawn: false, beforeInit: e => e.Flags.SetDropped());
            for (int t = 0; t < 6; t++)
            {
                player.Health = 99999;
                soloWorld.Tick();
            }
            Helion.World.Entities.Entity? floorMinigun2 = null;
            for (var e = soloWorld.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed && !beforeDrop2Ids.Contains(e.Id) && e.Definition == minigunDef)
                    floorMinigun2 = e;
            floorMinigun2.Should().NotBeNull("DropedMinigun must spawn a floor PB_Minigun");
            floorMinigun2!.Flags.Dropped().Should().BeTrue("PB_Minigun spawned by DropedMinigun must be marked Dropped so Solo-Net picks it up");
            soloWorld.ShouldItemStay(floorMinigun2).Should().BeFalse();
            soloWorld.PerformItemPickup(player, floorMinigun2);
            floorMinigun2.IsDisposed.Should().BeTrue("DropedMinigun PB_Minigun must be consumed on pickup in Solo-Net");
            player.Inventory.Amount("PB_HighCalMag").Should().Be(45, "picking up DropedMinigun PB_Minigun must add 30 High Caliber Rounds");

            // 2c. PB_MinigunUpgrade on the floor must also pick up and grant 30 High Caliber Rounds when already upgraded
            var upgradeDef = soloWorld.EntityManager.DefinitionComposer.GetByName("PB_MinigunUpgrade")!;
            var floorUpgrade = soloWorld.EntityManager.Create(upgradeDef, origin + new Vec3D(96, 0, 0), 0, 0, 0, default, initSpawn: false)!;
            soloWorld.PerformItemPickup(player, floorUpgrade);
            floorUpgrade.IsDisposed.Should().BeTrue("PB_MinigunUpgrade must pick up when ammo is below capacity");
            player.Inventory.Amount("PB_HighCalMag").Should().Be(75, "picking up PB_MinigunUpgrade must add 30 High Caliber Rounds");

            // 2d. Map-placed PBChaingunSpawner (initSpawn: true) must keep bDropped = false on the spawned map weapon
            var spawnerDef = soloWorld.EntityManager.DefinitionComposer.GetByName("PBChaingunSpawner")!;
            var existingIds = new HashSet<int>();
            for (var e = soloWorld.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed) existingIds.Add(e.Id);
            soloWorld.EntityManager.Create(spawnerDef, origin + new Vec3D(128, 0, 0), 0, 0, 0, default, initSpawn: true);
            for (int t = 0; t < 4; t++)
            {
                player.Health = 99999;
                soloWorld.Tick();
            }
            Helion.World.Entities.Entity? mapSpawnedPickup = null;
            for (var e = soloWorld.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed && !existingIds.Contains(e.Id) && e.Definition.IsInventory)
                    mapSpawnedPickup = e;
            mapSpawnedPickup.Should().NotBeNull("map-placed PBChaingunSpawner must spawn a weapon/upgrade pickup");
            mapSpawnedPickup!.Flags.Dropped().Should().BeFalse("map-placed PBChaingunSpawner must preserve bDropped = false via PB_SpawnerBase");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality CyberStomp exploding many DeadDarkImp_NoArm corpses with a full 1024-gib NashGore queue produces zero VM aborts")]
    public void ProjectBrutality_CyberStompOverManyCorpsesWithFullGoreQueueProducesZeroVmAborts()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        var memTarget = new MemoryTarget("pb_cyberstomp_diag") { Layout = "${level}|${message}" };
        var rule = new LoggingRule("*", LogLevel.Error, memTarget);
        LogManager.Configuration ??= new LoggingConfiguration();
        LogManager.Configuration.AddTarget(memTarget);
        LogManager.Configuration.LoggingRules.Add(rule);
        LogManager.ReconfigExistingLoggers();

        try
        {
            var origin = world!.Player.Position;
            world.Player.Health = 99999;

            // Fill STAT_NashGore_Gore up to the default nashgore_maxgore (1024) cap
            var gibDef = world.EntityManager.DefinitionComposer.GetByName("PB_XDeath1")!;
            for (int i = 0; i < 1024; i++)
                world.EntityManager.Create(gibDef, origin + new Vec3D(256, 0, 0), 0, 0, 0, default, initSpawn: false);

            // Spawn 15 DeadDarkImp_NoArm corpses clustered together and detonate a CyberStomp on top of them
            var corpseDef = world.EntityManager.DefinitionComposer.GetByName("DeadDarkImp_NoArm")!;
            for (int i = 0; i < 15; i++)
                world.EntityManager.Create(corpseDef, origin + new Vec3D(64 + (i % 5) * 4, (i / 5) * 4, 0), 0, 0, 0, default, initSpawn: false);

            var stompDef = world.EntityManager.DefinitionComposer.GetByName("CyberStomp")!;
            world.EntityManager.Create(stompDef, origin + new Vec3D(68, 4, 8), 0, 0, 0, default, initSpawn: false);
            for (int t = 0; t < 10; t++)
            {
                world.Player.Health = 99999;
                world.Tick();
            }

            memTarget.Logs.Should().BeEmpty("CyberStomp A_Explode gibbing 15 DeadDarkImp_NoArm corpses with a full 1024-gib QueueGore must produce zero VM aborts");
        }
        finally
        {
            LogManager.Configuration?.LoggingRules.Remove(rule);
            LogManager.Configuration?.RemoveTarget("pb_cyberstomp_diag");
            LogManager.ReconfigExistingLoggers();
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality throwing stacked and final PB_Axe keeps ScriptInstance alive and allows weapon switching")]
    public void ProjectBrutality_ThrowLastFireAxeAllowsWeaponSwitching()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        var memTarget = new MemoryTarget("pb_axe_throw") { Layout = "${level}|${message}" };
        var rule = new LoggingRule("*", LogLevel.Error, memTarget);
        LogManager.Configuration ??= new LoggingConfiguration();
        LogManager.Configuration.AddTarget(memTarget);
        LogManager.Configuration.LoggingRules.Add(rule);
        LogManager.ReconfigExistingLoggers();

        try
        {
            var plr = world!.Player;
            plr.Health = 99999;

            var axeDef = world.EntityManager.DefinitionComposer.GetByExactName("PB_Axe")!;
            var quadDef = world.EntityManager.DefinitionComposer.GetByExactName("PB_QuadSG")!;
            axeDef.Should().NotBeNull();
            quadDef.Should().NotBeNull();

            // Skip PB's MAP01 helmet intro sequence so weapon switching is immediately active
            var introDef = world.EntityManager.DefinitionComposer.GetByExactName("IntroductionSequence");
            if (introDef != null)
                plr.Inventory.SetOrAddExact(introDef, 1);

            // Pick up 2 PB_Axe copies via PerformItemPickup so PB_Axe is tracked in ScriptInventory (matching live gameplay)
            var floorAxe1 = world.EntityManager.Create(axeDef, plr.Position, 0, 0, 0, default, initSpawn: false)!;
            var floorAxe2 = world.EntityManager.Create(axeDef, plr.Position, 0, 0, 0, default, initSpawn: false)!;
            world.PerformItemPickup(plr, floorAxe1);
            world.PerformItemPickup(plr, floorAxe2);
            plr.GiveWeapon(quadDef, giveDefaultAmmo: true, autoSwitch: false, amount: 1);

            var axeWep = plr.Inventory.Weapons.GetWeapon("PB_Axe")!;
            var quadWep = plr.Inventory.Weapons.GetWeapon("PB_QuadSG")!;
            axeWep.Amount.Should().Be(2);
            var axeObj = world.ZScriptRuntime!.WrapWeapon(axeWep)!;
            if (plr.ScriptInventory == null || !plr.ScriptInventory.Contains(axeObj))
                world.ZScriptRuntime.RestoreAttachedInventory(plr, axeObj);

            // Wait for starting weapon to finish raising, then switch to PB_Axe
            for (int t = 0; t < 200; t++)
            {
                plr.Health = 99999;
                world.Tick();
                if (plr.Weapon != null && plr.Weapon.ReadyState)
                    break;
            }
            plr.ChangeWeapon(axeWep);
            for (int t = 0; t < 200; t++)
            {
                plr.Health = 99999;
                world.Tick();
                if (ReferenceEquals(plr.Weapon, axeWep) && axeWep.ReadyState)
                    break;
            }
            plr.Weapon.Should().BeSameAs(axeWep);
            axeWep.ReadyState.Should().BeTrue();

            void ThrowOneAxe()
            {
                for (int t = 0; t < 20; t++)
                {
                    plr.Health = 99999;
                    plr.TickCommand.Add(Helion.World.Entities.Players.TickCommands.AltAttack);
                    world.Tick();
                    plr.TickCommand.Clear();
                }
                for (int t = 0; t < 50; t++)
                {
                    plr.Health = 99999;
                    world.Tick();
                    if (plr.Weapon != null && plr.Weapon.ReadyState)
                        break;
                }
            }

            // 1. Throw first of 2 axes (Amount 2 -> 1): must NOT destroy PB_Axe.ScriptInstance or freeze on Ready/PB_RespectIfNeeded
            ThrowOneAxe();
            plr.Inventory.Weapons.OwnsWeapon(axeDef).Should().BeTrue("one PB_Axe copy should remain after throwing 1 of 2");
            axeWep.Amount.Should().Be(1);
            axeWep.ScriptInstance.Should().NotBeNull();
            axeWep.ScriptInstance!.IsDestroyed.Should().BeFalse("throwing 1 of 2 stacked PB_Axe copies must keep ScriptInstance alive");
            plr.Weapon.Should().BeSameAs(axeWep);
            axeWep.ReadyState.Should().BeTrue("remaining PB_Axe must reach ReadyToFire without freezing on PB_RespectIfNeeded");

            // Switching away and back with 1 axe remaining must work cleanly
            plr.ChangeWeapon(quadWep);
            for (int t = 0; t < 120; t++)
            {
                plr.Health = 99999;
                world.Tick();
                if (ReferenceEquals(plr.Weapon, quadWep) && quadWep.ReadyState)
                    break;
            }
            plr.Weapon.Should().BeSameAs(quadWep);
            quadWep.ReadyState.Should().BeTrue();

            plr.ChangeWeapon(axeWep);
            for (int t = 0; t < 120; t++)
            {
                plr.Health = 99999;
                world.Tick();
                if (ReferenceEquals(plr.Weapon, axeWep) && axeWep.ReadyState)
                    break;
            }
            plr.Weapon.Should().BeSameAs(axeWep);
            axeWep.ReadyState.Should().BeTrue();

            // 2. Throw final axe (Amount 1 -> 0): must remove PB_Axe, select PB_Fists, and allow switching to PB_QuadSG
            ThrowOneAxe();
            plr.Inventory.Weapons.OwnsWeapon(axeDef).Should().BeFalse("throwing the last PB_Axe must remove PB_Axe from inventory");
            plr.Weapon.Should().NotBeNull();
            plr.Weapon!.Definition.Name.Should().Be("PB_Fists");
            plr.Weapon.ReadyState.Should().BeTrue();

            plr.ChangeWeapon(quadWep);
            for (int t = 0; t < 120; t++)
            {
                plr.Health = 99999;
                world.Tick();
                if (ReferenceEquals(plr.Weapon, quadWep) && quadWep.ReadyState)
                    break;
            }
            plr.Weapon.Should().BeSameAs(quadWep);
            quadWep.ReadyState.Should().BeTrue();
            memTarget.Logs.Should().BeEmpty();
        }
        finally
        {
            LogManager.Configuration?.LoggingRules.Remove(rule);
            LogManager.Configuration?.RemoveTarget("pb_axe_throw");
            LogManager.ReconfigExistingLoggers();
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: PuffXDeathOnNoBlood compat option preserves strict GZDoom default and enables Juggernaut homing lock-on")]
    public void ProjectBrutality_PuffXDeathOnNoBloodCompatAndGZDoomParity()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var player = world!.Player;
            var composer = world.EntityManager.DefinitionComposer;

            // Default must remain strictly GZDoom-accurate (Off)
            world.Config.Compatibility.PuffXDeathOnNoBlood.Value.Should().Be(Helion.Util.Configs.Components.CompatSetting.False);
            WorldStatic.PuffXDeathOnNoBlood.Should().BeFalse();

            player.Inventory.Remove("sae_extcam", 99);

            var rlDef = composer.GetByName("PB_RocketLauncher")!;
            var ammoDef = composer.GetByName("RocketAmmo")!;
            var roundsDef = composer.GetByName("RocketRounds")!;
            var homingDef = composer.GetByName("RocketLauncher_Homing")!;
            var juggDef = composer.GetByName("PB_Juggernaut")!;
            var unmakerPuffDef = composer.GetByName("UnmakerOverchargePuff")!;
            var lockOnPuffDef = composer.GetByName("LockOnPuff")!;
            rlDef.Should().NotBeNull();
            juggDef.Should().NotBeNull();
            unmakerPuffDef.Should().NotBeNull();
            unmakerPuffDef.CrashState.Should().NotBeNull();
            unmakerPuffDef.XDeathState.Should().NotBeNull();
            lockOnPuffDef.Should().NotBeNull();
            lockOnPuffDef.XDeathState.Should().NotBeNull();

            player.GiveItem(ammoDef, null, amount: 20);
            player.GiveItem(roundsDef, null, amount: 6);
            player.GiveItem(rlDef, null);
            player.Inventory.Remove("RocketLauncher_Standard", 99);
            player.Inventory.Remove("RocketLauncher_Laser", 99);
            player.GiveItem(homingDef, null, amount: 1);

            var rl = player.Inventory.Weapons.GetWeapon("PB_RocketLauncher")!;
            player.Weapon = rl;
            player.AnimationWeapon = rl;
            player.PendingWeapon = null;
            rl.FrameState.SetState(player, rl.Definition, "WeaponSpecial");
            for (int t = 0; t < 30; t++)
            {
                player.Health = 99999;
                player.TickCommand = new TickCommand();
                world.Tick();
            }

            // Spawn PB_Juggernaut (+NOBLOOD inherited from PB_Mastermind) in clear sight in front of the player
            double aimAngle = player.AngleRadians;
            var targetPos = player.Position + new Vec3D(Math.Cos(aimAngle) * 320.0, Math.Sin(aimAngle) * 320.0, 0);
            var jugg = world.EntityManager.Create(juggDef, targetPos, 0, aimAngle + Math.PI, 0, default)!;
            jugg.Should().NotBeNull();
            jugg.Flags.NoBlood().Should().BeTrue("PB_Juggernaut inherits +NOBLOOD from PB_Mastermind");
            int initialHealth = jugg.Health;

            void AimAt(Helion.World.Entities.Entity target, double yawOffsetRad = 0.0)
            {
                double dx = target.Position.X - player.Position.X;
                double dy = target.Position.Y - player.Position.Y;
                double dist2d = Math.Sqrt(dx * dx + dy * dy);
                double dz = (target.Position.Z + target.Height * 0.5) - (player.Position.Z + player.ViewHeight);
                player.AngleRadians = Math.Atan2(dy, dx) + yawOffsetRad;
                player.PitchRadians = Math.Atan2(dz, dist2d);
            }

            // 1. Verify GZDoom Crash/Spawn puff parity on UnmakerOverchargePuff (no +PUFFONACTORS) via real FireHitscan
            int lastIdBeforeWallPuff = world.EntityManager.Head?.Id ?? 0;
            world.FireHitscan(player, aimAngle + Math.PI, 0.0, 2048.0, 0, customPuff: unmakerPuffDef, noRandomPuffZ: true);
            Helion.World.Entities.Entity? wallPuff = null;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Id > lastIdBeforeWallPuff && e.Definition.Name.Equals("UnmakerOverchargePuff", StringComparison.OrdinalIgnoreCase))
                {
                    wallPuff = e;
                    break;
                }
            }
            wallPuff.Should().NotBeNull();
            wallPuff!.FrameState.FrameIndex.Should().Be(unmakerPuffDef.CrashState!.Value,
                "wall hit (!(flags & PF_HITTHING)) must enter Crash state matching GZDoom P_SpawnPuff");

            AimAt(jugg);
            int lastIdBeforeNoBloodPuff = wallPuff.Id;
            world.FireHitscan(player, player.AngleRadians, player.PitchRadians, 2048.0, 0, customPuff: unmakerPuffDef, noRandomPuffZ: true);
            Helion.World.Entities.Entity? noBloodPuff = null;
            bool sawXDeathCrater = false;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Id <= lastIdBeforeNoBloodPuff)
                    continue;
                if (e.Definition.Name.Equals("UnmakerOverchargePuff", StringComparison.OrdinalIgnoreCase))
                    noBloodPuff = e;
                if (e.Definition.Name.Equals("DetectFloorCraterSmall", StringComparison.OrdinalIgnoreCase))
                    sawXDeathCrater = true;
            }
            noBloodPuff.Should().NotBeNull();
            noBloodPuff!.FrameState.FrameIndex.Should().NotBe(unmakerPuffDef.CrashState!.Value,
                "hitting a +NOBLOOD actor sets PF_HITTHING and must NOT enter Crash");
            sawXDeathCrater.Should().BeFalse(
                "hitting a +NOBLOOD actor does not set PF_HITTHINGBLEED and must stay in Spawn (not XDeath)");

            // 2. Strict GZDoom default (PuffXDeathOnNoBlood = Off): LockOnPuff/LockOnPuff_Painted_1 stay in Spawn on PB_Juggernaut
            bool sawIndicatorDefault = false;
            for (int t = 0; t < 8; t++)
            {
                player.Health = 99999;
                AimAt(jugg);
                player.TickCommand = new TickCommand();
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnIndicator", StringComparison.OrdinalIgnoreCase))
                        sawIndicatorDefault = true;
                }
            }
            sawIndicatorDefault.Should().BeFalse("with PuffXDeathOnNoBlood=Off (strict GZDoom), LockOnPuff must not enter XDeath on +NOBLOOD PB_Juggernaut");

            AimAt(jugg);
            var altDefault = new TickCommand();
            altDefault.Add(TickCommands.AltAttack);
            player.TickCommand = altDefault;
            world.Tick();
            bool sawPaintedDefault = false;
            for (int t = 0; t < 6; t++)
            {
                player.Health = 99999;
                AimAt(jugg);
                player.TickCommand = new TickCommand();
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnIndicator_Painted_1", StringComparison.OrdinalIgnoreCase))
                        sawPaintedDefault = true;
                }
            }
            sawPaintedDefault.Should().BeFalse("with PuffXDeathOnNoBlood=Off (strict GZDoom), LockOnPuff_Painted_1 must not paint +NOBLOOD PB_Juggernaut");

            // Reset any counter from the unpainted AltFire and enable PuffXDeathOnNoBlood live
            player.Inventory.Remove("RocketLauncher_LockOnTargets", 99);
            world.Config.Compatibility.PuffXDeathOnNoBlood.Set(Helion.Util.Configs.Components.CompatSetting.True, writeToConfig: false);
            WorldStatic.PuffXDeathOnNoBlood.Should().BeTrue("enabling PuffXDeathOnNoBlood must update WorldStatic live");

            // Wall hit with LockOnPuff must still NOT enter XDeath even when PuffXDeathOnNoBlood is On
            int lastIdBeforeLockWall = world.EntityManager.Head?.Id ?? 0;
            world.FireHitscan(player, aimAngle + Math.PI, 0.0, 2048.0, 0, customPuff: lockOnPuffDef, noRandomPuffZ: true);
            Helion.World.Entities.Entity? lockWallPuff = null;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Id > lastIdBeforeLockWall && e.Definition.Name.Equals("LockOnPuff", StringComparison.OrdinalIgnoreCase))
                {
                    lockWallPuff = e;
                    break;
                }
            }
            lockWallPuff.Should().NotBeNull();
            lockWallPuff!.FrameState.FrameIndex.Should().NotBe(lockOnPuffDef.XDeathState!.Value,
                "PuffXDeathOnNoBlood must never trigger XDeath on wall hits");

            // Non-+PUFFONACTORS puff (UnmakerOverchargePuff) on +NOBLOOD actor must still stay out of XDeath
            AimAt(jugg);
            int lastIdBeforeUnmakerOn = lockWallPuff.Id;
            world.FireHitscan(player, player.AngleRadians, player.PitchRadians, 2048.0, 0, customPuff: unmakerPuffDef, noRandomPuffZ: true);
            Helion.World.Entities.Entity? unmakerOnPuff = null;
            bool sawXDeathCraterWhenEnabled = false;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Id <= lastIdBeforeUnmakerOn)
                    continue;
                if (e.Definition.Name.Equals("UnmakerOverchargePuff", StringComparison.OrdinalIgnoreCase))
                    unmakerOnPuff = e;
                if (e.Definition.Name.Equals("DetectFloorCraterSmall", StringComparison.OrdinalIgnoreCase))
                    sawXDeathCraterWhenEnabled = true;
            }
            unmakerOnPuff.Should().NotBeNull();
            sawXDeathCraterWhenEnabled.Should().BeFalse(
                "PuffXDeathOnNoBlood only applies to +PUFFONACTORS puffs");

            // 3. With PuffXDeathOnNoBlood = On: aiming paints LockOnIndicator and AltFire paints LockOnIndicator_Painted_1 on PB_Juggernaut
            bool sawIndicatorEnabled = false;
            for (int t = 0; t < 8; t++)
            {
                player.Health = 99999;
                AimAt(jugg);
                player.TickCommand = new TickCommand();
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnIndicator", StringComparison.OrdinalIgnoreCase))
                        sawIndicatorEnabled = true;
                }
            }
            sawIndicatorEnabled.Should().BeTrue("with PuffXDeathOnNoBlood=On, aiming at PB_Juggernaut must spawn LockOnIndicator");

            AimAt(jugg);
            var altEnabled = new TickCommand();
            altEnabled.Add(TickCommands.AltAttack);
            player.TickCommand = altEnabled;
            world.Tick();

            Helion.World.Entities.Entity? paintedIndicator = null;
            for (int t = 0; t < 8; t++)
            {
                player.Health = 99999;
                AimAt(jugg);
                player.TickCommand = new TickCommand();
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LockOnIndicator_Painted_1", StringComparison.OrdinalIgnoreCase))
                        paintedIndicator = e;
                }
            }
            paintedIndicator.Should().NotBeNull("with PuffXDeathOnNoBlood=On, AltFire must spawn LockOnIndicator_Painted_1 on PB_Juggernaut");
            paintedIndicator!.Master().Should().BeSameAs(jugg);

            // Fire homing rocket while aiming slightly off-center (25 deg) so homing steering is exercised
            int healthBeforeRocket = jugg.Health;
            bool sawHomingRocket = false;
            for (int t = 0; t < 45; t++)
            {
                player.Health = 99999;
                AimAt(jugg, yawOffsetRad: 0.44);
                var cmd = new TickCommand();
                if (t < 2)
                    cmd.Add(TickCommands.Attack);
                player.TickCommand = cmd;
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("PB_HomingRocket_1", StringComparison.OrdinalIgnoreCase))
                        sawHomingRocket = true;
                }
            }
            sawHomingRocket.Should().BeTrue("pressing Fire with a painted PB_Juggernaut must launch PB_HomingRocket_1");
            jugg.Health.Should().BeLessThan(healthBeforeRocket,
                "PB_HomingRocket_1 must steer into and damage the painted PB_Juggernaut");
        }
        finally
        {
            world?.Config.Compatibility.PuffXDeathOnNoBlood.Set(Helion.Util.Configs.Components.CompatSetting.False, writeToConfig: false);
            WorldStatic.PuffXDeathOnNoBlood = false;
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: PB_Railgun fires multiple shots unscoped and scoped after its 41-tic PowerRailCoolDown expires, and recovers legacy saves with stuck PowerRailgunCoolDown")]
    public void ProjectBrutality_RailgunFiresMultipleShotsAfterCooldownAndRecoversOrphanedSave()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        SinglePlayerWorld? reloadedWorld = null;
        try
        {
            var w = world!;
            var player = w.Player;
            var rt = w.ZScriptRuntime!;
            var composer = w.EntityManager.DefinitionComposer;

            player.Inventory.Remove("sae_extcam", 99);
            player.Health = 99999;

            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Railgun")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Cell")!, null, amount: 200, pickupFlash: false);
            player.GiveItem(composer.GetByName("RailgunAmmo")!, null, amount: 60, pickupFlash: false);

            var railgun = player.Inventory.Weapons.GetWeapon("PB_Railgun")!;
            railgun.Should().NotBeNull();
            player.Weapon = railgun;
            player.AnimationWeapon = railgun;
            player.PendingWeapon = null;
            railgun.FrameState.SetState(player, railgun.Definition, "Ready3", warn: false);

            for (int t = 0; t < 10; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                w.Tick();
            }

            player.Inventory.Amount("RailgunAmmo").Should().Be(60);

            // 1. Fire Shot 1 (unscoped Blue rail mode): must consume 12 RailgunAmmo and activate PowerRailCoolDown (41 tics).
            for (int t = 0; t < 4; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                if (t < 2)
                    player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
            }

            player.Inventory.Amount("RailgunAmmo").Should().Be(48, "Shot 1 must consume 12 RailgunAmmo");
            var cooldownPowerup = player.Inventory.Powerups.FirstOrDefault(
                p => p.PowerupDefinition.Name.Equals("PowerRailCoolDown", StringComparison.OrdinalIgnoreCase));
            cooldownPowerup.Should().NotBeNull("PowerRailgunCoolDown must activate ticking PowerRailCoolDown");
            cooldownPowerup!.PowerupType.Should().Be(PowerupType.None);
            cooldownPowerup.Ticks.Should().BeInRange(1, 41);
            rt.FindScriptInventory(player, "PowerRailCoolDown").Should().NotBeNull();

            // 2. Holding Attack mid-cooldown must NOT fire a second shot early.
            for (int t = 0; t < 15; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
            }
            player.Inventory.Amount("RailgunAmmo").Should().Be(48, "Railgun must stay gated during 41-tic cooldown");

            // 3. Finish cooldown (total > 41 tics since Shot 1): both PowerRailCoolDown and PowerRailgunCoolDown must clear.
            for (int t = 0; t < 35; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                w.Tick();
            }

            player.Inventory.CheckInventory("PowerRailCoolDown").Should().Be(0, "PowerRailCoolDown must expire after 41 tics");
            player.Inventory.CheckInventory("PowerRailgunCoolDown").Should().Be(0, "PowerRailgunCoolDown giver must clear when PowerRailCoolDown expires");
            rt.FindScriptInventory(player, "PowerRailCoolDown").Should().BeNull();
            rt.FindScriptInventory(player, "PowerRailgunCoolDown").Should().BeNull();

            // 4. Fire Shot 2 (unscoped): must succeed cleanly and consume another 12 RailgunAmmo (48 -> 36).
            for (int t = 0; t < 4; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                if (t < 2)
                    player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
            }
            player.Inventory.Amount("RailgunAmmo").Should().Be(36, "Shot 2 must fire after cooldown expires");

            for (int t = 0; t < 48; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                w.Tick();
            }
            player.Inventory.CheckInventory("PowerRailCoolDown").Should().Be(0);

            // 5. Enter scope (hold AltAttack) and fire Shot 3 + Shot 4 while scoped.
            for (int t = 0; t < 16; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.AltAttack);
                w.Tick();
            }
            player.Inventory.Amount("Zoomed").Should().Be(1);

            for (int t = 0; t < 4; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.AltAttack);
                if (t < 2)
                    player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
            }
            player.Inventory.Amount("RailgunAmmo").Should().Be(24, "Shot 3 (scoped) must consume 12 RailgunAmmo");

            for (int t = 0; t < 48; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.AltAttack);
                w.Tick();
            }
            player.Inventory.CheckInventory("PowerRailCoolDown").Should().Be(0);
            player.Inventory.CheckInventory("PowerRailgunCoolDown").Should().Be(0);

            for (int t = 0; t < 4; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.AltAttack);
                if (t < 2)
                    player.TickCommand.Add(TickCommands.Attack);
                w.Tick();
            }
            player.Inventory.Amount("RailgunAmmo").Should().Be(12, "Shot 4 (scoped) must fire after scoped cooldown expires");

            // 6. Simulate a legacy savegame with PowerRailgunCoolDown stuck in Items (and no active PowerRailCoolDown in Powerups).
            for (int t = 0; t < 50; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                w.Tick();
            }
            player.Inventory.CheckInventory("PowerRailgunCoolDown").Should().Be(0);

            var legacyModel = w.ToWorldModel();
            legacyModel.Players[0].Inventory.Powerups.RemoveAll(
                p => p.Name.Equals("PowerRailCoolDown", StringComparison.OrdinalIgnoreCase));
            legacyModel.Players[0].Inventory.Items.Add(new Helion.Models.InventoryItemModel
            {
                Name = "PowerRailgunCoolDown",
                Amount = 1
            });

            var config2 = WorldAllocator.CreateConfig();
            config2.Keys.SetInitialDefaultKeyBindings();
            var mapDef = archives!.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
            var map = SharedModTestCache.GetOrBuildMap(archives, "MAP01");

            using var gd2 = new GlobalData();
            reloadedWorld = WorldLayer.CreateWorldGeometry(gd2, config2, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, map, null, legacyModel, new DoomRandom(42), unitTest: true)!;
            reloadedWorld.Start(legacyModel);
            reloadedWorld.Finalize(false);

            var rPlayer = reloadedWorld.Player;
            rPlayer.Inventory.CheckInventory("PowerRailgunCoolDown").Should().Be(0,
                "legacy save with orphaned PowerRailgunCoolDown must clear it on load");
            rPlayer.Inventory.Amount("RailgunAmmo").Should().Be(12);

            for (int t = 0; t < 8; t++)
            {
                rPlayer.Health = 99999;
                rPlayer.TickCommand.Clear();
                if (t is >= 2 and < 4)
                    rPlayer.TickCommand.Add(TickCommands.Attack);
                reloadedWorld.Tick();
            }

            rPlayer.Inventory.Amount("RailgunAmmo").Should().Be(0,
                "PB_Railgun must fire immediately after loading a legacy savegame that had stuck PowerRailgunCoolDown");
        }
        finally
        {
            reloadedWorld?.Dispose();
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Ballistic FastProjectiles and energy/rail weapons aim downward across lower sectors without horizontal snap")]
    public void ProjectBrutality_WeaponsAimDownwardAcrossLowerSectorsWithoutHorizontalSnap()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            w.Config.Game.AutoAim.Set(false, writeToConfig: false);
            var player = w.Player;
            var composer = w.EntityManager.DefinitionComposer;

            // Remove monsters/decorations for a clean deterministic trajectory test
            var toDestroy = new List<Helion.World.Entities.Entity>();
            for (var e = w.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer)
                    toDestroy.Add(e);
            }
            foreach (var e in toDestroy)
                w.EntityManager.Destroy(e);

            // Pick a 2-sided linedef on MAP01 with generous open space ahead, turn it into an elevated ledge
            // (floor = 64, ceil = 512) overlooking a deep lower sector (floor = -512, ceil = 512).
            Helion.World.Geometry.Sectors.Sector? ledgeSector = null;
            Helion.World.Geometry.Sectors.Sector? pitSector = null;
            Vec2D ledgePt = Vec2D.Zero;
            double lookAngle = 0;

            foreach (var line in w.Lines)
            {
                if (line.Back == null || line.Front.Sector == line.Back.Sector)
                    continue;
                var delta = line.Segment.Delta;
                double segLen = delta.Length();
                if (segLen < 96)
                    continue;

                var mid = (line.Segment.Start + line.Segment.End) * 0.5;
                // Front side of a Doom linedef lies to the right of (Start -> End).
                var frontNorm = new Vec2D(delta.Y / segLen, -delta.X / segLen);
                foreach (bool shootFromFront in new[] { true, false })
                {
                    var fromSec = shootFromFront ? line.Front.Sector : line.Back.Sector;
                    var toSec = shootFromFront ? line.Back.Sector : line.Front.Sector;
                    var shootDir = shootFromFront ? -frontNorm : frontNorm;
                    var pLedge = mid - shootDir * 48.0;
                    var pPitNear = mid + shootDir * 96.0;
                    var pPitFar = mid + shootDir * 256.0;

                    if (w.ToSubsector(pLedge.X, pLedge.Y).Sector == fromSec &&
                        w.ToSubsector(pPitNear.X, pPitNear.Y).Sector == toSec &&
                        w.ToSubsector(pPitFar.X, pPitFar.Y).Sector == toSec)
                    {
                        ledgeSector = fromSec;
                        pitSector = toSec;
                        ledgePt = pLedge;
                        lookAngle = Math.Atan2(shootDir.Y, shootDir.X);
                        break;
                    }
                }
                if (ledgeSector != null)
                    break;
            }

            ledgeSector.Should().NotBeNull();
            pitSector.Should().NotBeNull();
            ledgeSector!.Floor.SetZ(64);
            ledgeSector.Ceiling.SetZ(512);
            pitSector!.Floor.SetZ(-512);
            pitSector.Ceiling.SetZ(512);

            Vec3D origPos = new(ledgePt.X, ledgePt.Y, 64);
            const double testPitchRad = -18.0 * Math.PI / 180.0;

            player.Inventory.Remove("sae_extcam", 99);
            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            foreach (var def in composer.GetEntityDefinitions())
            {
                if (def.IsType("Ammo"))
                {
                    player.GiveItem(def, null);
                    player.Inventory.SetAmount(def, Math.Max(def.Properties.Inventory.MaxAmount, 100));
                }
            }

            var testWeapons = new (string Weapon, string ProjectileOrImpactPrefix)[]
            {
                ("PB_Carbine", "PB_556x45mm"),
                ("PB_Deagle", "PB_50AE"),
                ("PB_DMR", "PB_556x45mm"),
                ("PB_MP40", "PB_9x19mm"),
                ("PB_M1Plasma", "Plasma_Ball"),
            };

            foreach (var (wName, _) in testWeapons)
                player.GiveItem(composer.GetByName(wName)!, null);

            foreach (var (wName, projPrefix) in testWeapons)
            {
                toDestroy.Clear();
                for (var e = w.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsPlayer) toDestroy.Add(e);
                foreach (var e in toDestroy)
                    w.EntityManager.Destroy(e);

                foreach (var def in composer.GetEntityDefinitions())
                    if (def.IsType("Ammo"))
                        player.Inventory.SetAmount(def, Math.Max(def.Properties.Inventory.MaxAmount, 100));

                var wep = player.Inventory.Weapons.GetWeapon(wName)!;
                wep.Should().NotBeNull();

                player.Health = 99999;
                player.UnlinkFromWorld();
                player.Position = origPos;
                player.PrevPosition = origPos;
                w.Link(player);
                player.Velocity = Vec3D.Zero;
                player.AngleRadians = lookAngle;
                player.PitchRadians = testPitchRad;
                player.Weapon = wep;
                player.AnimationWeapon = wep;
                player.PendingWeapon = null;
                wep.ClearOverlays();
                wep.FrameState.SetState(player, wep.Definition, "Ready3", warn: false);

                for (int t = 0; t < 8; t++)
                {
                    player.Position = origPos;
                    player.Velocity = Vec3D.Zero;
                    player.AngleRadians = lookAngle;
                    player.PitchRadians = testPitchRad;
                    player.TickCommand.Clear();
                    w.Tick();
                }

                double lowestObservedZ = double.MaxValue;
                bool sawMidAirLedgeSnapImpact = false;
                bool sawProjectile = false;

                for (int t = 0; t < 18; t++)
                {
                    player.Position = origPos;
                    player.Velocity = Vec3D.Zero;
                    player.AngleRadians = lookAngle;
                    player.PitchRadians = testPitchRad;
                    player.TickCommand.Clear();
                    if (t < 6)
                        player.TickCommand.Add(TickCommands.Attack);
                    w.Tick();

                    for (var e = w.EntityManager.Head; e != null; e = e.Next)
                    {
                        if (e.IsPlayer) continue;
                        string n = e.Definition.Name;
                        if (n.StartsWith(projPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            sawProjectile = true;
                            if (e.Position.Z < lowestObservedZ)
                                lowestObservedZ = e.Position.Z;
                        }
                        else if (n.Contains("BulletImpact", StringComparison.OrdinalIgnoreCase))
                        {
                            double d2d = origPos.XY.Distance(e.Position.XY);
                            // Mid-air detonation at ledge floor Z (64) while over the deep -512 pit is the exact regression!
                            if (d2d > 80 && Math.Abs(e.Position.Z - 64.0) < 4.0)
                                sawMidAirLedgeSnapImpact = true;
                            if (e.Position.Z < lowestObservedZ)
                                lowestObservedZ = e.Position.Z;
                        }
                    }
                }

                sawProjectile.Should().BeTrue($"{wName} must spawn {projPrefix}");
                sawMidAirLedgeSnapImpact.Should().BeFalse(
                    $"{wName} must not detonate mid-air at the shooter's elevated floor Z (64) when aiming down across a lower sector");
                lowestObservedZ.Should().BeLessThan(20.0,
                    $"{wName} aimed at -18 deg from Z=64 over a -512 pit must descend well below the ledge floor Z=64");
            }
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Zorch Rifle (PB_ChexRifle) deals damage via its FastProjectile ChexProjectile rail puff")]
    public void ProjectBrutality_ZorchRifleDealsDamageToMonsters()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var w = world!;
            w.Config.Game.AutoAim.Set(false, writeToConfig: false);
            var player = w.Player;
            var composer = w.EntityManager.DefinitionComposer;

            player.Inventory.Remove("sae_extcam", 99);
            player.GiveItem(composer.GetByName("IntroductionSequence")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_ChexRifle")!, null, amount: 1, pickupFlash: false);
            player.GiveItem(composer.GetByName("PB_Cell")!, null, amount: 200, pickupFlash: false);
            player.GiveItem(composer.GetByName("ChexRifleAmmo")!, null, amount: 42, pickupFlash: false);
            player.Inventory.SetAmount(composer.GetByName("ChexRifleAmmo")!, 42);

            var chex = player.Inventory.Weapons.GetWeapon("PB_ChexRifle")!;
            chex.Should().NotBeNull();
            player.Weapon = chex;
            player.AnimationWeapon = chex;
            player.PendingWeapon = null;
            chex.ClearOverlays();
            chex.FrameState.SetState(player, chex.Definition, "Ready3", warn: false);

            for (int t = 0; t < 8; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                w.Tick();
            }

            // Spawn a PB Baron directly ahead of the player and aim at center mass
            var baronDef = composer.GetByName("PB_Baron") ?? composer.GetByName("BaronOfHell")!;
            Vec3D targetPos = player.Position + new Vec3D(Math.Cos(player.AngleRadians) * 192, Math.Sin(player.AngleRadians) * 192, 0);
            var baron = w.EntityManager.Create(baronDef, targetPos, 0, player.AngleRadians + Math.PI, 0, default)!;
            int initialHp = baron.Health;
            initialHp.Should().BeGreaterThan(250);

            // Fire a burst of shots from PB_ChexRifle aimed at the Baron's torso
            int ammoBefore = player.Inventory.Amount("ChexRifleAmmo");
            bool sawRedTrailParticle = false;
            for (int t = 0; t < 20; t++)
            {
                player.Health = 99999;
                baron.UnlinkFromWorld();
                baron.Position = targetPos;
                baron.Velocity = Vec3D.Zero;
                w.Link(baron);

                player.AngleRadians = player.Position.Angle(baron.Position);
                double dz = (baron.Position.Z + baron.Height * 0.5) - player.HitscanAttackPos.Z;
                double d2d = player.Position.XY.Distance(baron.Position.XY);
                player.PitchRadians = Math.Atan2(dz, d2d);

                player.TickCommand.Clear();
                if (t < 12)
                    player.TickCommand.Add(TickCommands.Attack);
                w.Tick();

                var activeParticles = w.Particles.ActiveParticles;
                for (int pi = 0; pi < activeParticles.Length; pi++)
                {
                    if (string.Equals(activeParticles[pi].TextureName, "CPSQB0", StringComparison.OrdinalIgnoreCase))
                    {
                        activeParticles[pi].UseSpriteOffsets.Should().BeTrue(
                            "Tracer_Trail_ChexRed (CPSQB0) must use its actor sprite offsets (0,0) so ChexRifle's spawnofs_xy=-5 aligns the beam with the rifle barrel tip");
                        sawRedTrailParticle = true;
                        break;
                    }
                }
            }

            player.Inventory.Amount("ChexRifleAmmo").Should().BeLessThan(ammoBefore, "PB_ChexRifle must fire and consume ChexRifleAmmo");
            sawRedTrailParticle.Should().BeTrue("PB_ChexRifle A_RailAttack must render its Tracer_Trail_ChexRed (CPSQB0) trail");
            player.Tracers.Tracers.Count.Should().Be(0,
                "A_RailAttack with color1=none, color2=none and spawnclass must not emit a fallback 35-tic blue GL rail line");
            baron.Health.Should().BeLessThan(initialHp - 100,
                "PB_ChexRifle's ChexProjectile FastProjectile rail puff must collide and deal Damage 30*(1..8) per hit");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Tilt++ Z_TiltMe stays attached in inventory and sways camera roll on strafe, turn, and movement")]
    public void ProjectBrutality_TiltPlusPlusCameraSwayRollsOnStrafeAndTurn()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var w = world!;
            var player = w.Player;
            var rt = w.ZScriptRuntime!;
            player.Inventory.Remove("sae_extcam", 99);

            // TiltPlusPlusHandler.PlayerEntered gives Z_TiltMe (CustomInventory with Pickup + Use:Fail + AUTOACTIVATE).
            var tiltItem = rt.FindScriptInventory(player, "Z_TiltMe");
            tiltItem.Should().NotBeNull("TiltPlusPlusHandler.PlayerEntered must attach Z_TiltMe to Player.ScriptInventory despite Use:Fail");
            player.TickingScriptInventoryCount.Should().BeGreaterThan(0);

            // Settle initial spawn tics with zero input
            for (int t = 0; t < 10; t++)
            {
                player.TickCommand.Clear();
                w.Tick();
            }
            Math.Abs(player.RollRadians).Should().BeLessThan(0.002);

            // Strafe RIGHT for 12 tics -> MODINPUT_SIDEMOVE > 0 -> positive camera roll with SPF_INTERPOLATE
            double maxRightRoll = 0.0;
            bool sawInterpolatedDelta = false;
            for (int t = 0; t < 12; t++)
            {
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.Right);
                player.TickCommand.SideMoveSpeed = Player.SideMovementSpeedRun;
                w.Tick();
                if (player.RollRadians > maxRightRoll)
                    maxRightRoll = player.RollRadians;
                if (Math.Abs(player.RollRadians - player.PrevRollRadians) > 1e-5)
                    sawInterpolatedDelta = true;
            }
            maxRightRoll.Should().BeGreaterThan(0.015, "strafing right must tilt camera roll positively via Z_TiltMe + MODINPUT_SIDEMOVE");
            sawInterpolatedDelta.Should().BeTrue("A_SetRoll(..., SPF_INTERPOLATE) must preserve PrevRollRadians for smooth camera roll interpolation");

            // Verify RollRadians propagates through Player.GetCamera -> Common.World.Camera -> OpenGL OldCamera view matrix
            var playerCam = player.GetCamera(1.0);
            playerCam.RollRadians.Should().BeGreaterThan(0.01f);
            var renderCam = new Helion.Render.Common.World.Camera(playerCam.PositionInterpolated, playerCam.YawRadians, playerCam.PitchRadians, playerCam.RollRadians);
            renderCam.RollRadians.Should().BeApproximately(playerCam.RollRadians, 1e-6f);
            var glCam = new Helion.Render.OpenGL.Shared.OldCamera(renderCam.PositionInterpolated, renderCam.Position, renderCam.YawRadians, renderCam.PitchRadians, renderCam.RollRadians);
            var rolledView = glCam.CalculateViewMatrix();
            var flatCam = new Helion.Render.OpenGL.Shared.OldCamera(renderCam.PositionInterpolated, renderCam.Position, renderCam.YawRadians, renderCam.PitchRadians, 0f);
            var flatView = flatCam.CalculateViewMatrix();
            // Row 1 (view-space Y / up axis) must rotate away from world +Z when rolled
            Math.Abs(rolledView.m21 - flatView.m21).Should().BeGreaterThan(0.0001f);
            (Math.Abs(rolledView.m01 - flatView.m01) + Math.Abs(rolledView.m11 - flatView.m11))
                .Should().BeGreaterThan(0.01f, "rolled view matrix must tilt the camera up axis sideways");

            // Release strafe -> roll smoothly stabilizes back toward 0
            for (int t = 0; t < 35; t++)
            {
                player.TickCommand.Clear();
                w.Tick();
            }
            Math.Abs(player.RollRadians).Should().BeLessThan(0.005, "camera roll must stabilize back toward 0 after strafing stops");

            // Strafe LEFT for 12 tics -> negative camera roll
            double minLeftRoll = 0.0;
            for (int t = 0; t < 12; t++)
            {
                player.TickCommand.Clear();
                player.TickCommand.Add(TickCommands.Left);
                player.TickCommand.SideMoveSpeed = -Player.SideMovementSpeedRun;
                w.Tick();
                if (player.RollRadians < minLeftRoll)
                    minLeftRoll = player.RollRadians;
            }
            minLeftRoll.Should().BeLessThan(-0.015, "strafing left must tilt camera roll negatively via Z_TiltMe + MODINPUT_SIDEMOVE");

            // Stabilize again, then test mouse turn tilt (sv_turntilt = true by default)
            for (int t = 0; t < 35; t++)
            {
                player.TickCommand.Clear();
                w.Tick();
            }
            double maxTurnRollAbs = 0.0;
            for (int t = 0; t < 8; t++)
            {
                player.TickCommand.Clear();
                player.TickCommand.MouseAngle = -0.18;
                w.Tick();
                maxTurnRollAbs = Math.Max(maxTurnRollAbs, Math.Abs(player.RollRadians));
            }
            maxTurnRollAbs.Should().BeGreaterThan(0.004, "turning must tilt camera roll via Z_TiltMe + MODINPUT_YAW");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Project Brutality: Tutorial notifications trigger from PB_Weapon.Tick bracing and render cleanly wrapped PBBOLD tooltip boxes")]
    public void ProjectBrutality_TutorialNotificationsTriggerAndRenderTooltipBox()
    {
        if (!TryLoadProjectBrutalityMap("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var w = world!;
            var player = w.Player;
            var rt = w.ZScriptRuntime!;
            player.Inventory.Remove("sae_extcam", 99);

            // Reset tutorial CVars to fresh new-game defaults
            rt.TryGetCVar("pb_showtutorials", out var showTutCvar).Should().BeTrue();
            rt.TryGetCVar("pb_helpflags", out var helpFlagsCvar).Should().BeTrue();
            showTutCvar!.SetBool(true);
            helpFlagsCvar!.SetInt(0);

            // Verify the player's starting weapon (PB_DMR / PB_Pistol) is already attached to ScriptInventory at spawn
            var pistol = player.Inventory.Weapons.GetWeapon("PB_DMR")
                ?? player.Inventory.Weapons.GetWeapon("PB_Pistol")
                ?? player.Inventory.Weapons.GetOwnedWeapons().FirstOrDefault(wep => wep.Definition.ScriptClass?.IsDescendantOf("PB_WeaponBase") == true && !wep.Definition.Flags.WeaponMeleeWeapon());
            pistol.Should().NotBeNull("PB_PlayerPrawn must start with a ranged PB_WeaponBase weapon");
            player.Weapon = pistol;
            player.AnimationWeapon = pistol;
            player.PendingWeapon = null;
            var rifleObj = rt.WrapWeapon(pistol!);
            rifleObj.Should().NotBeNull();
            player.ScriptInventory.Should().NotBeNull();
            player.ScriptInventory!.Should().Contain(rifleObj!,
                "owned ZScript weapons must be attached to Player.ScriptInventory so PB_Weapon.Tick() runs");

            // Stand still right next to a solid wall on MAP01 (behind spawn pillar/wall) so PB_Weapon.Tick()
            // detects geometryBrace via LineTrace and reaches BraceTicker == 10 (GunBraced) and 20 (PB_SendTipArray).
            // MAP01 spawn is at (-96, 784) facing north; move back toward the south wall at Y ~= 744 (~24 units away).
            double startX = player.Position.X;
            double startY = player.Position.Y;
            // Find a wall within 24 units by probing nearby sector boundary
            var nearestLine = w.Lines.First(l => l.Back == null &&
                l.Segment.ClosestPoint(player.Position.XY).Distance(player.Position.XY) < 256);
            var closestPt = nearestLine.Segment.ClosestPoint(player.Position.XY);
            var toPlayer = (player.Position.XY - closestPt).Unit();
            var bracePos = new Vec3D(closestPt.X + toPlayer.X * 24.0, closestPt.Y + toPlayer.Y * 24.0, player.Position.Z);
            player.UnlinkFromWorld();
            player.Position = bracePos;
            player.PrevPosition = bracePos;
            w.Link(player);

            for (int t = 0; t < 25; t++)
            {
                player.Health = 99999;
                player.Velocity = Vec3D.Zero;
                player.TickCommand.Clear();
                w.Tick();
            }

            var gunBracedField = rifleObj!.Class.FindField("GunBraced");
            var braceTickerField = rifleObj.Class.FindField("BraceTicker");
            gunBracedField.Should().NotBeNull();
            output.WriteLine($"Weapon={pistol!.Definition.Name}, Class={rifleObj.Class.Name}, HasCustomTick={rifleObj.Class.HasCustomTick}, TickingInvCount={player.TickingScriptInventoryCount}, BraceTicker={(braceTickerField != null ? rifleObj.GetScriptField(braceTickerField).AsInt() : -1)}, GunBraced={rifleObj.GetScriptField(gunBracedField!).AsBool()}, HelpFlags={helpFlagsCvar.IntValue}");
            rifleObj.GetScriptField(gunBracedField!).AsBool().Should().BeTrue(
                "PB_Weapon.Tick() must set GunBraced = true after 10 tics standing next to a wall");
            (helpFlagsCvar.IntValue & 1).Should().Be(1,
                "PB_HelpNotificationsHandler.NetworkCommandProcess must set pb_helpflags bit 0 after BraceTicker == 20");

            // Render PB_Hud_ZS and verify DrawTooltip draws both the dimmed background box and word-wrapped PBBOLD text
            var drawer = new DetailedRecordingScreenDrawer(archives);
            rt.RenderOverlay(drawer, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z), 0, 0, 0, 1.0, player, 1);

            drawer.DimCalls.Should().Contain(d => d.X == 14 && d.Y == 14 && d.W > 100 && d.W < 700 && d.H > 20 && d.H < 220,
                "PB_Hud_ZS.DrawTooltip must draw a properly scaled dark background box at (14, 14) using PBBOLD logical height");

            var tooltipLines = drawer.TextCallsWithOptions
                .Where(c => c.Font.Equals("PBBOLD", StringComparison.OrdinalIgnoreCase) && c.X < 60 && c.Y < 200 &&
                            (c.Text.Contains("Project Brutality", StringComparison.OrdinalIgnoreCase) ||
                             c.Text.Contains("brace your weapon", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            tooltipLines.Should().NotBeEmpty("PB_Hud_ZS.DrawTooltip must render the bracing tutorial message lines");
            string joined = string.Join(" ", tooltipLines.Select(l => l.Text.Trim()));
            joined.Should().Contain("In Project Brutality, you can stand still next to a wall or crouch to brace your weapon.");
            // Verify clean word wrapping (no mid-word splits)
            foreach (var line in tooltipLines)
                line.Text.Should().NotEndWith("-", "tooltip lines should wrap cleanly at word boundaries");

            // Advance 140 tics (PB_HELPNOTIF_DURATION = 4 * 35) and verify the 2nd tutorial message in the array displays
            for (int t = 0; t < 140; t++)
            {
                player.Health = 99999;
                player.TickCommand.Clear();
                w.Tick();
            }
            var drawer2 = new DetailedRecordingScreenDrawer(archives);
            rt.RenderOverlay(drawer2, new ZScriptVec3(player.Position.X, player.Position.Y, player.Position.Z), 0, 0, 0, 1.0, player, 1);
            string joined2 = string.Join(" ", drawer2.TextCalls
                .Where(c => c.Font.Equals("PBBOLD", StringComparison.OrdinalIgnoreCase) && c.X < 60 && c.Y < 200)
                .Select(l => l.Text.Trim()));
            joined2.Should().Contain("Bracing will reduce the recoil of your weapon by 67%");
        }
        finally
        {
            world?.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }
}
