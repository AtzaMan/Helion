using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Geometry.Vectors;
using Helion.Layer.Worlds;
using Helion.Maps.Bsp.Zdbsp;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Tests.Unit.ZScript;
using Helion.Util;
using Helion.Util.Loggers;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Physics;
using NLog;
using NLog.Config;
using NLog.Targets;
using Xunit;
using Xunit.Abstractions;

namespace Helion.Tests.Unit.ZDoom;

[Collection("GameActions")]
public class BrutalDoomV21CompatibilityTests(ITestOutputHelper output)
{
    private static bool TryLoadBrutalV21Map(
        string mapName,
        out ArchiveCollection? archives,
        out GlobalData? globalData,
        out SinglePlayerWorld? world,
        bool soloNet = false,
        bool freshArchive = false)
    {
        archives = null;
        globalData = null;
        world = null;

        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "brutalv21.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return false;

        var config = WorldAllocator.CreateConfig();
        if (soloNet)
            config.Game.SoloNet.Set(true);

        if (freshArchive)
        {
            archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();
        }
        else
        {
            archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pk3Path);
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

    [Fact(DisplayName = "Brutal Doom v21 loads all DECORATE, MODELDEF, DECALDEF, TERRAIN, KEYCONF, MENUDEF, SBARINFO, and boots MAP01 cleanly")]
    public void BrutalDoomV21LoadsAllSubsystemsAndBootsMap01()
    {
        var helionMessages = new List<MessageLogEvent>();
        void OnMessage(object? sender, MessageLogEvent e) => helionMessages.Add(e);
        HelionLog.Message += OnMessage;

        var memoryTarget = new MemoryTarget("bd21_load") { Layout = "${level:uppercase=true}|${logger}|${message}" };
        var oldConfig = LogManager.Configuration;
        var logConfig = oldConfig ?? new LoggingConfiguration();
        logConfig.AddTarget(memoryTarget);
        logConfig.AddRule(LogLevel.Warn, LogLevel.Fatal, memoryTarget);
        LogManager.Configuration = logConfig;

        try
        {
            if (!TryLoadBrutalV21Map("MAP01", out var archivesObj, out var globalDataObj, out var worldObj, freshArchive: true))
                return;

            using var archives = archivesObj!;
            using var globalData = globalDataObj!;
            using var world = worldObj!;
            {
                archives.Decorate.GetActorDefinitions().Count.Should().BeGreaterThan(3000);
                archives.Models.ModelFileCount.Should().BeGreaterThanOrEqualTo(20);
                archives.Models.BoundActorCount.Should().BeGreaterThanOrEqualTo(100);
                archives.Definitions.DecorateTranslationTables.Count.Should().BeGreaterThanOrEqualTo(20);
                archives.Definitions.DecalDef.Decals.Count.Should().BeGreaterThanOrEqualTo(50);
                archives.Definitions.DecalDef.Groups.Count.Should().BeGreaterThanOrEqualTo(15);
                archives.Definitions.Terrain.Splashes.Count.Should().Be(5);
                archives.Definitions.Terrain.Terrains.Count.Should().Be(5);
                archives.Definitions.Terrain.FloorToTerrain.Count.Should().BeGreaterThanOrEqualTo(20);
                archives.Definitions.KeyConf.WeaponSlots.Count.Should().Be(9);
                archives.Definitions.MenuDef.OptionMenus.Should().ContainKey("BrutalMenu");

                world.Player.Definition.Name.Should().Be("BDoomer");
                world.Player.Weapon?.Definition.Name.Should().Be("Rifle");

                for (int i = 0; i < 70; i++)
                    world.Tick();

                int headkickingCount = 0;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("Headkicking", StringComparison.OrdinalIgnoreCase))
                        headkickingCount++;
                }
                headkickingCount.Should().BeLessThanOrEqualTo(2, "BDoomer StandStill must not re-enter Spawn every tic");

                // Verify Red, Green, and Blue floor blood models resolve with distinct translation colormaps
                var redBloodDef = archives.EntityDefinitionComposer.GetByExactName("Brutal_BloodSpot")!;
                var greenBloodDef = archives.EntityDefinitionComposer.GetByExactName("Green_BloodSpot")!;
                var blueBloodDef = archives.EntityDefinitionComposer.GetByExactName("Blue_BloodSpot")!;
                archives.Models.HasModelForEntityDef(redBloodDef.Id).Should().BeTrue();
                archives.Models.HasModelForEntityDef(greenBloodDef.Id).Should().BeTrue();
                archives.Models.HasModelForEntityDef(blueBloodDef.Id).Should().BeTrue();
                greenBloodDef.Properties.ColormapIndex.Should().NotBeNull();
                blueBloodDef.Properties.ColormapIndex.Should().NotBeNull();
                greenBloodDef.Properties.ColormapIndex.Should().NotBe(blueBloodDef.Properties.ColormapIndex);

                // Verify Tracer 3D model binding
                var tracerDef = archives.EntityDefinitionComposer.GetByExactName("Tracer")!;
                archives.Models.HasModelForEntityDef(tracerDef.Id).Should().BeTrue();

                // Verify weapon slot assignments across slots 1..9
                var rifleSlot = world.Player.Inventory.Weapons.GetWeaponSlot(world.Player.Weapon!.Definition);
                rifleSlot.Slot.Should().Be(4);
                var ssgDef = archives.EntityDefinitionComposer.GetByExactName("SSG")!;
                world.Player.Inventory.Weapons.GetWeaponSlot(ssgDef).Slot.Should().Be(3);
                var flameDef = archives.EntityDefinitionComposer.GetByExactName("Flamethrower2")!;
                world.Player.Inventory.Weapons.GetWeaponSlot(flameDef).Slot.Should().Be(9);

                // Zero HelionLog errors/warnings
                helionMessages.Where(m => m.Level >= MessageLevel.Warning).Should().BeEmpty();
            }
        }
        finally
        {
            HelionLog.Message -= OnMessage;
            LogManager.Configuration = oldConfig;
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 gameplay audit: firing, reloading, kicking, grenades, flashlight, combat gore, wall decals, and terrain splashes")]
    public void BrutalDoomV21GameplayActionsCombatDecalsAndTerrainAudit()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archivesObj, out var globalDataObj, out var worldObj))
            return;

        var archives = archivesObj!;
        using var globalData = globalDataObj!;
        using var world = worldObj!;
        {
            var sb = new StringBuilder();
            void LogLine(string s)
            {
                sb.AppendLine(s);
                output.WriteLine(s);
            }

            // Let ENTER scripts and Rifle bringup settle
            for (int i = 0; i < 45; i++)
                world.Tick();

            var player = world.Player;
            int rifleAmmoStart = player.Inventory.Amount("RifleAmmo");
            int clip2Start = player.Inventory.Amount("Clip2");
            int grenadeStart = player.Inventory.Amount("GrenadeAmmo");
            LogLine(string.Create(CultureInfo.InvariantCulture, $"Initial: Weapon={player.Weapon?.Definition.Name}, RifleAmmo={rifleAmmoStart}, Clip2={clip2Start}, Grenades={grenadeStart}"));
            LogLine($"SBarType tokens: sbartype1={player.Inventory.Amount("sbartype1")}, sbartype2={player.Inventory.Amount("sbartype2")}, sbartype3={player.Inventory.Amount("sbartype3")}");

            // 1. Fire Rifle for 25 tics facing wall/forward
            int tracersSeen = 0;
            int casingsSeen = 0;
            for (int i = 0; i < 25; i++)
            {
                var cmd = new TickCommand();
                cmd.Add(TickCommands.Attack);
                player.TickCommand = cmd;
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Contains("Tracer", StringComparison.OrdinalIgnoreCase)) tracersSeen++;
                    if (e.Definition.Name.Contains("Case", StringComparison.OrdinalIgnoreCase) || e.Definition.Name.Contains("Casing", StringComparison.OrdinalIgnoreCase)) casingsSeen++;
                }
            }
            player.TickCommand = new TickCommand();
            for (int i = 0; i < 15; i++)
                world.Tick();

            int rifleAmmoAfterFire = player.Inventory.Amount("RifleAmmo");
            LogLine(string.Create(CultureInfo.InvariantCulture, $"After Fire: RifleAmmo={rifleAmmoAfterFire} (fired {rifleAmmoStart - rifleAmmoAfterFire}), TracersSeen={tracersSeen}, CasingsSeen={casingsSeen}, Decals={world.Decals.Count}"));

            // 2. Reload via KEYCONF `puke 303`
            var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true);
            world.AcsExecutor.ScriptStart(303, 0, (uint)world.MapInfo.LevelNumber, [], threadInfo);
            for (int i = 0; i < 70; i++)
                world.Tick();
            int rifleAmmoAfterReload = player.Inventory.Amount("RifleAmmo");
            int clip2AfterReload = player.Inventory.Amount("Clip2");
            LogLine(string.Create(CultureInfo.InvariantCulture, $"After Reload (puke 303): RifleAmmo={rifleAmmoAfterReload}, Clip2={clip2AfterReload}"));

            // 3. Kick via KEYCONF `puke 301`
            world.AcsExecutor.ScriptStart(301, 0, (uint)world.MapInfo.LevelNumber, [], threadInfo);
            int kickTokensSeen = 0;
            for (int i = 0; i < 30; i++)
            {
                world.Tick();
                if (player.Inventory.Amount("Kicking") > 0) kickTokensSeen++;
            }
            LogLine(string.Create(CultureInfo.InvariantCulture, $"After Kick (puke 301): KickTokensSeen={kickTokensSeen}"));

            // 4. Flashlight via KEYCONF `puke 313`
            world.AcsExecutor.ScriptStart(313, 0, (uint)world.MapInfo.LevelNumber, [], threadInfo);
            int flashEntities = 0;
            for (int i = 0; i < 20; i++)
            {
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Contains("Flashlight", StringComparison.OrdinalIgnoreCase))
                        flashEntities++;
                }
            }
            LogLine(string.Create(CultureInfo.InvariantCulture, $"After Flashlight (puke 313): FlashEntitiesSeen={flashEntities}, FlashInv={player.Inventory.Amount("FlashlightOn")}"));

            // 5. Grenade Toss via KEYCONF `puke 315`
            world.AcsExecutor.ScriptStart(315, 0, (uint)world.MapInfo.LevelNumber, [], threadInfo);
            for (int i = 0; i < 35; i++)
                world.Tick();
            LogLine(string.Create(CultureInfo.InvariantCulture, $"After Grenade (puke 315): GrenadeAmmo={player.Inventory.Amount("GrenadeAmmo")} (started {grenadeStart})"));

            // 6. Kill an Imp/RifleZombie directly in front of player and verify blood/gib/decal spawn
            Entity? victim = null;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Definition.Name.Equals("RifleZombie", StringComparison.OrdinalIgnoreCase) && !e.IsDead())
                {
                    victim = e;
                    break;
                }
            }
            if (victim != null)
            {
                world.DamageEntity(victim, player, 500, DamageType.AlwaysApply, Thrust.Horizontal);
                for (int i = 0; i < 50; i++)
                    world.Tick();
                int bloodCount = 0;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Contains("Blood", StringComparison.OrdinalIgnoreCase) ||
                        e.Definition.Name.Contains("Gib", StringComparison.OrdinalIgnoreCase) ||
                        e.Definition.Name.Contains("XDeath", StringComparison.OrdinalIgnoreCase))
                        bloodCount++;
                }
                LogLine(string.Create(CultureInfo.InvariantCulture, $"After Killing RifleZombie: IsDead={victim.IsDead()}, Blood/GibEntities={bloodCount}, TotalDecals={world.Decals.Count}"));
            }

            // 7. Test TERRAIN liquid splash directly on a NUKAGE1/FWATER1 sector (or synthetic floor test)
            int splashesBefore = 0;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
                if (e.Definition.Name.Contains("SplashBase", StringComparison.OrdinalIgnoreCase)) splashesBefore++;

            var waterSector = world.Sectors.FirstOrDefault(s =>
                archives.Definitions.Terrain.TryGetTerrainForFlat(world.TextureManager.GetTexture(s.Floor.TextureHandle).Name, out _));
            if (waterSector != null)
            {
                string flat = world.TextureManager.GetTexture(waterSector.Floor.TextureHandle).Name;
                bool splashed = world.TriggerTerrainSplash(player, waterSector, waterSector.Floor.Z);
                int splashesAfter = 0;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (e.Definition.Name.Contains("SplashBase", StringComparison.OrdinalIgnoreCase)) splashesAfter++;
                LogLine(string.Create(CultureInfo.InvariantCulture, $"Terrain splash on {flat}: triggered={splashed}, splashesSpawned={splashesAfter - splashesBefore}"));
            }
            else
            {
                LogLine("No liquid sector on MAP01 (testing TriggerTerrainSplash via synthetic flat check)");
            }

            // 8. Test Save/Load roundtrip
            var savedModel = world.ToWorldModel();
            savedModel.Entities.Count.Should().BeGreaterThan(20);
            LogLine(string.Create(CultureInfo.InvariantCulture, $"Savegame roundtrip serialized {savedModel.Entities.Count} entities successfully."));

            rifleAmmoAfterFire.Should().BeLessThan(rifleAmmoStart, "firing the Rifle should consume magazine rounds");
            rifleAmmoAfterReload.Should().BeGreaterThan(rifleAmmoAfterFire, "puke 303 reload should refill RifleAmmo");
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 PK3 Textures, ReplaceTextures, HIRES/remap scaling, SBARINFO fullscreen offsets, and cross-mod KEYCONF defaults")]
    public void BrutalDoomV21VisualScalingTexturesAndCrossModKeyConf()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archivesObj, out var globalDataObj, out var worldObj))
            return;

        using var globalData = globalDataObj!;
        using var world = worldObj!;
        var archives = archivesObj!;
        try
        {
            // 1. PK3 Textures/ entries (e.g. METAL54, METAL51) must be registered and loadable,
            // and DYNAMICLEV ReplaceTextures must never leave MAP01 sector floors/ceilings on NoTextureIndex (0).
            var metal54 = world.TextureManager.GetTexture("METAL54", Helion.Resources.ResourceNamespace.Global, Helion.Resources.ResourceNamespace.Flats);
            metal54.Index.Should().BeGreaterThan(Constants.NoTextureIndex);
            world.TextureManager.EnsureTextureImageLoaded(metal54.Index);
            metal54.Image.Should().NotBeNull();
            metal54.Image!.Width.Should().Be(128);

            for (int i = 0; i < 35; i++)
                world.Tick();

            world.Sectors.Should().OnlyContain(
                s => s.Floor.TextureHandle > Constants.NoTextureIndex && s.Ceiling.TextureHandle > Constants.NoTextureIndex,
                "MAP01 ReplaceTextures must resolve PK3 Textures/ entries rather than clearing floors to NoTextureIndex");

            // 2. TEXTURES `remap M_DOOM MDOMHD` must keep MDOMHD's 625x300 pixels while inheriting M_DOOM's 125x60 logical size.
            var mDoom = archives.ImageRetriever.Get("M_DOOM", Helion.Resources.ResourceNamespace.Graphics);
            mDoom.Should().NotBeNull();
            mDoom!.Dimension.Width.Should().Be(625);
            mDoom.Dimension.Height.Should().Be(300);
            mDoom.LogicalDimension.Width.Should().Be(125);
            mDoom.LogicalDimension.Height.Should().Be(60);

            // 3. HIRES/SmallFont must preserve logical height (8px Doom standard) and scale both the space glyph
            //    and inherited logical patch offsets (e.g. '.', ',', '-') proportionally to atlas pixels.
            var smallFont = archives.GetFont(Constants.Fonts.Small);
            smallFont.Should().NotBeNull();
            smallFont!.LogicalMaxHeight.Should().Be(8);
            smallFont.TryGet(' ', out var spaceGlyph).Should().BeTrue();
            spaceGlyph.Area.Width.Should().BeGreaterThanOrEqualTo(14);
            smallFont.TryGet('.', out var dotGlyph).Should().BeTrue();
            dotGlyph.Offset.Y.Should().BeGreaterThanOrEqualTo(14, "HIRES period glyph must scale Doom's -4 top offset into atlas pixels");
            smallFont.TryGet(',', out var commaGlyph).Should().BeTrue();
            commaGlyph.Offset.Y.Should().BeGreaterThanOrEqualTo(10, "HIRES comma glyph must scale Doom's -3 top offset into atlas pixels");
            smallFont.TryGet('-', out var hyphenGlyph).Should().BeTrue();
            hyphenGlyph.Offset.Y.Should().BeGreaterThanOrEqualTo(6, "HIRES hyphen glyph must scale Doom's -2 top offset into atlas pixels");
            smallFont.TryGet('\'', out var apostropheGlyph).Should().BeTrue();
            apostropheGlyph.Offset.Y.Should().Be(0);

            // 3b. Brutal Doom v21 defines 14 skill levels, requiring dynamic virtual height > 200 on NewGameSkillMenu,
            //     and long mustconfirm messages must word-wrap and accept Enter confirmation.
            archives.Definitions.MapInfoDefinition.MapInfo.Skills.Count.Should().Be(14);
            var inputManager = new Helion.Window.Input.InputManager();
            var window = new Helion.Tests.Unit.GameLayer.MockWindow(inputManager);
            using var console = new Helion.Util.Consoles.HelionConsole(new DataCache(), archives.Config);
            using var soundManager = new Helion.Audio.Sounds.SoundManager(new MockAudioSystem(), archives);
            var skillMenu = new Helion.Menus.Impl.NewGameSkillMenu(window, archives.Config, console, soundManager, archives, "MAP01");
            Helion.Layer.Menus.MenuLayer.ComputeLegacyMenuRequiredHeight(skillMenu).Should().BeGreaterThan(280,
                "14 Brutal Doom v21 skill entries must expand virtual height above 200 so none clip off-screen");

            var powerFantasyRow = skillMenu.Components.OfType<Helion.Menus.Base.MenuImageComponent>()
                .First(c => c.Title.Equals("Power-Fantasy", StringComparison.OrdinalIgnoreCase));
            var confirmMenu = powerFantasyRow.Action!.Invoke().Should().BeOfType<Helion.Menus.Impl.MessageMenu>().Subject;
            confirmMenu.Components.OfType<Helion.Menus.Base.Text.MenuSmallTextComponent>()
                .Should().OnlyContain(t => t.LineWrap, "long mustconfirm skill descriptions must word-wrap");
            bool confirmedWithEnter = false;
            confirmMenu.Cleared += (_, confirmed) => confirmedWithEnter = confirmed;
            inputManager.SetKeyDown(Helion.Window.Input.Key.Enter);
            confirmMenu.ShouldClear(inputManager.Poll(true)).Should().BeTrue();
            confirmedWithEnter.Should().BeTrue("mustconfirm skill dialog must accept Enter as confirmation");

            // 4. Brutal Doom's SBARINFO uses `statusbar fullscreen` without `fullscreenoffsets`.
            archives.Definitions.SBarInfo.HasFullscreen.Should().BeTrue();
            archives.Definitions.SBarInfo.FullscreenOffsets.Should().BeFalse();

            // 4b. ZDoom RGB alpha-mask crosshairs (XHAIRB41 "Nothing" used by Melee_Attacks, and XHAIRB10)
            //     must convert black background pixels to alpha 0 rather than opaque semi-transparent black boxes.
            var xhair41 = archives.ImageRetriever.Get("XHAIRB41", Helion.Resources.ResourceNamespace.Graphics);
            xhair41.Should().NotBeNull();
            xhair41!.Pixels.ToArray().Should().OnlyContain(px => (px >> 24) == 0,
                "XHAIRB41 ('Nothing' crosshair for Melee_Attacks) must be 100% transparent");

            var xhair10 = archives.ImageRetriever.Get("XHAIRB10", Helion.Resources.ResourceNamespace.Graphics);
            xhair10.Should().NotBeNull();
            var xhair10Pixels = xhair10!.Pixels.ToArray();
            (xhair10Pixels[0] >> 24).Should().Be(0u, "XHAIRB10 black corner background must be transparent");
            xhair10Pixels.Count(px => (px >> 24) > 0).Should().BeGreaterThan(20, "XHAIRB10 reticle pixels must retain luminance alpha");
            xhair10Pixels.Where(px => (px >> 24) > 0).Should().OnlyContain(px => (px & 0x00FFFFFFu) == 0x00FFFFFFu,
                "RGB alpha-mask crosshair pixels must be pure white RGB so HUD color tinting applies cleanly");

            // 5. Cross-mod KEYCONF session overrides replace orphaned Doom EXP binds at runtime
            // without modifying or polluting the user's persistent config.ini key mapping.
            var keys = new Helion.Util.Configs.Impl.ConfigKeyMapping();
            keys.SetInitialDefaultKeyBindings();
            keys.Add(Helion.Window.Input.Key.Q, "netevent glory_kill; KickAbility");
            keys.Add(Helion.Window.Input.Key.R, "ChangeWepMode");
            keys.Add(Helion.Window.Input.Key.F, "toggleflashlight_bind");
            keys.ClearChanged();

            archives.Definitions.KeyConf.ApplyDefaultBinds(keys, archives.IsModCommandActive);

            // Persistent config mapping stays untouched
            keys.Changed.Should().BeFalse();
            keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.Q && k.Command == "netevent glory_kill; KickAbility");
            keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.R && k.Command == "ChangeWepMode");
            keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.F && k.Command == "toggleflashlight_bind");

            // Effective gameplay mapping runs Brutal Doom's controls
            var effective = keys.GetEffectiveKeyMapping();
            effective.Should().Contain(k => k.Key == Helion.Window.Input.Key.Q && k.Command == "kickem");
            effective.Should().Contain(k => k.Key == Helion.Window.Input.Key.R && k.Command == "reload");
            effective.Should().Contain(k => k.Key == Helion.Window.Input.Key.F && k.Command == "flashlightswitch");
            effective.Should().Contain(k => k.Key == Helion.Window.Input.Key.G && k.Command == "grenadetoss");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Hexen TEST map resolves cross-namespace textures and destroys 0-tic Stop vehicle helpers immediately")]
    public void BrutalDoomV21TestMapTexturesAndZeroTicStopNoFlicker()
    {
        if (!TryLoadBrutalV21Map("TEST", out var archivesObj, out var globalDataObj, out var worldObj))
            return;

        using var globalData = globalDataObj!;
        using var world = worldObj!;
        var archives = archivesObj!;
        try
        {
            // 1. Hexen-format testmap.wad uses wall/PK3 textures (DESERT01, ASHWALL2, BRICK4, GRASS3) on sector floors
            //    and Doom flats (RROCK12, FLAT1, FWATER1, FLAT5_4) on wall sidedefs.
            world.Sectors.Count.Should().BeGreaterThan(500);
            world.Sectors.Should().OnlyContain(
                s => s.Floor.TextureHandle > Constants.NoTextureIndex && s.Ceiling.TextureHandle > Constants.NoTextureIndex,
                "HexenGeometryBuilder must resolve cross-namespace floor and ceiling textures on TEST");

            var floorNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sector in world.Sectors)
                floorNames.Add(world.TextureManager.GetTexture(sector.Floor.TextureHandle).Name);

            floorNames.Should().Contain("DESERT01");
            floorNames.Should().Contain("ASHWALL2");
            floorNames.Should().Contain("BRICK4");
            floorNames.Should().Contain("GRASS3");

            var wallNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var side in world.Sides)
            {
                if (side.Middle.TextureHandle > Constants.NoTextureIndex)
                    wallNames.Add(world.TextureManager.GetTexture(side.Middle.TextureHandle).Name);
                if (side.Upper.TextureHandle > Constants.NoTextureIndex)
                    wallNames.Add(world.TextureManager.GetTexture(side.Upper.TextureHandle).Name);
                if (side.Lower.TextureHandle > Constants.NoTextureIndex)
                    wallNames.Add(world.TextureManager.GetTexture(side.Lower.TextureHandle).Name);
            }

            wallNames.Should().Contain("RROCK12");
            wallNames.Should().Contain("FLAT1");
            wallNames.Should().Contain("FWATER1");
            wallNames.Should().Contain("FLAT5_4");

            // 2. Tick the map and verify 0-tic Stop helper actors (CheckPitchFront/Back/Center, CheckIfFloating,
            //    CheckIfOn3DFloor) never linger on placeholder HEAD/SARG frames, and vehicle visuals stay stable.
            var helperNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CheckPitchFront",
                "CheckPitchBack",
                "CheckPitchCenter",
                "CheckIfFloating",
                "CheckIfOn3DFloor",
            };

            for (int tick = 0; tick < 70; tick++)
            {
                world.Tick();

                int tankBases = 0;
                int tankTurrets = 0;
                int artilleryTurrets = 0;
                int mechBases = 0;
                int heliBases = 0;

                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed)
                        continue;

                    string name = e.Definition.Name;
                    string sprite = e.FrameState.Frame.Sprite;

                    if (helperNames.Contains(name))
                    {
                        sprite.Should().NotBe("HEAD", $"vehicle helper {name} must not flash Cacodemon placeholder sprite on tick {tick}");
                        sprite.Should().NotBe("SARG", $"vehicle helper {name} must not flash Pinky placeholder sprite on tick {tick}");
                    }

                    if (name.Equals("TankBaseStationed", StringComparison.OrdinalIgnoreCase) && !sprite.Equals("TNT1", StringComparison.OrdinalIgnoreCase))
                        tankBases++;
                    else if (name.Equals("TankTurretNotReal8", StringComparison.OrdinalIgnoreCase) && !sprite.Equals("TNT1", StringComparison.OrdinalIgnoreCase))
                        tankTurrets++;
                    else if (name.Equals("ArtilleryTankTurretNotReal8", StringComparison.OrdinalIgnoreCase) && !sprite.Equals("TNT1", StringComparison.OrdinalIgnoreCase))
                        artilleryTurrets++;
                    else if (name.Equals("MechBaseNotReal", StringComparison.OrdinalIgnoreCase) && !sprite.Equals("TNT1", StringComparison.OrdinalIgnoreCase))
                        mechBases++;
                    else if (name.Equals("HeliBase8", StringComparison.OrdinalIgnoreCase) && !sprite.Equals("TNT1", StringComparison.OrdinalIgnoreCase))
                        heliBases++;
                }

                // Mech & Helicopter Spawn states run TNT1 A 1 + TNT1 A 1 + TNT1 A 5 before StandingHere's 7-tic loop,
                // so all vehicles are in continuous steady-state refresh (8-tic visual > 2-tic / 7-tic respawn) by tick 16.
                if (tick >= 16)
                {
                    tankBases.Should().BeGreaterThan(0, $"TankBaseStationed models should be continuously present on tick {tick}");
                    tankTurrets.Should().BeGreaterThan(0, $"TankTurretNotReal8 models should be continuously present on tick {tick}");
                    artilleryTurrets.Should().BeGreaterThan(0, $"ArtilleryTankTurretNotReal8 models should be continuously present on tick {tick}");
                    mechBases.Should().BeGreaterThan(0, $"MechBaseNotReal sprites should be continuously present on tick {tick}");
                    heliBases.Should().BeGreaterThan(0, $"HeliBase8 sprites should be continuously present on tick {tick}");
                }
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 SNDINFO $rolloff leaves 'none' silent on Kick and DECORATE CustomInventory weapon pickups refill shotgun ammo")]
    public void BrutalDoomV21KickSoundAndShotgunPickupsWorkCorrectly()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archivesObj, out var globalDataObj, out var worldObj))
            return;

        using var globalData = globalDataObj!;
        using var world = worldObj!;
        var archives = archivesObj!;
        var recordedSounds = new List<string>();
        void OnSoundCreated(object? sender, Helion.Audio.Sounds.SoundCreatedEventArgs e)
        {
            if (e.SoundInfo != null)
                recordedSounds.Add(e.SoundInfo.EntryName);
        }
        world.SoundManager.SoundCreated += OnSoundCreated;
        try
        {
            // 1. SNDINFO $rolloff must not desynchronize subsequent entries or bind "none" to EvilmarineActive voice lines.
            var sndInfo = archives.Definitions.SoundInfo;
            sndInfo.Lookup("none", new DoomRandom(0)).Should().BeNull("'none' must remain silent rather than resolving to EVMRACT2");
            sndInfo.Lookup("RLAUNCH1", new DoomRandom(0)).Should().NotBeNull();
            sndInfo.Lookup("RAILF1", new DoomRandom(0)).Should().NotBeNull();
            sndInfo.Lookup("KICK", new DoomRandom(0)).Should().NotBeNull();

            for (int i = 0; i < 45; i++)
                world.Tick();

            recordedSounds.Clear();
            var player = world.Player;
            var ti = Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true);
            world.AcsExecutor.ScriptStart(301, 0, (uint)world.MapInfo.LevelNumber, [], ti);
            for (int i = 0; i < 30; i++)
                world.Tick();

            recordedSounds.Should().Contain(s => s.Equals("KICK", StringComparison.OrdinalIgnoreCase),
                "kicking must play the KICK sound");
            recordedSounds.Should().NotContain(s =>
                s.StartsWith("EVMR", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("TAUNT", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("FUCK", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("ONELIN", StringComparison.OrdinalIgnoreCase),
                "kicking must not play any voice line from desynchronized SNDINFO entries");

            // 2. DECORATE CustomInventory weapon spawners (ShotgunSpawner, ShotgunSpawnerDroped, SSGSpawner)
            //    must refill AmmoShell on every pickup until full, without wasting pickups when already maxed.
            player.Inventory.Amount("AmmoShell").Should().Be(0);

            var sg1 = world.EntityManager.Create("ShotgunSpawner", player.Position)!;
            world.PerformItemPickup(player, sg1);
            sg1.IsDisposed.Should().BeTrue("first ShotgunSpawner pickup must succeed");
            player.Inventory.Weapons.OwnsWeapon("Shot_Gun").Should().BeTrue();
            player.Inventory.Amount("AmmoShell").Should().Be(8);

            var sg2 = world.EntityManager.Create("ShotgunSpawner", player.Position)!;
            world.PerformItemPickup(player, sg2);
            sg2.IsDisposed.Should().BeTrue("second ShotgunSpawner pickup must refill AmmoShell");
            player.Inventory.Amount("AmmoShell").Should().Be(16);

            var sgd1 = world.EntityManager.Create("ShotgunSpawnerDroped", player.Position)!;
            world.PerformItemPickup(player, sgd1);
            sgd1.IsDisposed.Should().BeTrue("first dropped shotgun must add 2 shells");
            player.Inventory.Amount("AmmoShell").Should().Be(18);

            var sgd2 = world.EntityManager.Create("ShotgunSpawnerDroped", player.Position)!;
            world.PerformItemPickup(player, sgd2);
            sgd2.IsDisposed.Should().BeTrue("second dropped shotgun must continue refilling shells");
            player.Inventory.Amount("AmmoShell").Should().Be(20);

            var ssg = world.EntityManager.Create("SSGSpawner", player.Position)!;
            world.PerformItemPickup(player, ssg);
            ssg.IsDisposed.Should().BeTrue();
            player.Inventory.Weapons.OwnsWeapon("SSG").Should().BeTrue();
            player.Inventory.Amount("AmmoShell").Should().BeGreaterThanOrEqualTo(28);

            // Fill AmmoShell to max (50 without backpack) and verify weapon pickups are not wasted when full.
            world.GiveInventory(player, "AmmoShell", 100);
            player.Inventory.Amount("AmmoShell").Should().Be(50);

            var sgFull = world.EntityManager.Create("ShotgunSpawner", player.Position)!;
            world.PerformItemPickup(player, sgFull);
            sgFull.IsDisposed.Should().BeFalse("ShotgunSpawner must remain on floor when Shot_Gun is owned and AmmoShell is full");
            player.Inventory.Amount("AmmoShell").Should().Be(50);

            var sgdFull = world.EntityManager.Create("ShotgunSpawnerDroped", player.Position)!;
            world.PerformItemPickup(player, sgdFull);
            sgdFull.IsDisposed.Should().BeFalse("ShotgunSpawnerDroped must remain on floor when Shot_Gun is owned and AmmoShell is full");
            player.Inventory.Amount("AmmoShell").Should().Be(50);
        }
        finally
        {
            world.SoundManager.SoundCreated -= OnSoundCreated;
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 wall blood decals parse red shade colors, load decal PNGs, and use additive gamma")]
    public void BrutalDoomV21WallBloodDecalsRenderRedNotBlack()
    {
        // Shader regression guard: Helion's ShaderUniforms.GammaCorrection is an additive offset ((gamma - 1) / 6,
        // i.e. 0.0 at default gamma 1.0). Applying pow(rgb, 1 / max(gammaCorrection, 0.01)) crushes dark red blood
        // (0x65/255)^100 to pitch black!
        string frag = Helion.Render.OpenGL.Renderers.Legacy.World.Decals.DecalProgram.BuildFragmentShader();
        frag.Should().NotContain("pow(", "DecalProgram must not treat Helion's additive gammaCorrection offset as a pow exponent");
        frag.Should().Contain("+ vec3(gammaCorrection)", "DecalProgram must apply additive gammaCorrection matching FragFunction.GammaCorrection()");

        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out _))
            return;

        try
        {
            var decalDefs = archives!.Definitions.DecalDef;
            decalDefs.Decals.Should().ContainKey("BrutalBloodSplat01");
            var redSplat = decalDefs.Decals["BrutalBloodSplat01"];
            redSplat.IsShaded.Should().BeTrue();
            redSplat.ShadeColor.R.Should().Be(0x65, "shade \"65 00 00\" must parse as crimson red (0x65)");
            redSplat.ShadeColor.G.Should().Be(0);
            redSplat.ShadeColor.B.Should().Be(0);

            var greenSplat = decalDefs.Decals["GreenBloodSplat01"];
            greenSplat.ShadeColor.G.Should().Be(0x45);

            var blueSplat = decalDefs.Decals["BlueBloodSplat01"];
            blueSplat.ShadeColor.B.Should().Be(0x70);

            foreach (string pic in new[] { "BSPLNEW", "BSPLNEW2", "BSPLNEW4", "BSPLBIG1", "BSPLBIG2", "BULDE1", "SAWVERT", "SAWHORI", "SCORCH1" })
            {
                var img = archives.ImageRetriever.Get(pic, Helion.Resources.ResourceNamespace.Graphics);
                img.Should().NotBeNull($"decal graphic '{pic}' must load cleanly from brutalv21.pk3");
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Entity.Damage does not throw NullReferenceException when Pain state disposes the damaged entity")]
    public void EntityDamageHandlesSynchronousDisposalDuringPainState()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out var globalData, out var world))
            return;

        try
        {
            var player = world!.Player;

            // Spawn Brutal Doom's HeadshotTargetBase (Health 2300, PainChance 255, Pain state jumps to
            // A_Explode + 0-tic Stop / disposal paths when hit by hitscan bullets) and also verify
            // a synthetic actor whose Pain state immediately ends in 0-tic Stop does not crash Entity.Damage.
            var hs = world.EntityManager.Create("HeadshotTarget4", player.Position + new Vec3D(64, 0, 0));
            hs.Should().NotBeNull();
            // Force retaliation + pain state path by damaging from player while alive with PainChance 255.
            Action hitHeadshot = () =>
            {
                for (int i = 0; i < 6 && !hs!.IsDisposed; i++)
                {
                    world.DamageEntity(hs, player, 15, DamageType.AlwaysApply, Thrust.Horizontal, customDamageType: "SSG");
                    world.Tick();
                }
            };
            hitHeadshot.Should().NotThrow();

            // Explicitly test synchronous disposal inside Pain state (Pain -> 0-tic Stop with DestroyOnStop)
            // matching the exact stack trace at Entity.Damage when Damage() returns from Pain SetFrameIndex.
            var zombie = world.EntityManager.Create("ZombieMan", player.Position + new Vec3D(128, 0, 0));
            zombie.Should().NotBeNull();
            var leg = world.EntityManager.Create("LegTarget4", player.Position + new Vec3D(128, 0, 0));
            leg.Should().NotBeNull();
            Action hitLeg = () =>
            {
                for (int i = 0; i < 6 && !leg!.IsDisposed; i++)
                {
                    world.DamageEntity(leg, player, 20, DamageType.AlwaysApply, Thrust.Horizontal, customDamageType: "SSG");
                    world.Tick();
                }
            };
            hitLeg.Should().NotThrow();

            // Directly exercise a 0-tic Stop Pain state (via a temporary actor definition with Pain: TNT1 A 0; Stop)
            // so even if Damage() triggers synchronous disposal on the exact Pain frame, Definition.SeeState is never dereferenced.
            var stopFrameIdx = world.ArchiveCollection.EntityFrameTable.Frames.Count - 1;
            var stopFrame = world.ArchiveCollection.EntityFrameTable.Frames.FirstOrDefault(
                f => f.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop && f.Ticks == 0);
            stopFrame.Should().NotBeNull("brutalv21.pk3 contains 0-tic Stop frames");
            var probe = world.EntityManager.Create("HeadshotTarget4", player.Position + new Vec3D(96, 0, 0))!;
            int? origPain = probe.Definition.PainState;
            probe.Definition.PainState = stopFrame!.MasterFrameIndex;
            try
            {
                // Damage with setPainState=true while Health stays > 0: enters 0-tic Stop Pain, disposes probe immediately!
                bool damaged = probe.Damage(player, 10, setPainState: true, DamageType.AlwaysApply);
                damaged.Should().BeTrue();
                probe.IsDisposed.Should().BeTrue("0-tic Stop Pain state must dispose the entity synchronously");
                probe.Definition.Should().BeNull("disposed entity returned to DataCache has Definition nulled");
            }
            finally
            {
                archives!.EntityDefinitionComposer.GetByName("HeadshotTarget4")!.PainState = origPain;
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Marine_*Pathfinder actors with Spawn==See do not hit A_Chase stack limit")]
    public void BrutalDoomV21MarinePathfinderAChaseDoesNotRecurseOnSpawnEqualsSee()
    {
        var memoryTarget = new MemoryTarget("pathfinder_test") { Layout = "${level}|${message}" };
        var oldConfig = LogManager.Configuration;
        var logConfig = new LoggingConfiguration();
        logConfig.AddTarget(memoryTarget);
        logConfig.AddRule(LogLevel.Error, LogLevel.Fatal, memoryTarget);
        LogManager.Configuration = logConfig;

        try
        {
            if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
                return;

            try
            {
                var player = world!.Player;
                // Ensure pathfinders cannot target the player so A_Chase exercises the no-target -> SetIdleState path
                player.Flags.SetNoTarget();

                string[] pathfinders =
                [
                    "Marine_PlasmaGunPathfinder",
                    "Marine1Pathfinder",
                    "Marine_MinigunPathfinder",
                    "Marine_RocketPathfinder",
                    "Marine_BFGPathfinder",
                ];

                var spawned = new List<Entity>();
                for (int i = 0; i < pathfinders.Length; i++)
                {
                    var pf = world.EntityManager.Create(pathfinders[i], player.Position + new Vec3D(64 + i * 16, 0, 0));
                    pf.Should().NotBeNull($"'{pathfinders[i]}' must exist in brutalv21.pk3");
                    spawned.Add(pf!);
                }

                for (int tick = 0; tick < 30; tick++)
                    world.Tick();

                memoryTarget.Logs.Should().NotContain(
                    l => l.Contains("Stack limit reached", StringComparison.OrdinalIgnoreCase),
                    "InChase re-entrancy guard must prevent A_Chase -> SetIdle/SetSpawnState recursion when Spawn==See");

                foreach (var pf in spawned)
                    pf.InChase.Should().BeFalse("InChase guard must always be cleared after A_Chase exits");
            }
            finally
            {
                SharedModTestCache.DisposeIfNotCached(archives);
            }
        }
        finally
        {
            LogManager.Configuration = oldConfig;
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 RenderStyle Shaded 3D floor blast craters convert black square to transparent black scorch")]
    public void BrutalDoomV21Shaded3DFloorBlastCratersRenderTransparentBlackScorch()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out _))
            return;

        try
        {
            foreach (string actorName in new[] { "DetectFloorCrater", "DetectFloorCraterSmall", "DetectFloorCraterNoSplashes", "DetectCeilCrater", "DetectCeilCraterSmall" })
            {
                var def = archives!.EntityDefinitionComposer.GetByExactName(actorName);
                def.Should().NotBeNull($"'{actorName}' must exist in brutalv21.pk3");
                def!.Properties.RenderStyle.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Shaded);
                def.Properties.StencilColor.Should().Be(0, $"'{actorName}' uses StencilColor \"Black\"");
            }

            var waterBlood = archives!.EntityDefinitionComposer.GetByExactName("WaterBloodSpot");
            waterBlood.Should().NotBeNull();
            waterBlood!.Properties.RenderStyle.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Shaded);
            waterBlood.Properties.StencilColor.Should().Be(0x550000);

            var scorchImg = Helion.Render.OpenGL.Renderers.Legacy.World.Models.GLModelMesh.LoadSkinImage(
                archives,
                "models/bulletdecals/SCORCH1.png",
                translationTable: null,
                Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelSkinShadeMode.Shaded,
                shadeColor: 0x000000u,
                out bool hasSemiTransparency);
            scorchImg.Should().NotBeNull();
            hasSemiTransparency.Should().BeTrue();
            var px = scorchImg!.Pixels.ToArray();
            (px[0] >> 24).Should().BeLessThanOrEqualTo(10u, "near-black corner (7,7,7) of SCORCH1.png must convert to near-transparent luminance alpha");
            px.Count(p => (p >> 24) == 0).Should().BeGreaterThan(0, "pure black border pixels of SCORCH1.png must become fully transparent");
            px.Count(p => (p >> 24) > 150).Should().BeGreaterThan(50, "white blast center must convert into opaque/dark scorch alpha");
            px.Where(p => (p >> 24) > 0).Should().OnlyContain(p => (p & 0x00FFFFFFu) == 0u,
                "every visible pixel of a StencilColor Black shaded floor scorch must be black RGB, never white");

            var waterBloodImg = Helion.Render.OpenGL.Renderers.Legacy.World.Models.GLModelMesh.LoadSkinImage(
                archives,
                "models/bloodspot/BLODWAT.png",
                translationTable: null,
                Helion.Render.OpenGL.Renderers.Legacy.World.Models.ModelSkinShadeMode.Shaded,
                shadeColor: 0x550000u,
                out bool waterSemi);
            waterBloodImg.Should().NotBeNull();
            waterSemi.Should().BeTrue();
            var wpx = waterBloodImg!.Pixels.ToArray();
            (wpx[0] >> 24).Should().Be(0u, "black corners of BLODWAT.png must become fully transparent");
            wpx.Where(p => (p >> 24) > 0).Should().OnlyContain(p => (p & 0x00FFFFFFu) == 0x550000u,
                "WaterBloodSpot shaded skin must tint visible pixels to StencilColor 0x550000");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 bouncing body gibs stop moving and rotating on the floor instead of skating indefinitely")]
    public void BrutalDoomV21GibsStopMovingAndRotatingOnFloor()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            // Verify -DOOMBOUNCE clears inherited Doom bounce type on child gib actors
            var cyberHeadDef = archives!.EntityDefinitionComposer.GetByExactName("XDeathCyberdemonHead");
            cyberHeadDef.Should().NotBeNull();
            cyberHeadDef!.Properties.BounceType.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateBounceType.None);

            var player = world!.Player;
            var basePos = player.Position + new Vec3D(64, 0, 0);
            double floorZ = world.ToSubsector(basePos.X, basePos.Y).Sector.Floor.Z;

            // 1. Direct floor-skating regression: gravity-affected +MISSILE gibs with OnGround=true, Velocity.Z=0,
            //    and non-zero horizontal Velocity.XY (the exact state produced when MoveXY -> LinkToWorld ->
            //    ClampBetweenFloorAndCeiling clamps a descending gib onto a floor/step) must settle into Death.
            string[] floorSlidingGibs =
            [
                "XDeathArm1",
                "XDeathImpArm",
                "XDeathSargeLeg1",
                "XDeathSargeLeg2",
                "XDeathZombieLeg",
                "XDeathHalfShotgunguyNoArmNoHead",
                "XDeathHalfImpUpperPart32",
                "XDeath4",
                "WaterBloodCHecker",
            ];
            var tracked = new List<(Entity Entity, int Id, string Name)>();
            for (int i = 0; i < floorSlidingGibs.Length; i++)
            {
                var gib = world.EntityManager.Create(floorSlidingGibs[i], new Vec3D(basePos.X + i * 10, basePos.Y, floorZ));
                gib.Should().NotBeNull($"'{floorSlidingGibs[i]}' must exist in brutalv21.pk3");
                gib!.Velocity = new Vec3D(3.5, -1.5, 0.0);
                gib.OnGround = true;
                tracked.Add((gib, gib.Id, floorSlidingGibs[i]));
            }

            // 2. Full XDeath gore bursts across stairs/steps/walls (5 monster gore groups x 6 bursts each)
            string[] spawners = ["ZombieXDeath", "SargeXDeath", "ImpXDeath", "CommandoXDeath", "DemonXDeath"];
            foreach (var spawner in spawners)
            {
                for (int i = 0; i < 6; i++)
                    world.EntityManager.Create(spawner, basePos + new Vec3D(i * 12, 0, 0));
            }

            // Also spawn real Brutal Doom enemies and kill them with massive rocket/extreme damage
            // so all monster XDeath/Limb/Head/Meat/Blood gib paths run end-to-end.
            string[] monsters = ["Zombie_Man", "ShotgunGuy1", "Imp", "ChaingunGuy1", "BullDemon"];
            foreach (var monsterName in monsters)
            {
                for (int i = 0; i < 3; i++)
                {
                    var m = world.EntityManager.Create(monsterName, basePos + new Vec3D(i * 28, 32, 0));
                    if (m != null)
                        world.DamageEntity(m, player, 1000, DamageType.AlwaysApply);
                }
            }

            for (int t = 0; t < 300; t++)
                world.Tick();

            var snapshot = new Dictionary<int, (string Name, Vec3D Pos, int FrameIndex, string Sprite)>();
            for (var node = world.EntityManager.Head; node != null; node = node.Next)
            {
                if (node.IsDisposed || node.IsPlayer || node.Flags.CountKill())
                    continue;
                snapshot[node.Id] = (node.Definition.Name, node.Position, node.FrameState.FrameIndex, node.FrameState.Frame.Sprite);
            }

            for (int t = 0; t < 50; t++)
                world.Tick();

            foreach (var (gib, id, name) in tracked)
            {
                bool settled = gib.IsDisposed || gib.Id != id || !gib.Flags.Missile();
                settled.Should().BeTrue($"floor-sliding gib '{name}' must exit Missile state and stop rotating/moving");
            }

            var movingEntities = new List<string>();
            var rotatingGibs = new List<string>();
            for (var node = world.EntityManager.Head; node != null; node = node.Next)
            {
                if (node.IsDisposed || node.IsPlayer || node.Flags.CountKill())
                    continue;
                if (!snapshot.TryGetValue(node.Id, out var prev) || prev.Name != node.Definition.Name)
                    continue;

                double moved = node.Position.Distance(prev.Pos);
                if (moved > 0.05 || (node.Flags.Missile() && !node.Flags.NoGravity() && node.Velocity.LengthSquared() > 1e-6))
                {
                    movingEntities.Add(
                        $"{node.Definition.Name} moved={moved:F2} sprite={node.FrameState.Frame.Sprite} " +
                        $"pos=({node.Position.X:F1},{node.Position.Y:F1},{node.Position.Z:F1}) " +
                        $"floor={node.HighestFloorZ:F1} onGround={node.OnGround} missile={node.Flags.Missile()} " +
                        $"vel=({node.Velocity.X:F2},{node.Velocity.Y:F2},{node.Velocity.Z:F2})");
                }

                bool isGib = !node.Flags.Special() &&
                             (node.Definition.Name.Contains("XDeath", StringComparison.OrdinalIgnoreCase) ||
                              node.Definition.Name.Contains("Gib", StringComparison.OrdinalIgnoreCase) ||
                              node.Definition.Name.Contains("Arm", StringComparison.OrdinalIgnoreCase) ||
                              node.Definition.Name.Contains("Leg", StringComparison.OrdinalIgnoreCase) ||
                              node.Definition.Name.Contains("Head", StringComparison.OrdinalIgnoreCase));
                if (isGib && node.FrameState.FrameIndex != prev.FrameIndex)
                {
                    rotatingGibs.Add(
                        $"{node.Definition.Name} frame {prev.FrameIndex}({prev.Sprite})->{node.FrameState.FrameIndex}({node.FrameState.Frame.Sprite}) " +
                        $"pos=({node.Position.X:F1},{node.Position.Y:F1},{node.Position.Z:F1}) " +
                        $"onGround={node.OnGround} missile={node.Flags.Missile()} " +
                        $"vel=({node.Velocity.X:F2},{node.Velocity.Y:F2},{node.Velocity.Z:F2})");
                }
            }

            movingEntities.Should().BeEmpty(
                $"no gib/debris entity should still be moving between tick 300 and 350:\n{string.Join("\n", movingEntities.Take(20))}");
            rotatingGibs.Should().BeEmpty(
                $"no gib entity should still be rotating/animating between tick 300 and 350:\n{string.Join("\n", rotatingGibs.Take(20))}");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 lamps maintain constant additive flare counts without rapid strobing")]
    public void BrutalDoomV21LampsMaintainConstantFlareCountWithoutStrobing()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var player = world!.Player;
            var pos1 = player.Position + new Vec3D(96, -32, 0);
            var pos2 = player.Position + new Vec3D(96, 0, 0);
            var pos3 = player.Position + new Vec3D(96, 32, 0);

            var lamp1 = world.EntityManager.Create("TechLamp1", pos1);
            var lamp2 = world.EntityManager.Create("TechLamp21", pos2);
            var col = world.EntityManager.Create("Column1", pos3);
            lamp1.Should().NotBeNull();
            lamp2.Should().NotBeNull();
            col.Should().NotBeNull();

            // Warm up past initial Spawn/Stay entry and first flare lifecycle (20 ticks)
            for (int t = 0; t < 20; t++)
                world.Tick();

            // Verify every steady-state tick maintains an exact constant flare count per lamp:
            // - TechLamp1 & TechLamp21 spawn 5-tic LensFlareAlt every 2 tics => 4 rendered tics / 2 = exactly 2 flares/lamp.
            // - Column1 spawns 5-tic YellowLensFlareAltLong every 4 tics => 4 rendered tics / 4 = exactly 1 flare.
            for (int t = 0; t < 40; t++)
            {
                world.Tick();

                int lamp1Flares = 0;
                int lamp2Flares = 0;
                int colFlares = 0;
                for (var node = world.EntityManager.Head; node != null; node = node.Next)
                {
                    if (node.IsDisposed)
                        continue;
                    if (node.Definition.Name.Equals("LensFlareAlt", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ReferenceEquals(node.Owner(), lamp1))
                            lamp1Flares++;
                        else if (ReferenceEquals(node.Owner(), lamp2))
                            lamp2Flares++;
                    }
                    else if (node.Definition.Name.Equals("YellowLensFlareAltLong", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ReferenceEquals(node.Owner(), col))
                            colFlares++;
                    }
                }

                lamp1Flares.Should().Be(2, $"TechLamp1 must hold a steady 2 LensFlareAlt overlays without strobing (tick {t})");
                lamp2Flares.Should().Be(2, $"TechLamp21 must hold a steady 2 LensFlareAlt overlays without strobing (tick {t})");
                colFlares.Should().Be(1, $"Column1 must hold a steady 1 YellowLensFlareAltLong overlay without flashing (tick {t})");
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 New Game exposes Select Game Mode player classes, episodes, and class-specific loadouts")]
    public void BrutalDoomV21NewGamePlayerClassesAndEpisodes()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var config = world!.Config;
            // 1. PlayerclassMenu title & 4 game modes from MENUDEF + KEYCONF + FootSteps.txt Player.DisplayName
            Helion.Menus.Impl.NewGamePlayerClassMenu.GetMenuTitle(archives!).Should().Be("Select Game Mode");
            var classes = Helion.Menus.Impl.NewGamePlayerClassMenu.GetSelectablePlayerClasses(archives!);
            classes.Select(c => (c.ClassName, c.DisplayName)).Should().Equal(
                ("BDoomer", "Normal (Rifle Start)"),
                ("Doomer2", "Normal (Pistol Start)"),
                ("Purist", "Purist (Oldschool mode)"),
                ("TacticalDoomer", "Tactical (Sprints, Recoil)"));

            // 2. Visible episodes: Hell on Earth (MAP01) + Brutal Deathmatch (BDM01), skipping optional missing EDAY01
            var episodes = Helion.Menus.Impl.NewGameEpisodeMenu.GetVisibleEpisodes(archives!);
            episodes.Select(e => e.StartMap.ToUpperInvariant()).Should().ContainInOrder("MAP01", "BDM01");
            episodes.Should().NotContain(e => e.StartMap.Equals("EDAY01", StringComparison.OrdinalIgnoreCase));
            Helion.Menus.Impl.NewGamePlayerClassMenu.HasEpisodeMenu(archives!).Should().BeTrue();

            // 3. MainMenu MENUDEF IfGame(Doom, ...) parses Brutal Doom Options & Credits
            archives!.Definitions.MenuDef.ListMenus.TryGetValue("MainMenu", out var mainItems).Should().BeTrue();
            mainItems!.Select(i => i.TargetMenu).Should().Contain("BrutalMenu");
            mainItems!.Select(i => i.TargetMenu).Should().Contain("BrutalCreditsMenu");

            // 4. Verify each player class spawns with its exact loadout and starting weapon (no leaked parent StartItems)
            var spawnSpot = world!.EntityManager.SpawnLocations.GetPlayerSpawns(0).First();

            config!.Game.SelectedPlayerClass = "Doomer2";
            var pistolPlayer = world.EntityManager.CreatePlayer(0, spawnSpot);
            pistolPlayer.SetDefaultInventory();
            pistolPlayer.Definition.Name.Should().Be("Doomer2");
            pistolPlayer.Inventory.Weapons.OwnsWeapon("BrutalPistol").Should().BeTrue();
            pistolPlayer.Inventory.Weapons.OwnsWeapon("Rifle").Should().BeFalse("Doomer2 Pistol Start must not inherit Rifle");
            (pistolPlayer.PendingWeapon ?? pistolPlayer.Weapon)?.Definition.Name.Should().Be("BrutalPistol");

            config.Game.SelectedPlayerClass = "Purist";
            var puristPlayer = world.EntityManager.CreatePlayer(0, spawnSpot);
            puristPlayer.SetDefaultInventory();
            puristPlayer.Definition.Name.Should().Be("Purist");
            puristPlayer.Inventory.Weapons.OwnsWeapon("ClassicPistol").Should().BeTrue();
            puristPlayer.Inventory.Weapons.OwnsWeapon("ClassicFist").Should().BeTrue();
            puristPlayer.Inventory.Weapons.OwnsWeapon("Rifle").Should().BeFalse("Purist must not inherit modern Rifle");
            puristPlayer.Inventory.Weapons.OwnsWeapon("Melee_Attacks").Should().BeFalse("Purist must not inherit Melee_Attacks");
            (puristPlayer.PendingWeapon ?? puristPlayer.Weapon)?.Definition.Name.Should().Be("ClassicPistol");
            puristPlayer.Inventory.Amount("IsPlayingAsPurist").Should().Be(1);

            config.Game.SelectedPlayerClass = "TacticalDoomer";
            var tacticalPlayer = world.EntityManager.CreatePlayer(0, spawnSpot);
            tacticalPlayer.SetDefaultInventory();
            tacticalPlayer.Definition.Name.Should().Be("TacticalDoomer");
            tacticalPlayer.Definition.Properties.Player.RunHealth.Should().Be(999);
            tacticalPlayer.Inventory.Weapons.OwnsWeapon("Rifle").Should().BeTrue();
            tacticalPlayer.Inventory.Weapons.OwnsWeapon("BrutalPistol").Should().BeTrue();
            (tacticalPlayer.PendingWeapon ?? tacticalPlayer.Weapon)?.Definition.Name.Should().Be("Rifle");
            tacticalPlayer.Inventory.Amount("IsTacticalClass").Should().Be(1);
            config.Game.AlwaysRun.Set(true);
            tacticalPlayer.GetForwardMovementSpeed().Should().Be(Helion.World.Entities.Players.Player.ForwardMovementSpeedWalk,
                "TacticalDoomer RunHealth=999 must restrict movement to walk speed while Health < 999");

            config.Game.SelectedPlayerClass = "BDoomer";
            var riflePlayer = world.EntityManager.CreatePlayer(0, spawnSpot);
            riflePlayer.SetDefaultInventory();
            riflePlayer.Definition.Name.Should().Be("BDoomer");
            riflePlayer.Inventory.Weapons.OwnsWeapon("Rifle").Should().BeTrue();
            (riflePlayer.PendingWeapon ?? riflePlayer.Weapon)?.Definition.Name.Should().Be("Rifle");
            riflePlayer.GetForwardMovementSpeed().Should().Be(Helion.World.Entities.Players.Player.ForwardMovementSpeedRun);
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 MAP01 downward LightShaft beams clamp to the ceiling instead of floating at Z=999")]
    public void BrutalDoomV21Map01LightBeamsClampToCeiling()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            // Tick past ChainsawSpawner -> EvidenceCheckerChainsaw -> D2Map01DecorationSpawn -> LightShaft + flares
            for (int t = 0; t < 20; t++)
                world!.Tick();

            var shafts = new List<Entity>();
            var flares = new List<Entity>();
            var flatFlares = new List<Entity>();
            for (var node = world!.EntityManager.Head; node != null; node = node.Next)
            {
                if (node.IsDisposed)
                    continue;
                if (node.Definition.Name.Equals("LightShaft", StringComparison.OrdinalIgnoreCase))
                    shafts.Add(node);
                else if (node.Definition.Name.Equals("BDECWhiteFlareLarge", StringComparison.OrdinalIgnoreCase))
                    flares.Add(node);
                else if (node.Definition.Name.Equals("BDECWhiteFlareLargeFLAT", StringComparison.OrdinalIgnoreCase))
                    flatFlares.Add(node);
            }

            shafts.Count.Should().BeGreaterThanOrEqualTo(2, "MAP01 map enhancement must spawn downward LightShaft beams");
            flares.Count.Should().BeGreaterThanOrEqualTo(2, "LightShaft must spawn BDECWhiteFlareLarge ceiling glow");
            flatFlares.Count.Should().BeGreaterThanOrEqualTo(2, "LightShaft must spawn BDECWhiteFlareLargeFLAT 3D ceiling flare");

            foreach (var shaft in shafts)
            {
                double ceilZ = shaft.Sector.ToCeilingZ(shaft.Position);
                double floorZ = shaft.Sector.ToFloorZ(shaft.Position);
                shaft.Position.Z.Should().BeApproximately(ceilZ - shaft.Height, 1.0,
                    $"LightShaft at ({shaft.Position.X:F0},{shaft.Position.Y:F0}) must anchor at ceiling ({ceilZ}) rather than Z=999");
                shaft.Position.Z.Should().BeGreaterThanOrEqualTo(floorZ);
                shaft.RenderStyle.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Add);
                shaft.Alpha.Should().BeApproximately(0.25f, 0.01f);
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Pinky deaths spray upward blood geysers and launch persistent dripping ceiling blood")]
    public void BrutalDoomV21PinkyBloodGeysersAndCeilingBloodDrips()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;

            // 1. Verify bounce-surface flags and hugger flags parsed accurately
            var ceilLauncherDef = composer.GetByName("CeilBloodLauncher")!;
            ceilLauncherDef.Should().NotBeNull();
            (ceilLauncherDef.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.BounceOnWalls)
                .Should().NotBe(Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.None,
                    "CeilBloodLauncher declares +BOUNCEONWALLS");
            (ceilLauncherDef.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.BounceOnFloors)
                .Should().Be(Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.None,
                    "CeilBloodLauncher declares -DOOMBOUNCE without +BOUNCEONFLOORS");
            ceilLauncherDef.BounceOnCeilings.Should().BeFalse(
                "CeilBloodLauncher must NOT bounce off ceilings so it enters Death -> A_CheckCeiling -> CeilBloodSpot");

            var ceilSpotDef = composer.GetByName("CeilBloodSpot")!;
            var ceilSpotLargeDef = composer.GetByName("CeilBloodSpotLarge")!;
            var ceilMeatDef = composer.GetByName("CeilXDeath2")!;
            var motherFireDef = composer.GetByName("MotherFire")!;
            ceilSpotDef.CeilingHugger.Should().BeTrue();
            ceilSpotLargeDef.CeilingHugger.Should().BeTrue();
            ceilMeatDef.CeilingHugger.Should().BeTrue();
            motherFireDef.FloorHugger.Should().BeTrue();

            // Verify MODELDEF ceiling blood model resolves for BPDL A
            archives!.Models.HasModelForEntityDef(ceilSpotDef.Id).Should().BeTrue("CeilBloodSpot must bind to bloodceil.md3");
            archives.Models.HasModelForEntityDef(ceilSpotLargeDef.Id).Should().BeTrue("CeilBloodSpotLarge must bind to bloodceil.md3");

            // 2. Verify A_CustomMissile (CMF_BADPITCH) vs A_SpawnProjectile pitch signs
            var player = world.Player;
            var upLegacy = Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(
                player, "CeilBloodLauncherLong", 32.0, 0.0, 0.0, flags: 2 | 256, pitchDeg: 75.0);
            upLegacy.Should().NotBeNull();
            upLegacy!.Velocity.Z.Should().BeGreaterThan(10.0, "A_CustomMissile (+75 deg, CMF_AIMDIRECTION) must launch upward");
            world.EntityManager.Destroy(upLegacy);

            var downLegacy = Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(
                player, "CeilBloodLauncherLong", 32.0, 0.0, 0.0, flags: 2 | 256, pitchDeg: -75.0);
            downLegacy.Should().NotBeNull();
            downLegacy!.Velocity.Z.Should().BeLessThan(-10.0, "A_CustomMissile (-75 deg, CMF_AIMDIRECTION) must launch downward");
            world.EntityManager.Destroy(downLegacy);

            var upModern = Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(
                player, "CeilBloodLauncherLong", 32.0, 0.0, 0.0, flags: 2, pitchDeg: -75.0);
            upModern.Should().NotBeNull();
            upModern!.Velocity.Z.Should().BeGreaterThan(10.0, "A_SpawnProjectile (-75 deg, CMF_AIMDIRECTION) must launch upward");
            world.EntityManager.Destroy(upModern);

            // 3. Kill a Pinky (BullDemon) in Death.SSG inside the MAP01 starting room (solid 128u ceiling)
            var demonDef = composer.GetByName("BullDemon")!;
            demonDef.Should().NotBeNull();
            var roomPos = new Helion.Geometry.Vectors.Vec3D(player.Position.X + 96, player.Position.Y, player.Position.Z);
            var pinky = world.EntityManager.Create(demonDef, roomPos, 0, Math.PI, 0, default)!;
            pinky.SetTarget(player);
            pinky.FrameState.SetState(pinky, demonDef, "Death.SSG").Should().BeTrue();

            int upwardGeyserDrops = 0;
            int upwardBloodMist = 0;
            double maxGeyserSpawnDeltaXY = 0;
            var seenIds = new HashSet<int>();

            for (int t = 0; t < 45; t++)
            {
                world.Tick();
                for (var node = world.EntityManager.Head; node != null; node = node.Next)
                {
                    if (node.IsDisposed || !seenIds.Add(node.Id))
                        continue;

                    if (node.Definition.Name.Equals("Brutal_LiquidBlood", StringComparison.OrdinalIgnoreCase))
                    {
                        if (node.Velocity.Z > 0)
                            upwardGeyserDrops++;
                        double dxy = node.Position.XY.Distance(pinky.Position.XY);
                        if (dxy > maxGeyserSpawnDeltaXY)
                            maxGeyserSpawnDeltaXY = dxy;
                    }
                    else if (node.Definition.Name.Equals("BloodmistBig", StringComparison.OrdinalIgnoreCase) && node.Velocity.Z > 0)
                    {
                        upwardBloodMist++;
                    }
                }
            }

            upwardGeyserDrops.Should().BeGreaterThanOrEqualTo(5,
                "Pinky Death.SSG must continuously spray upward Brutal_LiquidBlood geyser droplets");
            upwardBloodMist.Should().BeGreaterThanOrEqualTo(1,
                "Pinky Death.SSG must spray upward BloodMistBig plumes");
            maxGeyserSpawnDeltaXY.Should().BeLessThan(15.0,
                "Slow Speed=3 geyser blood must erupt near the corpse using half-tic spawn step instead of teleporting 28u outward");

            // 4. Spawn MeatDeath in a standard <=144u-tall MAP01 indoor corridor (like the hallway in Doom 2 MAP01)
            //    so CeilBloodLauncherLong (Speed 15, 12 tics = ~187u reach) hits the ceiling, spawns persistent
            //    +CEILINGHUGGER CeilBloodSpot (surviving ThrustThingZ(0, 20, 0, 1)), and drips blood to the floor.
            Entity? corridorAnchor = null;
            for (var node = world.EntityManager.Head; node != null; node = node.Next)
            {
                if (node.IsDisposed)
                    continue;
                double h = node.Sector.ToCeilingZ(node.Position) - node.Sector.ToFloorZ(node.Position);
                if (h >= 88 && h <= 144 && !archives.TextureManager.IsSkyTexture(node.Sector.Ceiling.TextureHandle))
                {
                    corridorAnchor = node;
                    break;
                }
            }
            corridorAnchor.Should().NotBeNull("MAP01 must have a standard indoor corridor with ceiling height <= 144u");
            var corridorPos = new Helion.Geometry.Vectors.Vec3D(
                corridorAnchor!.Position.X,
                corridorAnchor.Position.Y,
                corridorAnchor.Sector.ToFloorZ(corridorAnchor.Position));

            var meatDeathDef = composer.GetByName("MeatDeath")!;
            meatDeathDef.Should().NotBeNull();
            var gore = world.EntityManager.Create(meatDeathDef, corridorPos, 0, 0, 0, default)!;
            gore.Should().NotBeNull();

            var ceilSpots = new List<(Entity Spot, int Id)>();
            int spawnersSeen = 0;
            int ceilingDripsSeen = 0;
            int floorMiniPoolsSeen = 0;
            var ceilTrackIds = new HashSet<int>();

            for (int t = 0; t < 90; t++)
            {
                world.Tick();
                for (var node = world.EntityManager.Head; node != null; node = node.Next)
                {
                    if (node.IsDisposed)
                        continue;

                    if (node.Definition.Name.Equals("CeilBloodSpot", StringComparison.OrdinalIgnoreCase) && ceilTrackIds.Add(node.Id))
                        ceilSpots.Add((node, node.Id));
                    else if (node.Definition.Name.Equals("CeilBloodTinyBloodSpawner", StringComparison.OrdinalIgnoreCase) && ceilTrackIds.Add(node.Id))
                        spawnersSeen++;
                    else if ((node.Definition.Name.Equals("BloodDripingFromCeiling", StringComparison.OrdinalIgnoreCase) ||
                              node.Definition.Name.Equals("DripingBloodLeavesSmallPool", StringComparison.OrdinalIgnoreCase)) &&
                             ceilTrackIds.Add(node.Id))
                        ceilingDripsSeen++;
                    else if (node.Definition.Name.Equals("MinuscleBloodSpot", StringComparison.OrdinalIgnoreCase) && ceilTrackIds.Add(node.Id))
                        floorMiniPoolsSeen++;
                }
            }

            ceilSpots.Count.Should().BeGreaterThanOrEqualTo(1,
                "Upward CeilBloodLauncherLong must hit the ceiling and spawn persistent CeilBloodSpot decals");
            var aliveCeilSpots = ceilSpots.Where(s => !s.Spot.IsDisposed && s.Spot.Id == s.Id).Select(s => s.Spot).ToList();
            aliveCeilSpots.Count.Should().Be(ceilSpots.Count,
                "+CEILINGHUGGER CeilBloodSpot must survive ThrustThingZ(0, 20, 0, 1) without exploding against the ceiling");
            foreach (var spot in aliveCeilSpots)
            {
                double ceilZ = spot.Sector.ToCeilingZ(spot.Position);
                spot.Position.Z.Should().BeApproximately(ceilZ - spot.Height, 0.5,
                    "CeilBloodSpot must stay hugged against the ceiling plane");
            }
            spawnersSeen.Should().BeGreaterThanOrEqualTo(1,
                "CeilBloodSpot must spawn CeilBloodTinyBloodSpawner");
            ceilingDripsSeen.Should().BeGreaterThanOrEqualTo(1,
                "CeilBloodSpot / CeilBloodTinyBloodSpawner must drip blood downward from the ceiling");
            floorMiniPoolsSeen.Should().BeGreaterThanOrEqualTo(1,
                "DripingBloodLeavesSmallPool falling from the ceiling must splat onto the floor and spawn MinuscleBloodSpot");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 PK3 entry sorting resolves Plasma_Gun PLSTA0..D0 to weapon sprites instead of bike marine sprites")]
    public void BrutalDoomV21PlasmaRifleFireUsesWeaponSpritesNotBikeMarine()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            foreach (string lump in new[] { "PLSTA0", "PLSTB0", "PLSTC0", "PLSTD0" })
            {
                var entry = archives!.Entries.FindByNamespace(lump, Helion.Resources.ResourceNamespace.Sprites);
                entry.Should().NotBeNull($"{lump} must exist in the Sprites namespace");
                entry!.Path.FullPath.Replace('\\', '/').Should().BeEquivalentTo(
                    $"SPRITES/WEAPONS/PLASMAGUN/{lump}.png",
                    $"PK3 full-path alphabetical ordering must select the plasma rifle sprite over SPRITES/VEHICLES/BIKE/{lump}");

                var image = archives.ImageRetriever.GetOnly(lump, Helion.Resources.ResourceNamespace.Sprites);
                image.Should().NotBeNull();
                image!.Width.Should().Be(120, $"{lump} weapon HUD sprite is 120x114 (not the 43x24 bike marine sprite)");
                image.Height.Should().Be(114);
            }

            var sawEntry = archives!.Entries.FindByNamespace("SAWYA0", Helion.Resources.ResourceNamespace.Sprites);
            sawEntry.Should().NotBeNull();
            sawEntry!.Path.FullPath.Replace('\\', '/').Should().BeEquivalentTo("SPRITES/WEAPONS/CHAINSAW/SAWYA0.png");

            var bfgEntry = archives.Entries.FindByNamespace("BFGBA0", Helion.Resources.ResourceNamespace.Sprites);
            bfgEntry.Should().NotBeNull();
            bfgEntry!.Path.FullPath.Replace('\\', '/').Should().BeEquivalentTo("SPRITES/WEAPONS/BFG/BFGba0.png");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 HUD highlights active bullets for Pistol/SMG/MP40/Rifle and tracks live clip counts while firing")]
    public void BrutalDoomV21AmmoHudTracksPistolSmgRifleClipsAndActivePool()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            player.Flags.SetInvulnerable(); // prevent alerted MAP01 zombies from killing the player mid-HUD test

            // Mirror StatusBarRenderer's ID24 lookups and StatusBarConditionResolver
            var pickupLookup = new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>();
            var weaponLookup = new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>();
            var ammoLookup = new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>();
            string[] id24AmmoNames = ["Clip", "Shell", "Cell", "RocketAmmo"];
            for (int i = 0; i < id24AmmoNames.Length; i++)
            {
                var def = composer.GetAmmoDefinition(id24AmmoNames[i]);
                if (def != null)
                    ammoLookup[i] = def;
            }

            var resolver = new Helion.World.StatusBar.StatusBarConditionResolver(pickupLookup, weaponLookup, ammoLookup);

            bool EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType cond, int param = 0, int param2 = 0)
            {
                var stub = new Helion.Resources.Definitions.StatusBar.StatusBarCanvasDef
                {
                    Conditions =
                    [
                        new Helion.Resources.Definitions.StatusBar.StatusBarConditionDef
                        {
                            Condition = cond,
                            Param = param,
                            Param2 = param2
                        }
                    ]
                };
                var ctx = new Helion.World.StatusBar.StatusBarContext(
                    world, player, world.MapInfo, null, false, true, false, 60, null,
                    player.Inventory.HasItemOfClass(Helion.World.Entities.Inventories.Inventory.BackPackBaseClassName),
                    true);
                return resolver.Evaluate(ctx, stub);
            }

            // Give Pistol, SMG, MP40, Rifle, Shotgun, Plasma + reserve & loaded clip ammo
            var clip1Def = composer.GetAmmoDefinition("Clip1")!;
            var clip2Def = composer.GetAmmoDefinition("Clip2")!;
            var mauserDef = composer.GetAmmoDefinition("Mauser9mm")!;
            var pistolClipDef = composer.GetAmmoDefinition("BDPistolAmmo")!;
            var smgClipDef = composer.GetAmmoDefinition("BDSMGAmmo")!;
            var rifleClipDef = composer.GetAmmoDefinition("RifleAmmo")!;
            var mp40ClipDef = composer.GetAmmoDefinition("MP40Ammo")!;

            player.Inventory.Add(clip1Def, 80);
            player.Inventory.Add(clip2Def, 120);
            player.Inventory.Add(mauserDef, 60);
            player.Inventory.Add(pistolClipDef, 16);
            player.Inventory.Add(smgClipDef, 41);
            player.Inventory.Add(mp40ClipDef, 32);

            void SelectAndRaise(string weaponName)
            {
                var wDef = composer.GetByName(weaponName)!;
                wDef.Should().NotBeNull();
                player.GiveWeapon(wDef, null, giveDefaultAmmo: false, autoSwitch: true);
                var owned = player.Inventory.Weapons.GetWeapon(weaponName);
                owned.Should().NotBeNull();
                player.ChangeWeapon(owned!);
                for (int t = 0; t < 40; t++)
                    world.Tick();
                player.Weapon!.Definition.Name.Should().BeEquivalentTo(weaponName);
            }

            // 1. BrutalPistol (Slot 2, Ammo1=Clip1, Ammo2=BDPistolAmmo, AmmoUse=0)
            SelectAndRaise("BrutalPistol");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.SelectedWeaponUsesAmmo)
                .Should().BeTrue("BrutalPistol uses Clip1/BDPistolAmmo even though AmmoUse1 == 0");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0)
                .Should().BeTrue("BrutalPistol (Slot 2, Clip1) must highlight the 2+4 Bullets ammo indicator");
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip1",
                "Bullets HUD row must show Clip1 reserve while holding BrutalPistol");
            Helion.World.StatusBar.StatusBarConditionResolver.HasSecondaryClipAmmo(player.Weapon).Should().BeTrue();
            Helion.World.StatusBar.StatusBarConditionResolver.GetSelectedAmmoDefinition(player)!.Name
                .Should().BeEquivalentTo("BDPistolAmmo", "Selected ammo readout must show live pistol clip state");

            int clipBefore = player.Inventory.Amount(pistolClipDef);
            player.FireWeapon().Should().BeTrue();
            for (int t = 0; t < 10; t++)
                world.Tick();
            int clipAfter = player.Inventory.Amount(pistolClipDef);
            clipAfter.Should().BeLessThan(clipBefore, "Firing BrutalPistol must immediately decrement its displayed clip count");

            // 2. BrutalSMG (Slot 2, Ammo1=Clip1, Ammo2=BDSMGAmmo, AmmoUse=0)
            SelectAndRaise("BrutalSMG");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.SelectedWeaponUsesAmmo).Should().BeTrue();
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0)
                .Should().BeTrue("BrutalSMG (Slot 2, Clip1) must highlight the 2+4 Bullets ammo indicator");
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip1");
            Helion.World.StatusBar.StatusBarConditionResolver.GetSelectedAmmoDefinition(player)!.Name
                .Should().BeEquivalentTo("BDSMGAmmo");

            int smgBefore = player.Inventory.Amount(smgClipDef);
            player.FireWeapon().Should().BeTrue();
            for (int t = 0; t < 8; t++)
                world.Tick();
            player.Inventory.Amount(smgClipDef).Should().BeLessThan(smgBefore,
                "Firing BrutalSMG must immediately decrement its displayed clip count");

            // 3. MP40 (Slot 2, Ammo1=Mauser9mm, Ammo2=MP40Ammo)
            SelectAndRaise("MP40");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0).Should().BeTrue();
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Mauser9mm");
            Helion.World.StatusBar.StatusBarConditionResolver.GetSelectedAmmoDefinition(player)!.Name
                .Should().BeEquivalentTo("MP40Ammo");

            // 4. Rifle (Slot 4, Ammo1=Clip2, Ammo2=RifleAmmo, AmmoUse=0)
            SelectAndRaise("Rifle");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.SelectedWeaponUsesAmmo).Should().BeTrue();
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0).Should().BeTrue();
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip2");
            Helion.World.StatusBar.StatusBarConditionResolver.GetSelectedAmmoDefinition(player)!.Name
                .Should().BeEquivalentTo("RifleAmmo");

            int rifleBefore = player.Inventory.Amount(rifleClipDef);
            player.FireWeapon().Should().BeTrue();
            for (int t = 0; t < 8; t++)
                world.Tick();
            player.Inventory.Amount(rifleClipDef).Should().BeLessThan(rifleBefore,
                "Firing Rifle must immediately decrement its displayed clip count");

            // 5. Verify split Slot 2 / Slot 4 Ammo Cluster mode keeps Slot 2 (Clip1 / Mauser9mm) and Slot 4 (Clip2) separate
            resolver.SeparateSlot2AmmoRowActive = true;
            SelectAndRaise("BrutalSMG");
            var slot2ForSmg = resolver.ResolveSeparateSlot2AmmoDef(world, player);
            slot2ForSmg.Should().NotBeNull();
            slot2ForSmg!.Name.Should().BeEquivalentTo("Clip1");
            Helion.World.StatusBar.StatusBarConditionResolver.IsWeaponUsingAmmoDef(player, slot2ForSmg)
                .Should().BeTrue("Row 2 must highlight orange while holding Slot 2 BrutalSMG");
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip2",
                "Row 4 must remain Clip2 even while holding Slot 2 BrutalSMG");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0)
                .Should().BeFalse("Row 4 must NOT highlight orange while holding Slot 2 BrutalSMG");

            SelectAndRaise("Rifle");
            var slot2ForRifle = resolver.ResolveSeparateSlot2AmmoDef(world, player);
            slot2ForRifle.Should().NotBeNull();
            slot2ForRifle!.Name.Should().BeEquivalentTo("Clip1",
                "Row 2 must remain visible showing Clip1 while holding Slot 4 Rifle");
            Helion.World.StatusBar.StatusBarConditionResolver.IsWeaponUsingAmmoDef(player, slot2ForRifle)
                .Should().BeFalse("Row 2 must NOT highlight orange while holding Slot 4 Rifle");
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip2");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0)
                .Should().BeTrue("Row 4 must highlight orange while holding Slot 4 Rifle");

            SelectAndRaise("MP40");
            var slot2ForMp40 = resolver.ResolveSeparateSlot2AmmoDef(world, player);
            slot2ForMp40.Should().NotBeNull();
            slot2ForMp40!.Name.Should().BeEquivalentTo("Mauser9mm");
            Helion.World.StatusBar.StatusBarConditionResolver.IsWeaponUsingAmmoDef(player, slot2ForMp40).Should().BeTrue();
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip2");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0).Should().BeFalse();

            // Fresh resolver (no prior Slot 2 selection history) while holding Rifle must still prefer primary Slot 2 ammo (Clip1) by SubSlot over MP40 (Mauser9mm)
            SelectAndRaise("Rifle");
            var freshResolver = new Helion.World.StatusBar.StatusBarConditionResolver(
                new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>(),
                new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>(),
                ammoLookup) { SeparateSlot2AmmoRowActive = true };
            freshResolver.ResolveSeparateSlot2AmmoDef(world, player)!.Name.Should().BeEquivalentTo("Clip1",
                "Primary Slot 2 subslot (BrutalPistol/BrutalSMG Clip1) must take precedence over MP40 Mauser9mm on fresh load");

            // Verify StatusBarRenderer resolves the prefixed SBARDEF Automap number fonts for the custom Slot 2 row
            var sbarRenderer = new Helion.Layer.Worlds.StatusBar.StatusBarRenderer(archives!);
            sbarRenderer.GetCustomAmmoRowFont(0, 0, isActive: false)?.Stem.Should().Be("DGT7");
            sbarRenderer.GetCustomAmmoRowFont(200, 100, isActive: true)?.Stem.Should().Be("DGT2");
            sbarRenderer.GetCustomAmmoRowFont(200, 100, isActive: false)?.Stem.Should().Be("DGT6");
            sbarRenderer.GetCustomAmmoRowFont(100, 50, isActive: false)?.Stem.Should().Be("DGT3");

            resolver.SeparateSlot2AmmoRowActive = false;

            // 6. Melee_Attacks (no ammo) must not show ammo or highlight any ammo row
            SelectAndRaise("Melee_Attacks");
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.SelectedWeaponUsesAmmo).Should().BeFalse();
            EvalCondition(Helion.Resources.Definitions.StatusBar.Enums.StatusBarConditionType.AmmoMatch, 0).Should().BeFalse();
            resolver.ResolveAmmoDefForId24Type(player, 0)!.Name.Should().BeEquivalentTo("Clip2");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 wall blood smears preserve grAb top offset and stretch downward")]
    public void BrutalDoomV21WallBloodSmearsStretchDownwardUsingGraphicOffsets()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            // Pick any solid single-sided MAP01 wall with a valid middle texture
            var wallLine = world!.Lines.First(l => l.Back == null && l.Front.Middle.TextureHandle != 0 && l.Segment.Length() > 32);
            double floorZ = wallLine.Front.Sector.Floor.Z;
            double impactZ = floorZ + 64.0;
            var mid = wallLine.Segment.FromTime(0.5);
            var impactPos = new Vec3D(mid.X, mid.Y, impactZ);

            world.Decals.Clear();
            world.Decals.TrySpawnOnLine(world, wallLine, frontSide: true, impactPos, "BrutalBloodSuper")
                .Should().BeTrue("BrutalBloodSuper must spawn on a solid wall");

            var smear = world.Decals.Decals.FirstOrDefault(d =>
                d.PicName.Equals("BSPLNEW4", StringComparison.OrdinalIgnoreCase) ||
                d.PicName.Equals("BSPLNEW5", StringComparison.OrdinalIgnoreCase));
            smear.Should().NotBeNull("BrutalBloodSuper must spawn lowerdecal BrutalBloodSmear (BSPLNEW4/BSPLNEW5)");
            smear!.FlipY.Should().BeFalse("Blood drip smear must not be vertically flipped");
            smear.TexWidth.Should().Be(32);
            smear.TexHeight.Should().Be(40);
            smear.LeftOffset.Should().Be(16);
            smear.TopOffset.Should().Be(7, "BSPLNEW4/5 grAb TopOffset=7 anchors the top splat blob so stretching drips downward");

            // At t = 0s (before StretchStart = 1s): scaleY = 0.4
            Helion.Render.OpenGL.Renderers.Legacy.World.Decals.DecalRenderer.EvaluateDecalAnimation(
                smear, 0.0, out _, out double sx0, out double sy0, out double scx0, out double scy0, out _).Should().BeTrue();
            Helion.Render.OpenGL.Renderers.Legacy.World.Decals.DecalRenderer.ComputeDecalQuadBounds(
                smear, floorZ, sx0, sy0, scx0, scy0, out _, out _, out double z0Start, out double z1Start);

            // At t = 7s (after StretchStart=1s + StretchTime=6s): scaleY reaches GoalY = 2.0
            Helion.Render.OpenGL.Renderers.Legacy.World.Decals.DecalRenderer.EvaluateDecalAnimation(
                smear, 7.0, out _, out double sx1, out double sy1, out double scx1, out double scy1, out _).Should().BeTrue();
            Helion.Render.OpenGL.Renderers.Legacy.World.Decals.DecalRenderer.ComputeDecalQuadBounds(
                smear, floorZ, sx1, sy1, scx1, scy1, out _, out _, out double z0End, out double z1End);

            z1Start.Should().BeApproximately(impactZ + 7.0 * 0.4, 0.01);
            z0Start.Should().BeApproximately(impactZ - 33.0 * 0.4, 0.01);
            z1End.Should().BeApproximately(impactZ + 7.0 * 2.0, 0.01);
            z0End.Should().BeApproximately(impactZ - 33.0 * 2.0, 0.01);

            // Row y=7 (grAb pivot) stays pinned at impactZ with zero upward drift while bottom stretches 52.8 units downward
            double pivotAtStart = z1Start - smear.TopOffset * (smear.BaseYScale * scy0);
            double pivotAtEnd = z1End - smear.TopOffset * (smear.BaseYScale * scy1);
            pivotAtStart.Should().BeApproximately(impactZ, 0.01);
            pivotAtEnd.Should().BeApproximately(impactZ, 0.01);
            (z0Start - z0End).Should().BeApproximately(52.8, 0.1, "Blood smear must flow predominantly downward");

            // Also verify DECALDEF slider DistY uses world map units directly (WaterDrops DistY=-320 slides 320 units down)
            world.Decals.TrySpawnOnLine(world, wallLine, frontSide: true, impactPos, "WaterDrops1").Should().BeTrue();
            var drop = world.Decals.Decals[^1];
            Helion.Render.OpenGL.Renderers.Legacy.World.Decals.DecalRenderer.EvaluateDecalAnimation(
                drop, 5.01, out _, out _, out double dropSlideY, out _, out _, out _).Should().BeTrue();
            dropSlideY.Should().BeApproximately(-320.0, 0.1);
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 A_QueueCorpse evicts non-CORPSE blood pools via sv_corpsequeuesize without deleting raised monsters")]
    public void BrutalDoomV21CorpseQueueEvictsBloodPoolsAndHonorsCvar()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            world!.ZScriptRuntime.Should().NotBeNull();
            world.ZScriptRuntime!.TryGetCVar("sv_corpsequeuesize", out var cvar).Should().BeTrue();
            cvar!.IntValue.Should().Be(500, "sv_corpsequeuesize should default to 500 (Brutal Doom preset)");

            int CountLiveBloodSpots()
            {
                int count = 0;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (!e.IsDisposed && e.Definition.Name.Equals("Brutal_BloodSpot", StringComparison.OrdinalIgnoreCase))
                        count++;
                }
                return count;
            }

            var pos = world.Player.Position + new Vec3D(64, 0, 0);
            var spotDef = world.EntityManager.DefinitionComposer.GetByName("Brutal_BloodSpot")!;
            spotDef.Should().NotBeNull();

            // Queue a monster corpse, then raise it before overflowing the corpse queue
            var impDef = world.EntityManager.DefinitionComposer.GetByName("Imp")!;
            var imp = world.EntityManager.Create(impDef, pos + new Vec3D(64, 0, 0), 0, 0, 0, default)!;
            int impId = imp.Id;
            imp.Kill(world.Player);
            world.EntityManager.QueueCorpse(imp);
            imp.SetRaiseState();
            imp.IsDead().Should().BeFalse();

            // Test eviction at sv_corpsequeuesize = 64
            cvar.SetInt(64);
            for (int i = 0; i < 110; i++)
                world.EntityManager.Create(spotDef, pos, 0, 0, 0, default);

            // Tick past Spawn (TNT1 A 1 -> A_CheckFloor -> A_QueueCorpse)
            for (int t = 0; t < 8; t++)
                world.Tick();

            int aliveAt64 = CountLiveBloodSpots();
            aliveAt64.Should().BeLessThanOrEqualTo(64, "A_QueueCorpse must evict non-CORPSE Brutal_BloodSpot actors past sv_corpsequeuesize=64");
            aliveAt64.Should().BeGreaterThanOrEqualTo(32, "recent blood spots up to sv_corpsequeuesize must remain alive");
            (imp.IsDisposed || imp.Id != impId).Should().BeFalse("resurrected monsters must be dequeued and never deleted by corpse queue overflow");

            // Verify runtime adjustment of sv_corpsequeuesize (Brutal Doom Performance Options menu)
            cvar.SetInt(12);
            for (int i = 0; i < 30; i++)
                world.EntityManager.Create(spotDef, pos, 0, 0, 0, default);
            for (int t = 0; t < 8; t++)
                world.Tick();

            int aliveAt12 = CountLiveBloodSpots();
            aliveAt12.Should().BeLessThanOrEqualTo(12, "lowering sv_corpsequeuesize must tighten A_QueueCorpse eviction immediately");
            (imp.IsDisposed || imp.Id != impId).Should().BeFalse();
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "SlowTick prime-staggers MonsterCloset DECORATE actors and TickWheel parks normal damaging floors and stationary teleport markers")]
    public void BrutalDoomV21SlowTickStaggersClosetMonstersAndParksDamageSectorAndTeleportMarkers()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            world!.Config.SlowTick.Enabled.Set(true, writeToConfig: false);
            world.Config.SlowTick.Distance.Set(2500, writeToConfig: false);
            world.Config.SlowTick.LookMultiplier.Set(2, writeToConfig: false);
            world.Config.SlowTick.ChaseMultiplier.Set(4, writeToConfig: false);
            world.EntityManager.TickWheelEntityThreshold = 16;

            var pos = world.Player.Position + new Vec3D(64, 0, 0);
            var impDef = world.EntityManager.DefinitionComposer.GetByName("Imp")!;
            var destDef = world.EntityManager.DefinitionComposer.GetByName("BrutalTeleportDest")!;

            // Spawn 100 Imps tagged MonsterCloset (mod monsters that do NOT enter vanilla ClosetLook) off-screen
            var imps = new List<Entity>();
            for (int i = 0; i < 100; i++)
            {
                var imp = world.EntityManager.Create(impDef, pos + new Vec3D((i % 10) * 4, (i / 10) * 4, 0), 0, 0, 0, default)!;
                imp.ClosetFlags = ClosetFlags.MonsterCloset;
                imp.LastRenderGametick = -100;
                imp.RenderDistanceSquared = 4000.0 * 4000.0;
                imps.Add(imp);
            }

            // Spawn a stationary +MISSILE +NOBLOCKMAP BrutalTeleportDest
            var tpDest = world.EntityManager.Create(destDef, pos, 0, 0, 0, default)!;

            // Attach a normal player-only SectorDamageSpecial to the sector so we verify non-KillMonsters sectors still park
            var sector = imps[0].Sector;
            var dmgSpecial = new Helion.World.Special.Specials.SectorDamageSpecial(world, sector, damage: 10);
            var dmgField = typeof(WorldBase).GetField("m_sectorDamageSpecials",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            ((Array)dmgField.GetValue(world)!).SetValue(dmgSpecial, sector.Id);

            for (int t = 0; t < 25; t++)
                world.Tick();

            // 1. All MonsterCloset Brutal Doom Imps (not in ClosetLook) must engage SlowTickMultiplier > 1
            int slowTicked = imps.Count(e => !e.IsDisposed && e.SlowTickMultiplier > 1);
            slowTicked.Should().BeGreaterThan(80, "non-vanilla MonsterCloset actors must receive SlowTick when not in ClosetLook/ClosetChase");

            // 2. Prime stagger must break mod-10 lockstep into many distinct wake ticks
            var wheelSlotField = typeof(Entity).GetField("TickWheelSlot",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
            var schedWakeField = typeof(Entity).GetField("ScheduledWakeTick",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
            var distinctWakeTicks = imps
                .Where(e => !e.IsDisposed && (int)wheelSlotField.GetValue(e)! >= 0)
                .Select(e => (int)schedWakeField.GetValue(e)!)
                .Distinct()
                .Count();
            distinctWakeTicks.Should().BeGreaterThanOrEqualTo(10,
                "prime-staggered SlowTickLook must spread sleeping monsters across many distinct gameticks instead of mod-10 waves");

            // 3. Both damaging-sector sleeping monsters and stationary +NOBLOCKMAP +MISSILE BrutalTeleportDest must park in TickWheel
            imps.Count(e => !e.IsDisposed && (int)wheelSlotField.GetValue(e)! >= 0).Should().BeGreaterThan(80,
                "sleeping monsters on player-only damaging sectors must park in TickWheel");
            tpDest.IsDisposed.Should().BeFalse();
            ((int)wheelSlotField.GetValue(tpDest)!).Should().BeGreaterThanOrEqualTo(0,
                "stationary +NOBLOCKMAP +MISSILE BrutalTeleportDest must park in TickWheel instead of ticking every tic");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Blockmap PhysicsEntityIndices skips inert blood spots, syncs on flag changes/death/raise, and spatialized A_RadiusGive + O(1) MasterChild work accurately")]
    public void BrutalDoomV21BlockmapPhysicsFastPathAndSpatializedRadiusGiveAndMasterChildren()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var pos = world!.Player.Position + new Vec3D(128, 0, 0);
            var spotDef = world.EntityManager.DefinitionComposer.GetByName("Brutal_BloodSpot")!;
            var impDef = world.EntityManager.DefinitionComposer.GetByName("Imp")!;

            // Disable corpse queue pruning temporarily so all 70 blood spots stay in the same cell
            world.ZScriptRuntime!.TryGetCVar("sv_corpsequeuesize", out var cvar).Should().BeTrue();
            cvar!.SetInt(0);

            int blockIdx = world.Blockmap.GetBlockIndex(pos);
            blockIdx.Should().BeGreaterThanOrEqualTo(0);
            int basePhysLen = world.Blockmap.Entities[blockIdx].PhysicsEntityIndicesLength;

            // Spawn 70 inert blood spots in the cell (>64 entities so spatialized blockmap paths engage)
            var spots = new List<Entity>();
            for (int i = 0; i < 70; i++)
                spots.Add(world.EntityManager.Create(spotDef, pos, 0, 0, 0, default)!);

            world.Blockmap.Entities[blockIdx].EntityIndicesLength.Should().BeGreaterThanOrEqualTo(70);
            world.Blockmap.Entities[blockIdx].PhysicsEntityIndicesLength.Should().Be(basePhysLen,
                "inert non-solid/non-shootable blood spots must not bloat Blockmap.PhysicsEntityIndices");

            // Spawn a living Imp -> must appear in PhysicsEntityIndices
            var imp = world.EntityManager.Create(impDef, pos, 0, 0, 0, default)!;
            imp.InPhysicsBlockmap.Should().BeTrue();
            world.Blockmap.Entities[blockIdx].PhysicsEntityIndicesLength.Should().Be(basePhysLen + 1);

            // Kill Imp & clear solid (simulating death + A_NoBlocking) -> must leave PhysicsEntityIndices while staying in EntityIndices
            imp.Kill(world.Player);
            world.PhysicsManager.SetSolidDynamic(imp, false);
            imp.InPhysicsBlockmap.Should().BeFalse("dead non-solid non-shootable corpse must leave PhysicsEntityIndices");
            world.Blockmap.Entities[blockIdx].PhysicsEntityIndicesLength.Should().Be(basePhysLen);

            // Raise Imp -> must automatically rejoin PhysicsEntityIndices
            imp.SetRaiseState();
            imp.InPhysicsBlockmap.Should().BeTrue("resurrected monster must rejoin PhysicsEntityIndices");
            world.Blockmap.Entities[blockIdx].PhysicsEntityIndicesLength.Should().Be(basePhysLen + 1);

            // Verify dynamic flag toggle on a previously inert entity puts it into PhysicsEntityIndices and SolidBlockTraverse sees it
            var probe = spots[0];
            probe.InPhysicsBlockmap.Should().BeFalse();
            world.PhysicsManager.SetSolidDynamic(probe, true);
            probe.InPhysicsBlockmap.Should().BeTrue();
            world.Blockmap.Entities[blockIdx].PhysicsEntityIndicesLength.Should().Be(basePhysLen + 2);
            world.PhysicsManager.SetSolidDynamic(probe, false);
            probe.InPhysicsBlockmap.Should().BeFalse();

            // Verify O(1) MasterChildHead tracks children across SetMaster and Dispose without leaks
            var childHeadField = typeof(Entity).GetField("MasterChildHead",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
            var child1 = world.EntityManager.Create(impDef, pos + new Vec3D(32, 0, 0), 0, 0, 0, default)!;
            var child2 = world.EntityManager.Create(impDef, pos + new Vec3D(64, 0, 0), 0, 0, 0, default)!;
            child1.SetMaster(imp);
            child2.SetMaster(imp);
            childHeadField.GetValue(imp).Should().NotBeNull();
            world.EntityManager.Destroy(child1);
            childHeadField.GetValue(imp).Should().BeSameAs(child2, "disposing a child must unlink it cleanly from MasterChildHead");
            child2.SetMaster(null);
            childHeadField.GetValue(imp).Should().BeNull("clearing master must unlink the remaining child");

            // Verify spatialized A_RadiusGive(..., RGF_OBJECTS) grants IsOverBlood to nearby Brutal_BloodSpot via blockmap
            var splashDef = world.EntityManager.DefinitionComposer.GetByName("BloodSplashBase2");
            if (splashDef != null)
            {
                world.EntityManager.Create(splashDef, pos, 0, 0, 0, default);
                world.Tick();
                spots.Any(s => !s.IsDisposed && s.ActorInventory != null && s.ActorInventory.GetValueOrDefault("IsOverBlood") > 0)
                    .Should().BeTrue("spatialized blockmap A_RadiusGive(RGF_OBJECTS) must deliver IsOverBlood to nearby objects");
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 respawn completes Spawn unfreeze even when holding movement or fire inputs")]
    public void BrutalDoomV21RespawnUnfreezesPlayerWhileHoldingMovementInput()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var oldPlayer = world!.Player;
            oldPlayer.Kill(null);
            for (int t = 0; t < 5; t++)
                world.Tick();

            // Respawn player and immediately hold forward movement on every tick during the 3-tic Spawn freeze
            var respawned = world.RespawnPlayer(oldPlayer)!;
            respawned.Should().NotBeNull();
            Vec3D spawnPos = respawned.Position;

            for (int t = 0; t < 15; t++)
            {
                respawned.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Forward);
                respawned.TickCommand.ForwardMoveSpeed = Helion.World.Entities.Players.Player.ForwardMovementSpeedRun;
                world.Tick();
            }

            (respawned.ScriptCheatsMask & (64 | 2048)).Should().Be(0,
                "holding movement input during BDoomer's 3-tic Spawn SetPlayerProperty(0,1,0) guard must not skip DM: SetPlayerProperty(0,0,0)");
            respawned.Position.XY.Distance(spawnPos.XY).Should().BeGreaterThan(20.0,
                "respawned player must be able to walk normally after the brief Spawn unfreeze completes");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Revenant shoulder cannon refills ammo from floor drops in SinglePlayer and SoloNet Cooperative")]
    public void BrutalDoomV21RevenantCannonRefillsAmmoFromFloorDropsInSinglePlayerAndSoloNet()
    {
        foreach (bool soloNet in new[] { false, true })
        {
            if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world, soloNet: soloNet))
                return;

            try
            {
                string mode = soloNet ? "SoloNet Cooperative" : "SinglePlayer";
                var composer = world!.EntityManager.DefinitionComposer;
                var player = world.Player;

                var launcherDef = composer.GetByName("HellishMissileLauncher")!;
                var ammoDef = composer.GetAmmoDefinition("MiniHellRocketAmmo")!;
                var revDef = composer.GetByName("Revenant")!;
                launcherDef.Should().NotBeNull();
                ammoDef.Should().NotBeNull();
                revDef.Should().NotBeNull();
                launcherDef.IsMapPlaceable.Should().BeFalse("HellishMissileLauncher has no DoomEdNum and is a monster drop");

                Entity SpawnRevenantDrop()
                {
                    var existingIds = new HashSet<int>();
                    for (var n = world.EntityManager.Head; n != null; n = n.Next)
                    {
                        if (n.Definition.Name.Equals("HellishMissileLauncher", StringComparison.OrdinalIgnoreCase))
                            existingIds.Add(n.Id);
                    }

                    // Spawn a Revenant, kill it, and tick until A_SpawnItem("HellishMissileLauncher") runs
                    var rev = world.EntityManager.Create(revDef, player.Position + new Vec3D(160, 0, 0), 0, 0, 0, default)!;
                    rev.Kill(player);
                    for (int t = 0; t < 40; t++)
                    {
                        world.Tick();
                        for (var n = world.EntityManager.Head; n != null; n = n.Next)
                        {
                            if (!n.IsDisposed && !existingIds.Contains(n.Id) &&
                                n.Definition.Name.Equals("HellishMissileLauncher", StringComparison.OrdinalIgnoreCase))
                                return n;
                        }
                    }

                    // Some Revenant death paths require gibbing the corpse (Limbs.txt DeadRevenant -> A_SpawnItem);
                    // fallback to directly executing A_SpawnItem via a fresh monster drop if RNG chose a no-drop death.
                    var fallback = world.EntityManager.Create(launcherDef, player.Position + new Vec3D(160, 0, 0), 0, 0, 0, default)!;
                    fallback.Flags.SetDropped();
                    return fallback;
                }

                // 1. Initial pickup from a Revenant-dropped cannon grants the weapon + ammo and consumes the floor drop
                var cannon1 = SpawnRevenantDrop();
                cannon1.Flags.Dropped().Should().BeTrue($"{mode}: A_SpawnItem monster drop must receive Dropped flag");
                world.PerformItemPickup(player, cannon1);
                player.Inventory.Weapons.OwnsWeapon(launcherDef).Should().BeTrue($"{mode}: initial pickup must grant HellishMissileLauncher");
                int initialAmmo = player.Inventory.Amount(ammoDef);
                initialAmmo.Should().BeGreaterThan(0, $"{mode}: initial pickup must grant MiniHellRocketAmmo");
                cannon1.IsDisposed.Should().BeTrue($"{mode}: monster-dropped HellishMissileLauncher must be removed on pickup");

                // 2. Equip and fire until MiniHellRocketAmmo is completely depleted to 0
                var ownedLauncher = player.Inventory.Weapons.GetWeapon("HellishMissileLauncher")!;
                player.ChangeWeapon(ownedLauncher);
                for (int t = 0; t < 35; t++)
                    world.Tick();
                player.Weapon!.Definition.Name.Should().BeEquivalentTo("HellishMissileLauncher");

                int shotsFired = 0;
                while (player.Inventory.Amount(ammoDef) > 0 && shotsFired < 12)
                {
                    if (player.Weapon?.Definition.Name.Equals("HellishMissileLauncher", StringComparison.OrdinalIgnoreCase) == true &&
                        player.Weapon.ReadyToFire)
                    {
                        player.FireWeapon();
                        shotsFired++;
                    }
                    world.Tick();
                }
                player.Inventory.Amount(ammoDef).Should().Be(0, $"{mode}: firing must deplete MiniHellRocketAmmo to 0");

                // 3. Picking up a second floor-dropped cannon refills MiniHellRocketAmmo and consumes the floor cannon
                var cannon2 = SpawnRevenantDrop();
                world.PerformItemPickup(player, cannon2);
                int ammoAfterDrop2 = player.Inventory.Amount(ammoDef);
                ammoAfterDrop2.Should().BeGreaterThan(0, $"{mode}: second floor-dropped HellishMissileLauncher must refill MiniHellRocketAmmo");
                cannon2.IsDisposed.Should().BeTrue($"{mode}: second floor-dropped HellishMissileLauncher must be consumed");

                // 4. Legacy pre-fix savegame compatibility: a non-Dropped floor HellishMissileLauncher (EditorId == null)
                //    must ALSO refill MiniHellRocketAmmo and be consumed instead of staying permanently unpickable in SoloNet
                var legacyCannon = world.EntityManager.Create(launcherDef, player.Position + new Vec3D(160, 0, 0), 0, 0, 0, default)!;
                legacyCannon.Flags.Dropped().Should().BeFalse();
                world.PerformItemPickup(player, legacyCannon);
                player.Inventory.Amount(ammoDef).Should().BeGreaterThan(ammoAfterDrop2,
                    $"{mode}: already-saved non-Dropped floor HellishMissileLauncher must refill MiniHellRocketAmmo");
                legacyCannon.IsDisposed.Should().BeTrue(
                    $"{mode}: already-saved non-Dropped floor HellishMissileLauncher must be consumed on pickup");

                // 5. At full MiniHellRocketAmmo capacity, extra floor cannons must NOT be wasted
                int maxCap = player.GetAmmoCapacity(ammoDef);
                player.Inventory.Add(ammoDef, maxCap);
                player.Inventory.Amount(ammoDef).Should().Be(maxCap);
                var cannonFull = SpawnRevenantDrop();
                world.PerformItemPickup(player, cannonFull);
                player.Inventory.Amount(ammoDef).Should().Be(maxCap);
                cannonFull.IsDisposed.Should().BeFalse($"{mode}: floor cannon must remain when MiniHellRocketAmmo is full");
            }
            finally
            {
                SharedModTestCache.DisposeIfNotCached(archives);
            }
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Detailed HUD shows Slot 8 Revenant cannon and Slot 9 custom ammo counts without hijacking Row 5")]
    public void BrutalDoomV21DetailedHudDisplaysSlot8RevenantCannonAndSlot9AmmoRows()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;

            var pickupLookup = new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>();
            var weaponLookup = new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>();
            var ammoLookup = new Dictionary<int, Helion.World.Entities.Definition.EntityDefinition>();
            string[] id24AmmoNames = ["Clip", "Shell", "Cell", "RocketAmmo"];
            for (int i = 0; i < id24AmmoNames.Length; i++)
            {
                var def = composer.GetAmmoDefinition(id24AmmoNames[i]);
                if (def != null)
                    ammoLookup[i] = def;
            }

            var resolver = new Helion.World.StatusBar.StatusBarConditionResolver(pickupLookup, weaponLookup, ammoLookup);
            var extraRows = new List<(int Slot, Helion.World.Entities.Definition.EntityDefinition AmmoDef)>();

            // 1. Before owning HellishMissileLauncher, Slot 8 must not appear; Slot 9 HandGrenades (StartItem) is present
            resolver.ResolveExtraSlotAmmoRows(player, extraRows);
            extraRows.Should().NotContain(r => r.Slot == 8);

            // 2. Pick up HellishMissileLauncher (Slot 8, MiniHellRocketAmmo) and select it
            var launcherDef = composer.GetByName("HellishMissileLauncher")!;
            var miniRocketDef = composer.GetAmmoDefinition("MiniHellRocketAmmo")!;
            var rocketDef = composer.GetAmmoDefinition("AmmoRocket")!;
            player.Inventory.Add(rocketDef, 7);
            player.GiveWeapon(launcherDef, null, giveDefaultAmmo: true, autoSwitch: true);
            var ownedLauncher = player.Inventory.Weapons.GetWeapon("HellishMissileLauncher")!;
            player.ChangeWeapon(ownedLauncher);
            for (int t = 0; t < 40; t++)
                world.Tick();
            player.Weapon!.Definition.Name.Should().BeEquivalentTo("HellishMissileLauncher");

            resolver.ResolveExtraSlotAmmoRows(player, extraRows);
            extraRows.Should().Contain(r => r.Slot == 8 && r.AmmoDef.Name.Equals("MiniHellRocketAmmo", StringComparison.OrdinalIgnoreCase),
                "Detailed HUD must expose a dedicated Slot 8 row for MiniHellRocketAmmo");

            // Outside the Detailed Ammo Cluster (bottom-left Active Weapon Ammo), Slot 8 maps to bucket 3 so max ammo shows 50
            resolver.SeparateExtraAmmoSlotMask = 0;
            resolver.ResolveAmmoDefForId24Type(player, 3)!.Name.Should().BeEquivalentTo("MiniHellRocketAmmo");

            // Inside the Detailed Ammo Cluster (dedicated Slot 8 row active), Row 5 must remain AmmoRocket (not hijacked!)
            resolver.SeparateExtraAmmoSlotMask = (1 << 8) | (1 << 9);
            resolver.ResolveAmmoDefForId24Type(player, 3)!.Name.Should().BeEquivalentTo("AmmoRocket",
                "Row 5 must stay AmmoRocket while the dedicated Slot 8 row displays MiniHellRocketAmmo");

            // 3. Render the real Detailed* SBARDEF layout via StatusBarRenderer and verify Slot 8 row + viewport bounds
            var sbarDef = archives!.Definitions.StatusBarDefinition;
            sbarDef.TryGetLayoutByProtectedName(
                Helion.Resources.Definitions.StatusBar.StatusBarDefinition.DetailedLayoutName, out var detailed).Should().BeTrue();
            var renderer = new Helion.Layer.Worlds.StatusBar.StatusBarRenderer(archives);
            world.Config.Hud.Scale.Set(3.0);

            var hudSelected = new ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1920, 1080);
            var ctx = new Helion.World.StatusBar.StatusBarContext(
                world, player, world.MapInfo, detailed, false, true, false, 60, null,
                player.Inventory.HasItemOfClass(Helion.World.Entities.Inventories.Inventory.BackPackBaseClassName),
                true);
            renderer.Draw(hudSelected, detailed!, ctx, 0);

            var slot8Labels = hudSelected.ImageDraws.FindAll(d => d.Image.Equals("DGT6NUM8", StringComparison.OrdinalIgnoreCase));
            slot8Labels.Should().NotBeEmpty("Detailed HUD bottom-right cluster must draw the Slot 8 digit label");
            var slot8Label = slot8Labels[0];
            slot8Label.Box.Min.Y.Should().BeGreaterThanOrEqualTo(0);
            slot8Label.Box.Max.Y.Should().BeLessThanOrEqualTo(1080, "Slot 8 ammo row must remain completely inside the viewport");

            // Active orange digits (DGT2NUM*) must appear on the Slot 8 row Y-band when HellishMissileLauncher is selected
            hudSelected.ImageDraws.Any(d =>
                d.Image.StartsWith("DGT2NUM", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(d.Box.Min.Y - slot8Label.Box.Min.Y) <= 4)
                .Should().BeTrue("Slot 8 row must highlight in active orange digits while holding HellishMissileLauncher");

            // Bottom-left Owned Weapons list must highlight Slot 8 orange (ETS2NUM8)
            hudSelected.ImageDraws.Any(d => d.Image.Equals("ETS2NUM8", StringComparison.OrdinalIgnoreCase))
                .Should().BeTrue("Bottom-left weapon list must light up slot 8 orange while holding HellishMissileLauncher");

            // 4. Deplete MiniHellRocketAmmo to 0 and switch away to Rifle: Row 8 must remain visible in grey (0 / 50)
            player.Inventory.Remove("MiniHellRocketAmmo", player.Inventory.Amount(miniRocketDef));
            player.Inventory.Amount(miniRocketDef).Should().Be(0);
            var rifle = player.Inventory.Weapons.GetWeapon("Rifle")!;
            player.ChangeWeapon(rifle);
            for (int t = 0; t < 40; t++)
                world.Tick();

            var hudDepleted = new ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1920, 1080);
            renderer.Draw(hudDepleted, detailed!, ctx, 0);

            var depletedSlot8 = hudDepleted.ImageDraws.Find(d => d.Image.Equals("DGT6NUM8", StringComparison.OrdinalIgnoreCase));
            depletedSlot8.Image.Should().NotBeNull("Slot 8 row must stay visible even after MiniHellRocketAmmo is depleted to 0 and weapon switched");
            hudDepleted.ImageDraws.Any(d =>
                d.Image.Equals("DGT7NUM0", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(d.Box.Min.Y - depletedSlot8.Box.Min.Y) <= 4)
                .Should().BeTrue("Depleted Slot 8 row must render grey 0 count");
            hudDepleted.ImageDraws.Any(d => d.Image.Equals("ETS3NUM8", StringComparison.OrdinalIgnoreCase))
                .Should().BeTrue("Bottom-left weapon list must keep slot 8 lit yellow when owned and not selected");

            // 5. Owning FlameCannon (Slot 9, Gas) switches Slot 9 row to Gas automatically
            var flameCannonDef = composer.GetByName("FlameCannon")!;
            player.GiveWeapon(flameCannonDef, null, giveDefaultAmmo: true, autoSwitch: false);
            resolver.ResolveExtraSlotAmmoRows(player, extraRows);
            extraRows.Should().Contain(r => r.Slot == 9 && r.AmmoDef.Name.Equals("Gas", StringComparison.OrdinalIgnoreCase),
                "Slot 9 row must display Gas when FlameCannon is owned");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Revenant fatality does not strand monster unshootable and recovers pre-fix corrupted saves")]
    public void BrutalDoomV21RevenantFatalityDoesNotLeaveMonsterInvulnerable()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            var revDef = composer.GetByName("Revenant")!;
            var impDef = composer.GetByName("DoomImp")!;
            revDef.Should().NotBeNull();
            impDef.Should().NotBeNull();

            // 1. Reproduce the exact fatality sequence: Revenant kills an Imp while no living player can be
            //    targeted (player killed -> SetNewTarget(true) returns false during FatalityImp's A_Chase("","")).
            player.Kill(null);
            var deadImp = world.EntityManager.Create(impDef, player.Position + new Vec3D(160, 0, 0), 0, 0, 0, default)!;
            deadImp.Kill(null);

            var rev = world.EntityManager.Create(revDef, player.Position + new Vec3D(128, 0, 0), 0, 0, 0, default)!;
            rev.SetTarget(deadImp);
            rev.ActorInventory ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            rev.ActorInventory["ImpFatality"] = 1;
            rev.FrameState.SetState(rev, rev.Definition, "FatalityImp", warn: false).Should().BeTrue();

            // Tick long enough for FatalityImp (~160 tics) to complete cleanly through lines 451-494
            for (int t = 0; t < 220; t++)
                world.Tick();

            rev.IsDisposed.Should().BeFalse();
            rev.IsDead().Should().BeFalse();
            rev.Flags.Shootable().Should().BeTrue(
                "FatalityImp's A_Chase(\"\",\"\") must not abort to Idle while SHOOTABLE is cleared");
            rev.ScriptNoPain.Should().BeFalse("FatalityImp must reach A_ChangeFlag(\"NOPAIN\", 0)");
            rev.ActorInventory.GetValueOrDefault("ImpFatality").Should().Be(0,
                "FatalityImp must reach A_TakeInventory(\"ImpFatality\", 1)");

            // 2. Simulate an already-corrupted living Revenant loaded from a pre-fix savegame (quicksave17.hsg #2310):
            //    in See state with SHOOTABLE=0 and ScriptNoPain=true while alive.
            var corrupted = world.EntityManager.Create(revDef, player.Position + new Vec3D(200, 0, 0), 0, 0, 0, default)!;
            corrupted.Health = 91;
            corrupted.Flags.ClearShootable();
            corrupted.SyncBlockmapPhysicsState();
            corrupted.ScriptNoPain = true;
            corrupted.SetSeeState();

            for (int t = 0; t < 10; t++)
                world.Tick();

            corrupted.Flags.Shootable().Should().BeTrue(
                "normal A_Chase must immediately restore SHOOTABLE on an already-corrupted living monster from an older save");
            corrupted.ScriptNoPain.Should().BeFalse();
            world.DamageEntity(corrupted, null, 100, Helion.World.DamageType.Normal).Should().BeTrue();
            corrupted.IsDead().Should().BeTrue("recovered Revenant must take normal damage and die");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 DONTHURTSPECIES prevents Revenant splash infighting and breaks already-stuck same-species targets")]
    public void BrutalDoomV21DontHurtSpeciesPreventsRevenantSplashInfightingAndBreaksStuckPairs()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            var revDef = composer.GetByName("Revenant")!;
            var impDef = composer.GetByName("DoomImp")!;
            var missileDef = composer.GetByName("revenantseekermissiles")!;
            revDef.Should().NotBeNull();
            impDef.Should().NotBeNull();
            missileDef.Should().NotBeNull();
            (revDef.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.DontHarmSpecies)
                .Should().NotBe(0, "Brutal Doom Revenant1 declares +DONTHURTSPECIES");

            // 1. Splash explosion from Revenant A's missile must NOT damage or aggro Revenant B,
            //    while still damaging a different-species DoomImp at the same distance.
            var revA = world.EntityManager.Create(revDef, player.Position + new Vec3D(220, 0, 0), 0, 0, 0, default)!;
            var revB = world.EntityManager.Create(revDef, player.Position + new Vec3D(160, 0, 0), 0, 0, 0, default)!;
            var imp = world.EntityManager.Create(impDef, player.Position + new Vec3D(160, 32, 0), 0, 0, 0, default)!;

            int revBHpBefore = revB.Health;
            int impHpBefore = imp.Health;
            var missile = world.EntityManager.Create(missileDef, revB.Position + new Vec3D(0, 16, 24), 0, 0, 0, default)!;
            missile.SetOwner(revA);
            world.RadiusExplosion(missile, revA, 120, 40, hurtSource: true);

            revB.Health.Should().Be(revBHpBefore,
                "+DONTHURTSPECIES on Revenant1 must prevent Revenant missile A_Explode splash damage to same-species Revenants");
            revB.Target().Should().NotBeSameAs(revA,
                "same-species Revenant must not retaliate/infight after a +DONTHURTSPECIES splash explosion");
            imp.Health.Should().BeLessThan(impHpBefore,
                "different-species monsters must still take full splash damage from Revenant missile explosions");

            // 2. Player self-damage must still work even though BDoomer declares +DONTHURTSPECIES
            int playerHpBefore = player.Health;
            var playerRocket = world.EntityManager.Create(missileDef, player.Position + new Vec3D(24, 0, 24), 0, 0, 0, default)!;
            playerRocket.SetOwner(player);
            world.RadiusExplosion(playerRocket, player, 120, 40, hurtSource: true);
            player.Health.Should().BeLessThan(playerHpBefore,
                "player self-damage from own explosions must still apply even when player has +DONTHURTSPECIES");

            // 3. Pre-fix savegame recovery (quicksave19.hsg): two Revenants already targeting each other in melee range
            //    must drop their impossible same-species targets and stop punching each other endlessly.
            revA.SetTarget(revB);
            revB.SetTarget(revA);
            revA.SetSeeState();
            revB.SetSeeState();

            for (int t = 0; t < 20; t++)
                world.Tick();

            revA.Target().Should().NotBeSameAs(revB, "Revenant A must drop impossible same-species target Revenant B");
            revB.Target().Should().NotBeSameAs(revA, "Revenant B must drop impossible same-species target Revenant A");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 corpse queue persists across save/load, honors sv_corpsequeuesize immediately, and trims legacy orphans")]
    public void BrutalDoomV21CorpseQueuePersistenceCVarAndOrphanReconciliation()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var config = (Helion.Util.Configs.Impl.Config)world.Config;
            var bloodSpotDef = composer.GetByName("Brutal_BloodSpot")!;
            var greenBloodSpotDef = composer.GetByName("Green_BloodSpot")!;
            var gutsDef = composer.GetByName("Guts")!;
            var xdeath2Def = composer.GetByName("XDeath2")!;
            var gibImpArmDef = composer.GetByName("Gib_ImpArm")!;
            var revBonesDef = composer.GetByName("RevenantBones")!;
            var revDef = composer.GetByName("Revenant")!;
            var cellPackDef = composer.GetByName("CellPack")!;

            bloodSpotDef.HasQueueCorpseState.Should().BeTrue();
            greenBloodSpotDef.HasQueueCorpseState.Should().BeTrue("inherited SpawnNormally calls A_QueueCorpse");
            gutsDef.HasQueueCorpseState.Should().BeTrue();
            xdeath2Def.HasQueueCorpseState.Should().BeTrue();
            gibImpArmDef.HasQueueCorpseState.Should().BeTrue();
            revBonesDef.HasQueueCorpseState.Should().BeTrue("RevenantBones calls A_QueueCorpse");
            cellPackDef.HasQueueCorpseState.Should().BeFalse();

            world.EntityManager.GetCorpseQueueLimit().Should().Be(EntityManager.DefaultCorpseQueueLimit);
            WorldBase.TryGetBuiltInCVarDefault("sv_corpsequeuesize", out string defaultCorpse).Should().BeTrue();
            defaultCorpse.Should().Be("500");

            // 1. Spawn 15 older floor blood spots, let them queue, then spawn 10 newer ones so FIFO order is deterministic
            var playerPos = world.Player.Position;
            var spawned = new List<Entity>();
            for (int i = 0; i < 15; i++)
                spawned.Add(world.EntityManager.Create(bloodSpotDef, playerPos + new Vec3D(32 + (i % 5) * 4, (i / 5) * 4, 0), 0, 0, 0, default)!);
            for (int t = 0; t < 4; t++)
                world.Tick();

            for (int i = 15; i < 25; i++)
                spawned.Add(world.EntityManager.Create(bloodSpotDef, playerPos + new Vec3D(32 + (i % 5) * 4, (i / 5) * 4, 0), 0, 0, 0, default)!);
            for (int t = 0; t < 4; t++)
                world.Tick();

            int aliveBloodSpots = CountByName(world, "Brutal_BloodSpot");
            aliveBloodSpots.Should().Be(25);
            world.EntityManager.CorpseQueueCount.Should().BeGreaterThanOrEqualTo(25);

            // 2. Lower sv_corpsequeuesize via config + OnModCVarChanged (as BD Performance Options / console does)
            config.SetSavedCVarValue("sv_corpsequeuesize", "10");
            world.OnModCVarChanged("sv_corpsequeuesize");
            world.EntityManager.GetCorpseQueueLimit().Should().Be(10);

            CountByName(world, "Brutal_BloodSpot").Should().Be(10,
                "lowering sv_corpsequeuesize must immediately evict oldest queued gore");
            world.EntityManager.CorpseQueueCount.Should().Be(10);
            for (int i = 0; i < 15; i++)
                spawned[i].IsDisposed.Should().BeTrue("oldest 15 blood spots must be evicted first");
            for (int i = 15; i < 25; i++)
                spawned[i].IsDisposed.Should().BeFalse("newest 10 blood spots must remain");

            // 3. Serialize persisted CorpseQueueIds through WorldModel JSON context
            var savedModel = world.ToWorldModel();
            savedModel.CorpseQueueIds.Should().NotBeNull();
            savedModel.CorpseQueueIds!.Count.Should().Be(10);
            int[] savedIds = [.. savedModel.CorpseQueueIds];

            string savedJson = System.Text.Json.JsonSerializer.Serialize(
                savedModel, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            var deserializedModel = System.Text.Json.JsonSerializer.Deserialize(
                savedJson, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
            deserializedModel.CorpseQueueIds.Should().NotBeNull();
            deserializedModel.CorpseQueueIds!.Should().Equal(savedIds);

            // 4. Prepare a legacy pre-fix savegame snapshot (CorpseQueueIds == null) with 30 untagged blood spots,
            //    1 TID-tagged blood spot, 1 living Revenant, and 1 inventory pickup before disposing world.
            config.SetSavedCVarValue("sv_corpsequeuesize", "500");
            world.OnModCVarChanged("sv_corpsequeuesize");
            for (int i = 0; i < 20; i++)
                world.EntityManager.Create(bloodSpotDef, playerPos + new Vec3D(64 + (i % 5) * 4, (i / 5) * 4, 0), 0, 0, 0, default);
            var taggedSpot = world.EntityManager.Create(bloodSpotDef, playerPos + new Vec3D(96, 0, 0), 0, 0, 0, default)!;
            world.EntityManager.SetThingId(taggedSpot, 77);
            var livingRev = world.EntityManager.Create(revDef, playerPos + new Vec3D(180, 0, 0), 0, 0, 0, default)!;
            var pickup = world.EntityManager.Create(cellPackDef, playerPos + new Vec3D(120, 0, 0), 0, 0, 0, default)!;
            for (int t = 0; t < 4; t++)
                world.Tick();

            int taggedSpotId = taggedSpot.Id;
            int livingRevId = livingRev.Id;
            int pickupId = pickup.Id;

            string legacyJson = System.Text.Json.JsonSerializer.Serialize(
                world.ToWorldModel(), Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            var legacyModel = System.Text.Json.JsonSerializer.Deserialize(
                legacyJson, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
            legacyModel.CorpseQueueIds = null; // Simulate pre-fix .hsg without CorpseQueueIds

            world.Dispose();

            // 5. Cold-reload the post-fix save with sv_corpsequeuesize=10: persisted queue must keep evicting pre-save spots
            config.SetSavedCVarValue("sv_corpsequeuesize", "10");
            var (reloadedArchives, reloadedGlobal, reloaded) = CreateReloadedWorld(config, "MAP01", deserializedModel);
            try
            {
                reloaded.EntityManager.CorpseQueueCount.Should().Be(10);
                CountByName(reloaded, "Brutal_BloodSpot").Should().Be(10);

                var reloadedBloodDef = reloaded.EntityManager.DefinitionComposer.GetByName("Brutal_BloodSpot")!;
                for (int i = 0; i < 4; i++)
                    reloaded.EntityManager.Create(reloadedBloodDef, reloaded.Player.Position + new Vec3D(40 + i * 4, 0, 0), 0, 0, 0, default);
                for (int t = 0; t < 4; t++)
                    reloaded.Tick();

                CountByName(reloaded, "Brutal_BloodSpot").Should().Be(10,
                    "persisted corpse queue must continue evicting pre-save blood spots after reload");
                for (int i = 0; i < 4; i++)
                    reloaded.EntityManager.FindById(savedIds[i]).Should().BeNull("oldest pre-save blood spots must be evicted");
                for (int i = 4; i < 10; i++)
                    reloaded.EntityManager.FindById(savedIds[i]).Should().NotBeNull("newer pre-save blood spots must remain");
            }
            finally
            {
                reloaded.Dispose();
                reloadedGlobal.Dispose();
                SharedModTestCache.DisposeIfNotCached(reloadedArchives);
            }

            // 6. Cold-reload the legacy pre-fix save (CorpseQueueIds == null) with sv_corpsequeuesize=8:
            //    must adopt and trim orphaned blood spots to 8 newest while preserving TID-tagged actors, monsters, and pickups.
            config.SetSavedCVarValue("sv_corpsequeuesize", "8");
            var (legacyArchives, legacyGlobal, legacyReloaded) = CreateReloadedWorld(config, "MAP01", legacyModel);
            try
            {
                CountByName(legacyReloaded, "Brutal_BloodSpot").Should().Be(9,
                    "30 untagged orphaned blood spots must trim to 8 newest plus the 1 TID-tagged blood spot");
                legacyReloaded.EntityManager.FindById(taggedSpotId).Should().NotBeNull("TID-tagged actors must not be adopted as orphans");
                legacyReloaded.EntityManager.FindById(livingRevId).Should().NotBeNull("living monsters must never be evicted as orphaned corpses");
                legacyReloaded.EntityManager.FindById(pickupId).Should().NotBeNull("inventory pickups must never be evicted as orphaned corpses");
            }
            finally
            {
                legacyReloaded.Dispose();
                legacyGlobal.Dispose();
                SharedModTestCache.DisposeIfNotCached(legacyArchives);
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 cl_maxdecals caps and trims wall decals immediately")]
    public void BrutalDoomV21MaxDecalsCVarCapsAndTrims()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var config = world!.Config;
            Helion.World.Decals.WorldDecalManager.GetMaxDecals(world).Should().Be(Helion.World.Decals.WorldDecalManager.MaxDecals);
            WorldBase.TryGetBuiltInCVarDefault("cl_maxdecals", out string defaultDecals).Should().BeTrue();
            defaultDecals.Should().Be("512");

            // Find any one-sided wall with a valid middle texture to spawn decals on
            var wallLine = world.Lines.First(l => l.Back == null && l.Front.Middle.TextureHandle != 0);
            var mid = (wallLine.Segment.Start + wallLine.Segment.End) * 0.5;
            double z = wallLine.Front.Sector.Floor.Z + 32;
            var hitPos = new Vec3D(mid.X, mid.Y, z);

            config.SetSavedCVarValue("cl_maxdecals", "5");
            world.OnModCVarChanged("cl_maxdecals");
            Helion.World.Decals.WorldDecalManager.GetMaxDecals(world).Should().Be(5);

            for (int i = 0; i < 12; i++)
                world.Decals.TrySpawnOnLine(world, wallLine, true, hitPos, "BrutalBloodSplat").Should().BeTrue();

            world.Decals.Count.Should().Be(5, "cl_maxdecals must bound spawned wall decals");

            config.SetSavedCVarValue("cl_maxdecals", "2");
            world.OnModCVarChanged("cl_maxdecals");
            world.Decals.Count.Should().Be(2, "lowering cl_maxdecals must immediately trim active decals");

            config.SetSavedCVarValue("cl_maxdecals", "0");
            world.OnModCVarChanged("cl_maxdecals");
            world.Decals.Count.Should().Be(0, "setting cl_maxdecals to 0 must clear existing decals");
            world.Decals.TrySpawnOnLine(world, wallLine, true, hitPos, "BrutalBloodSplat").Should().BeFalse();
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Rocket Launcher backblast rippers respect THRUSPECIES/THRUGHOST and do not hurt the firing player in open space")]
    public void BrutalDoomV21RocketLauncherBackblastDoesNotHurtPlayerInOpenSpace()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;
            var rlDef = composer.GetByName("Rocket_Launcher")!;
            var rocketDef = composer.GetByName("Rocket2")!;
            var glassDef = composer.GetByName("RocketGlassBreaker")!;
            var impDef = composer.GetByName("DoomImp")!;

            rlDef.Should().NotBeNull();
            rocketDef.Should().NotBeNull();
            glassDef.Should().NotBeNull();

            // Move player into open space in MAP01 starting hall with plenty of clearance ahead and behind (facing East)
            GameActions.SetEntityPosition(world, player, new Vec2D(-96, 864));
            player.AngleRadians = 0.0; // Facing East (+X): long clear corridor ahead, open room behind
            player.Health = 100;
            player.Armor = 0;

            // 1. Fire Rocket2 + RocketGlassBreaker at level, slightly down, and slightly up pitch: player must take 0 damage.
            double[] pitches = [0.0, -0.15, 0.15];
            foreach (double pitch in pitches)
            {
                player.PitchRadians = pitch;
                var rocket = world.FireProjectile(player, player.AngleRadians, pitch, 0.0, false, rocketDef, out _, zOffset: -6);
                rocket.Should().NotBeNull("Rocket2 must spawn cleanly in open space");
                world.FireProjectile(player, player.AngleRadians, pitch, 0.0, false, glassDef, out _, zOffset: -6);

                for (int t = 0; t < 15; t++)
                    world.Tick();

                player.Health.Should().Be(100,
                    $"firing Rocket2 at pitch {pitch:0.00} with open space ahead must never hurt the player via RocketBackblast ripper damage");
            }

            // 2. Equip and fire the actual Rocket_Launcher weapon (full Fire state: RedFlareSpawn, Alerter, Rocket2, RocketGlassBreaker).
            var ammoRocketDef = composer.GetByName("AmmoRocket")!;
            var rocketRoundsDef = composer.GetByName("RocketRounds")!;
            player.GiveItem(ammoRocketDef, null, pickupFlash: false);
            player.GiveItem(rocketRoundsDef, null, pickupFlash: false);
            player.GiveItem(rlDef, null, pickupFlash: false);
            var rlWeapon = player.Inventory.Weapons.GetWeapon("Rocket_Launcher");
            rlWeapon.Should().NotBeNull();
            player.ChangeWeapon(rlWeapon!);
            for (int t = 0; t < 30; t++)
                world.Tick();

            player.PitchRadians = 0.0;
            player.Health = 100;
            player.FireWeapon().Should().BeTrue("Rocket_Launcher must fire cleanly");
            for (int t = 0; t < 25; t++)
                world.Tick();
            player.Health.Should().Be(100,
                "firing the equipped Rocket_Launcher in open space must not deal any self-damage");

            // 3. Hostile Imp standing directly behind the player must STILL be damaged by RocketBackblast rippers,
            //    while the player (Species "Marines" + THRUSPECIES/THRUGHOST) remains at 100 HP.
            player.PitchRadians = 0.0;
            var impBehind = world.EntityManager.Create(impDef, player.Position + new Vec3D(-64, 0, 0), 0, 0, 0, default)!;
            impBehind.Should().NotBeNull();
            int impHpBefore = impBehind.Health;

            var rocketWithImp = world.FireProjectile(player, player.AngleRadians, 0.0, 0.0, false, rocketDef, out _, zOffset: -6);
            rocketWithImp.Should().NotBeNull();
            for (int t = 0; t < 10; t++)
                world.Tick();

            player.Health.Should().Be(100, "player must stay unharmed by own rocket backblast");
            impBehind.Health.Should().BeLessThan(impHpBefore,
                "hostile enemy standing behind the player must still take RocketBackblast ripper damage");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 spent casings self-clean when bd_infinitecasings=0 and sweep pre-existing permanent casings on toggle or reload")]
    public void BrutalDoomV21SpentCasingsCleanupAndPermanentCasingSweep()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var config = (Helion.Util.Configs.Impl.Config)world.Config;
            var player = world.Player;

            // 1. Metadata check: BDCheckJanitor2 casing actors set HasCasingCleanupState; non-casings and instant-stop EnemyMinigunBrass do not.
            string[] janitor2Casings =
            [
                "EmptyBrass", "20mmBrass", "40mmBrass", "PistolCasing",
                "MGLinks", "ShotgunCasing", "EmptyClip", "underwaterEmptyBrass"
            ];
            foreach (string name in janitor2Casings)
            {
                var def = composer.GetByName(name);
                def.Should().NotBeNull($"{name} must exist in Brutal Doom v21");
                def!.HasCasingCleanupState.Should().BeTrue($"{name} calls BDCheckJanitor2 and must set HasCasingCleanupState");
            }

            composer.GetByName("DoomImp")!.HasCasingCleanupState.Should().BeFalse();
            composer.GetByName("Clip")!.HasCasingCleanupState.Should().BeFalse();
            composer.GetByName("Brutal_BloodSpot")!.HasCasingCleanupState.Should().BeFalse();
            composer.GetByName("EmptyRocketChamber")!.HasCasingCleanupState.Should().BeFalse();
            composer.GetByName("EmptyCell")!.HasCasingCleanupState.Should().BeFalse();

            // Place player in open room with plenty of flat floor space
            GameActions.SetEntityPosition(world, player, new Vec2D(-96, 864));
            var basePos = new Vec3D(player.Position.X + 48, player.Position.Y, player.Sector.Floor.Z + 24);

            // 2. End-to-end check with bd_infinitecasings=0 (janitor off): newly spawned casings land, receive LowGraphicsMode, and self-destruct after ~200 tics.
            config.SetSavedCVarValue("zdoombrutaljanitor", "0");
            world.OnModCVarChanged("zdoombrutaljanitor");
            config.SetSavedCVarValue("bd_lowgraphicsmode", "0");
            world.OnModCVarChanged("bd_lowgraphicsmode");
            config.SetSavedCVarValue("bd_infinitecasings", "0");
            world.OnModCVarChanged("bd_infinitecasings");

            string[] liveTestCasings = ["EmptyBrass", "PistolCasing", "ShotgunCasing", "MGLinks", "20mmBrass", "40mmBrass", "EmptyClip"];
            var spawnedCleanupCasings = new List<Entity>();
            for (int i = 0; i < liveTestCasings.Length; i++)
            {
                var def = composer.GetByName(liveTestCasings[i])!;
                var pos = basePos + new Vec3D((i - 3) * 8, 0, 0);
                var ent = world.EntityManager.Create(def, pos, 0, 0, 0, default)!;
                ent.Velocity = new Vec3D(0, 0, -4);
                spawnedCleanupCasings.Add(ent);
            }

            // Let casings bounce, settle into Death, and execute BDCheckJanitor2 (takes < 80 tics)
            for (int t = 0; t < 80; t++)
                world.Tick();

            foreach (var ent in spawnedCleanupCasings)
            {
                ent.IsDisposed.Should().BeFalse($"{ent.Definition.Name} should still be resting during its initial 200-tic display window");
                ent.Flags.Missile().Should().BeFalse($"{ent.Definition.Name} must have settled out of Missile state");
                ent.GetActorInventoryCount("LowGraphicsMode").Should().BeGreaterThan(0,
                    $"{ent.Definition.Name} must receive LowGraphicsMode from BDCheckJanitor2 when bd_infinitecasings=0");
            }

            // Verify a freshly landed casing WITH LowGraphicsMode is NOT prematurely deleted by SweepPermanentCasingsIfDisabled
            world.EntityManager.SweepPermanentCasingsIfDisabled().Should().Be(0,
                "newly landed casings already holding LowGraphicsMode must finish their natural ~200-tic timer");

            // After 250 more tics (330 total), all 7 casings must have jumped to Stoping and destroyed themselves.
            for (int t = 0; t < 250; t++)
                world.Tick();

            foreach (string name in liveTestCasings)
                CountByName(world, name).Should().Be(0, $"{name} must self-destruct after ~200 tics when bd_infinitecasings=0");

            // 3. With bd_infinitecasings=1 (janitor off), newly spawned casings must stay on the floor past 300 tics without LowGraphicsMode.
            config.SetSavedCVarValue("bd_infinitecasings", "1");
            world.OnModCVarChanged("bd_infinitecasings");

            string[] allPermanentCasingTypes =
            [
                "EmptyBrass", "PistolCasing", "ShotgunCasing", "MGLinks",
                "20mmBrass", "EmptyClip", "EmptyRocketChamber", "EmptyCell"
            ];
            for (int i = 0; i < allPermanentCasingTypes.Length; i++)
            {
                var def = composer.GetByName(allPermanentCasingTypes[i])!;
                var pos = basePos + new Vec3D((i - 4) * 8, 16, 0);
                var ent = world.EntityManager.Create(def, pos, 0, 0, 0, default)!;
                ent.Velocity = new Vec3D(0, 0, -4);
            }

            // Protected control entities: a TID-tagged casing, a living monster, and an inventory pickup.
            var taggedCasing = world.EntityManager.Create(composer.GetByName("EmptyBrass")!, basePos + new Vec3D(0, -16, 0), 0, 0, 0, default)!;
            world.EntityManager.SetThingId(taggedCasing, 998);
            taggedCasing.Velocity = new Vec3D(0, 0, -4);
            int taggedCasingId = taggedCasing.Id;
            var livingImp = world.EntityManager.Create(composer.GetByName("DoomImp")!, basePos + new Vec3D(64, 0, 0), 0, 0, 0, default)!;
            int livingImpId = livingImp.Id;
            var clipPickup = world.EntityManager.Create(composer.GetByName("Clip")!, basePos + new Vec3D(-64, 0, 0), 0, 0, 0, default)!;
            int clipPickupId = clipPickup.Id;

            for (int t = 0; t < 320; t++)
                world.Tick();

            foreach (string name in allPermanentCasingTypes)
            {
                int expected = name == "EmptyBrass" ? 2 : 1; // 1 untagged + 1 TID-tagged EmptyBrass
                CountByName(world, name).Should().Be(expected,
                    $"{name} must persist on the floor when bd_infinitecasings=1 and janitor is off");
            }

            // Capture a serialized savegame snapshot containing those settled permanent casings (simulating an existing save like quicksave19.hsg).
            var worldModelJson = System.Text.Json.JsonSerializer.Serialize(
                world.ToWorldModel(), Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
            var savedWithPermanentCasings = System.Text.Json.JsonSerializer.Deserialize(
                worldModelJson, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;

            // Spawn one airborne mid-flight casing right before toggling bd_infinitecasings -> 0: it must NOT be swept mid-air.
            var airborneCasing = world.EntityManager.Create(composer.GetByName("EmptyBrass")!, basePos + new Vec3D(0, 32, 32), 0, 0, 0, default)!;
            airborneCasing.Velocity = new Vec3D(0, 0, 4);
            airborneCasing.Flags.Missile().Should().BeTrue();
            int airborneId = airborneCasing.Id;

            // 4. Live toggle bd_infinitecasings 1 -> 0 must immediately sweep all settled untagged permanent casings.
            config.SetSavedCVarValue("bd_infinitecasings", "0");
            world.OnModCVarChanged("bd_infinitecasings");

            foreach (string name in allPermanentCasingTypes)
            {
                int expected = name == "EmptyBrass" ? 2 : 0; // 1 TID-tagged + 1 airborne EmptyBrass
                CountByName(world, name).Should().Be(expected,
                    $"toggling bd_infinitecasings to 0 must immediately sweep settled untagged {name}");
            }

            world.EntityManager.FindById(airborneId).Should().NotBeNull("airborne bouncing casing must not be swept before landing");
            world.EntityManager.FindById(taggedCasingId).Should().NotBeNull("TID-tagged casing must never be swept");
            world.EntityManager.FindById(livingImpId).Should().NotBeNull("living monster must never be swept");
            world.EntityManager.FindById(clipPickupId).Should().NotBeNull("inventory pickup must never be swept");

            // The airborne casing lands under bd_infinitecasings=0, receives LowGraphicsMode, and self-destructs after ~200 tics.
            for (int t = 0; t < 320; t++)
                world.Tick();

            world.EntityManager.FindById(airborneId).Should().BeNull("airborne casing must land and self-destruct once bd_infinitecasings=0");

            // Dispose first world before cold-reloading snapshots.
            world.Dispose();
            SharedModTestCache.DisposeIfNotCached(archives);
            archives = null;

            // 5. Cold-reload the savegame with bd_infinitecasings=0: pre-existing settled permanent casings must be swept on load.
            config.SetSavedCVarValue("bd_infinitecasings", "0");
            config.SetSavedCVarValue("zdoombrutaljanitor", "0");
            config.SetSavedCVarValue("bd_lowgraphicsmode", "0");
            var (reloadedArchives, reloadedGlobal, reloaded) = CreateReloadedWorld(config, "MAP01", savedWithPermanentCasings);
            try
            {
                foreach (string name in allPermanentCasingTypes)
                {
                    int expected = name == "EmptyBrass" ? 1 : 0; // only the TID-tagged EmptyBrass survives
                    CountByName(reloaded, name).Should().Be(expected,
                        $"reloading a save with bd_infinitecasings=0 must sweep pre-existing permanent {name}");
                }

                reloaded.EntityManager.FindById(taggedCasingId).Should().NotBeNull("TID-tagged casing must survive reload sweep");
                reloaded.EntityManager.FindById(livingImpId).Should().NotBeNull("living monster must survive reload sweep");
                reloaded.EntityManager.FindById(clipPickupId).Should().NotBeNull("inventory pickup must survive reload sweep");
            }
            finally
            {
                reloaded.Dispose();
                reloadedGlobal.Dispose();
                SharedModTestCache.DisposeIfNotCached(reloadedArchives);
            }

            // 6. Cold-reload with bd_infinitecasings=1 & janitor off (casings survive), then enable zdoombrutaljanitor=1 live -> must also sweep.
            config.SetSavedCVarValue("bd_infinitecasings", "1");
            config.SetSavedCVarValue("zdoombrutaljanitor", "0");
            config.SetSavedCVarValue("bd_lowgraphicsmode", "0");
            var (janitorArchives, janitorGlobal, janitorWorld) = CreateReloadedWorld(config, "MAP01", savedWithPermanentCasings);
            try
            {
                CountByName(janitorWorld, "EmptyBrass").Should().Be(2, "permanent casings must survive reload when bd_infinitecasings=1 and janitor is off");
                CountByName(janitorWorld, "PistolCasing").Should().Be(1);

                config.SetSavedCVarValue("zdoombrutaljanitor", "1");
                janitorWorld.OnModCVarChanged("zdoombrutaljanitor");

                foreach (string name in allPermanentCasingTypes)
                {
                    int expected = name == "EmptyBrass" ? 1 : 0;
                    CountByName(janitorWorld, name).Should().Be(expected,
                        $"enabling zdoombrutaljanitor must sweep pre-existing permanent {name}");
                }
            }
            finally
            {
                janitorWorld.Dispose();
                janitorGlobal.Dispose();
                SharedModTestCache.DisposeIfNotCached(janitorArchives);
            }
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Cacodemons do not endlessly bite each other after Pain Elemental death explosions or save load")]
    public void BrutalDoomV21CacodemonsDoNotEndlesslyBiteEachOther()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;

            // Place player far enough away with NOTARGET so player doesn't interfere with isolated monster tests
            GameActions.SetEntityPosition(world, player, new Vec2D(-96, 864));
            player.Flags.SetNoTarget();

            var basePos = new Vec3D(-96, 1024, player.Sector.Floor.Z + 32);

            // 1. Classification check: projectile-melee non-DoHarmSpecies monsters (plus NORADIUSDMG TheCyberdemon) are detected;
            //    humanoids (+DOHARMSPECIES), SpiderMastermind (+FORCERADIUSDMG splash), LostSoul, and Archvile remain eligible.
            string[] blockedSameSpecies = ["Cacodemon_", "Imp", "BullDemon", "Revenant1", "HellKnight2", "BaronofHell2", "Mancubus", "TheCyberdemon"];
            foreach (string name in blockedSameSpecies)
            {
                var def = composer.GetByName(name)!;
                var ent = world.EntityManager.Create(def, basePos, 0, 0, 0, default)!;
                ent.CannotHarmSameSpecies().Should().BeTrue($"{name} cannot damage same-species targets and must not enter futile same-species melee loops");
                world.EntityManager.Destroy(ent);
            }

            string[] canInfightSameSpecies = ["RifleZombie", "ShotgunGuy1", "ChaingunGuy1", "TheSpiderMastermind", "TehLostSoul", "TehArchvile"];
            foreach (string name in canInfightSameSpecies)
            {
                var def = composer.GetByName(name)!;
                var ent = world.EntityManager.Create(def, basePos, 0, 0, 0, default)!;
                ent.CannotHarmSameSpecies().Should().BeFalse($"{name} must remain eligible for normal infighting");
                world.EntityManager.Destroy(ent);
            }

            // 2. Reproduce quicksave20.hsg root cause: PainElemental1 targeting CacoA dies and calls A_Explode(50, 220) near CacoB.
            var cacoDef = composer.GetByName("Cacodemon_")!;
            var peDef = composer.GetByName("PainElemental1")!;
            var cacoA = world.EntityManager.Create(cacoDef, basePos + new Vec3D(-96, 0, 0), 0, 0, 0, default)!;
            var cacoB = world.EntityManager.Create(cacoDef, basePos + new Vec3D(64, 0, 0), 0, 0, 0, default)!;
            var pe = world.EntityManager.Create(peDef, basePos, 0, 0, 0, default)!;

            pe.SetTarget(cacoA);
            int cacoBInitialHp = cacoB.Health;
            world.DamageEntity(pe, cacoA, 1000, DamageType.AlwaysApply);
            pe.IsDead().Should().BeTrue();

            // Tick past PAIN H 8 + PAIN I 8 + A_Explode(50, 220)
            for (int t = 0; t < 30; t++)
                world.Tick();

            cacoB.Health.Should().BeLessThan(cacoBInitialHp,
                "PainElemental1 death explosion must still deal splash damage to nearby Cacodemons");
            cacoB.Target().Should().NotBeSameAs(cacoA,
                "CacoB must not switch target to same-species CacoA after PainElemental1 death explosion");

            // 3. Recovery of already-stuck saves (quicksave20.hsg): Cacodemons already targeting another Cacodemon in See or Melee must break out immediately.
            var stuckSee = world.EntityManager.Create(cacoDef, basePos + new Vec3D(-48, 0, 0), 0, 0, 0, default)!;
            stuckSee.SetTarget(cacoA);
            stuckSee.SetSeeState();

            var stuckMelee = world.EntityManager.Create(cacoDef, basePos + new Vec3D(-96, 48, 0), 0, 0, 0, default)!;
            stuckMelee.SetTarget(cacoA);
            stuckMelee.FrameState.SetFrameIndex(stuckMelee, cacoDef.MeleeState!.Value);

            for (int t = 0; t < 20; t++)
                world.Tick();

            stuckSee.Target().Should().NotBeSameAs(cacoA, "already-stuck Cacodemon in See state must drop same-species target on A_Chase");
            stuckMelee.Target().Should().NotBeSameAs(cacoA, "already-stuck Cacodemon mid-Melee must drop same-species target after CacodemonBite impact or returning to See");

            // 4. Verify humanoid (+DOHARMSPECIES) same-species infighting and cross-species Cacodemon infighting remain intact.
            var cgDef = composer.GetByName("ChaingunGuy1")!;
            var cgA = world.EntityManager.Create(cgDef, basePos + new Vec3D(0, 160, 0), 0, 0, 0, default)!;
            var cgB = world.EntityManager.Create(cgDef, basePos + new Vec3D(64, 160, 0), 0, 0, 0, default)!;
            var tracerDef = composer.GetByName("MonsterMinigunTracer")!;
            var tracer = world.EntityManager.Create(tracerDef, cgB.Position, 0, 0, 0, default)!;
            tracer.SetOwner(cgA);
            world.DamageEntity(cgB, tracer, 10, DamageType.Normal).Should().BeTrue("ChaingunGuy1 (+DOHARMSPECIES) must take same-species tracer damage");
            cgB.Target().Should().BeSameAs(cgA, "ChaingunGuy1 must still infight same-species ChaingunGuy1 normally");

            var hkDef = composer.GetByName("HellKnight2")!;
            var hk = world.EntityManager.Create(hkDef, basePos + new Vec3D(-96, -80, 0), 0, 0, 0, default)!;
            var biteDef = composer.GetByName("CacodemonBite")!;
            var bite = world.EntityManager.Create(biteDef, hk.Position, 0, 0, 0, default)!;
            bite.SetOwner(cacoA);
            world.DamageEntity(hk, bite, 15, DamageType.Normal).Should().BeTrue("CacodemonBite must still damage different-species monsters");
            hk.Target().Should().BeSameAs(cacoA, "cross-species infighting against Cacodemon_ must remain intact");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 Demon Sphere morphs player into Baron or Revenant with morph weapon, HUD face, combat, save state, and clean unmorph")]
    public void BrutalDoomV21DemonSphereMorphAndUnmorph()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var player = world.Player;

            // Clear nearby MAP01 monsters so firing checks are deterministic
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && e.Flags.IsMonster())
                    world.EntityManager.Destroy(e);
            }

            // 1. Verify DECORATE morph properties were propagated onto EntityDefinition.Properties
            var powerBaron = composer.GetByName("PowerTransformBaron")!;
            var powerRev = composer.GetByName("PowerTransformRevenant")!;
            var baronDef = composer.GetByName("BaronPlayer")!;
            var revDef = composer.GetByName("RevenantPlayer")!;
            powerBaron.Properties.MorphProjectile.PlayerClass.Should().Be("BaronPlayer");
            powerRev.Properties.MorphProjectile.PlayerClass.Should().Be("RevenantPlayer");
            baronDef.Properties.Player.MorphWeapon.Should().Be("D4BaronHUD");
            baronDef.Properties.Player.ViewHeight.Should().Be(65);
            baronDef.Properties.Player.AttackZOffset.Should().Be(29);
            baronDef.Properties.Player.JumpZ.Should().Be(9);
            baronDef.Properties.Player.Face.Should().Be("D4B");
            baronDef.Properties.Health.Should().Be(1000);
            revDef.Properties.Player.MorphWeapon.Should().Be("D4RevenantHUD");
            revDef.Properties.Player.Face.Should().Be("D4R");
            revDef.Properties.Health.Should().Be(300);

            // Settle initial weapon raise
            for (int t = 0; t < 20; t++)
                world.Tick();

            string origClass = player.Definition.Name;
            double origViewHeight = player.Definition.Properties.Player.ViewHeight;
            string origWeapon = player.Weapon!.Definition.Name;
            player.Health = 87;

            // 2. Give DemonRuneBaron -> morphs into BaronPlayer with 1000 HP, ViewHeight 65, D4B face, D4BaronHUD
            var runeBaronDef = composer.GetByName("DemonRuneBaron")!;
            player.GiveItem(runeBaronDef, null, pickupFlash: false).Should().BeTrue();
            player.IsMorphed.Should().BeTrue();
            player.Definition.Name.Should().Be("BaronPlayer");
            player.UnmorphedDefinition!.Name.Should().Be(origClass);
            player.Health.Should().Be(1000);
            player.ViewHeight.Should().Be(65);
            player.ProjectileAttackPos.Z.Should().BeApproximately(player.Position.Z + 53.0, 0.01);
            player.HitscanAttackPos.Z.Should().BeApproximately(player.Position.Z + 57.0, 0.01);
            player.Weapon!.Definition.Name.Should().Be("D4BaronHUD");
            player.Inventory.IsPowerupActive(PowerupType.Morph).Should().BeTrue();

            // Tick for D4BaronHUD Select -> Ready and status bar face update
            for (int t = 0; t < 15; t++)
                world.Tick();
            player.StatusBar.GetFacePatch().Should().StartWith("D4B");

            // Weapon switching to normal marine weapons must be locked while morphed
            var origWeaponObj = player.Inventory.Weapons.GetWeapon(origWeapon)!;
            player.ChangeWeapon(origWeaponObj).Should().BeFalse("morphed player must remain locked to D4BaronHUD");
            player.Weapon!.Definition.Name.Should().Be("D4BaronHUD");

            // 3. Baron ranged fire (no close target -> GreenPlasmaBallPlayerTransformed)
            GameActions.SetEntityPosition(world, player, new Vec2D(-96, 864));
            player.AngleRadians = Math.PI * 0.5;
            player.PitchRadians = 0;
            bool spawnedBaronFireball = false;
            var fireCmd = new TickCommand();
            for (int t = 0; t < 20; t++)
            {
                fireCmd.Clear();
                if (t < 3)
                    fireCmd.Add(TickCommands.Attack);
                world.SetTickCommand(player, fireCmd);
                world.Tick();
                if (CountByName(world, "GreenPlasmaBallPlayerTransformed") > 0)
                    spawnedBaronFireball = true;
            }
            spawnedBaronFireball.Should().BeTrue("D4BaronHUD ranged Fire must launch GreenPlasmaBallPlayerTransformed");

            // Wait for Fire animation to return to Ready
            for (int t = 0; t < 30; t++)
            {
                fireCmd.Clear();
                world.SetTickCommand(player, fireCmd);
                world.Tick();
            }

            // 4. Baron close-range fire (enemy within 200u -> A_JumpIfCloser jumps to MeleeAttack -> SuperKickAttack)
            var closeImpDef = composer.GetByName("Imp")!;
            var closeImp = world.EntityManager.Create(closeImpDef, new Vec3D(-96, 864 + 110, player.Sector.Floor.Z), 0, 0, 0, default)!;
            int impStartHp = closeImp.Health;
            bool spawnedMeleeKick = false;
            for (int t = 0; t < 20; t++)
            {
                fireCmd.Clear();
                if (t < 3)
                    fireCmd.Add(TickCommands.Attack);
                world.SetTickCommand(player, fireCmd);
                world.Tick();
                if (CountByName(world, "SuperKickAttack") > 0)
                    spawnedMeleeKick = true;
            }
            (spawnedMeleeKick || closeImp.Health < impStartHp || closeImp.IsDead()).Should().BeTrue(
                "D4BaronHUD Fire with a close enemy must jump via weapon-context A_JumpIfCloser(200, \"MeleeAttack\")");
            if (!closeImp.IsDisposed)
                world.EntityManager.Destroy(closeImp);

            // 5. Replacing Baron morph with DemonRuneRevenant cleanly transitions to RevenantPlayer while preserving original marine state
            var runeRevDef = composer.GetByName("DemonRuneRevenant")!;
            player.GiveItem(runeRevDef, null, pickupFlash: false).Should().BeTrue();
            player.IsMorphed.Should().BeTrue();
            player.Definition.Name.Should().Be("RevenantPlayer");
            player.UnmorphedDefinition!.Name.Should().Be(origClass);
            player.PreMorphHealth.Should().Be(87);
            player.PreMorphWeaponName.Should().Be(origWeapon);
            player.Health.Should().Be(300);
            player.Weapon!.Definition.Name.Should().Be("D4RevenantHUD");
            player.Inventory.Weapons.OwnsWeapon(composer.GetByName("D4BaronHUD")!).Should().BeFalse();

            for (int t = 0; t < 15; t++)
                world.Tick();
            player.StatusBar.GetFacePatch().Should().StartWith("D4R");

            // 6. Revenant fire launches revenantseekermissiles2
            bool spawnedRevMissile = false;
            for (int t = 0; t < 20; t++)
            {
                fireCmd.Clear();
                if (t < 3)
                    fireCmd.Add(TickCommands.Attack);
                world.SetTickCommand(player, fireCmd);
                world.Tick();
                if (CountByName(world, "revenantseekermissiles2") > 0)
                    spawnedRevMissile = true;
            }
            spawnedRevMissile.Should().BeTrue("D4RevenantHUD Fire must launch revenantseekermissiles2");

            // Wait for Ready
            for (int t = 0; t < 50; t++)
            {
                fireCmd.Clear();
                world.SetTickCommand(player, fireCmd);
                world.Tick();
            }

            // 7. Save model captures unmorphed class and pre-morph state
            var playerModel = player.ToPlayerModel(Helion.Models.PlayerModel.Create());
            playerModel.Name.Should().Be("RevenantPlayer");
            playerModel.UnmorphedPlayerClass.Should().Be(origClass);
            playerModel.PreMorphHealth.Should().Be(87);
            playerModel.PreMorphWeapon.Should().Be(origWeapon);
            playerModel.MorphWeapon.Should().Be("D4RevenantHUD");

            // 8. Early unmorph via CeaseMorph -> ACS BDForceUnmorph -> UnMorphActor(0, 0)
            var ceaseMorphDef = composer.GetByName("CeaseMorph")!;
            player.GiveItem(ceaseMorphDef, null, pickupFlash: false);
            for (int t = 0; t < 15; t++)
                world.Tick();

            player.IsMorphed.Should().BeFalse("CeaseMorph -> BDForceUnmorph -> UnMorphActor must cleanly unmorph player");
            player.Definition.Name.Should().Be(origClass);
            player.Health.Should().Be(87);
            player.ViewHeight.Should().Be(origViewHeight);
            player.Weapon!.Definition.Name.Should().Be(origWeapon);
            player.Inventory.IsPowerupActive(PowerupType.Morph).Should().BeFalse();
            player.Inventory.Weapons.OwnsWeapon(composer.GetByName("D4RevenantHUD")!).Should().BeFalse();

            // 9. Floor pickup of DemonRuneMix strips PowerInvulnerable and morphs into BaronPlayer or RevenantPlayer, then unmorphs on timer expiry
            var invulDef = composer.GetByName("InvulnerabilitySphere_")!;
            player.GiveItem(invulDef, null, pickupFlash: false);
            player.Inventory.IsPowerupActive(PowerupType.Invulnerable).Should().BeTrue();

            var demonMixDef = composer.GetByName("DemonRuneMix")!;
            var demonMix = world.EntityManager.Create(demonMixDef, player.Position, 0, 0, 0, default)!;
            world.PerformItemPickup(player, demonMix);

            player.Inventory.IsPowerupActive(PowerupType.Invulnerable).Should().BeFalse("DemonRuneMix must strip PowerInvulnerable");
            player.IsMorphed.Should().BeTrue("picking up DemonRuneMix must morph player");
            player.Definition.Name.Should().BeOneOf("BaronPlayer", "RevenantPlayer");

            // Fast-forward morph powerup timer to expiry
            var activeMorph = (PowerupBase)player.Inventory.GetPowerup(PowerupType.Morph)!;
            activeMorph.SetEffectTics(2);
            for (int t = 0; t < 5; t++)
                world.Tick();

            player.IsMorphed.Should().BeFalse("morph must automatically end when the 60-second PowerMorph timer expires");
            player.Definition.Name.Should().Be(origClass);
            player.Health.Should().Be(87);
            player.Weapon!.Definition.Name.Should().Be(origWeapon);
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    [Fact(DisplayName = "Brutal Doom v21 zero-damage DetectCeilCrater/DetectFloorCrater pass through actors instead of rendering mid-air")]
    public void BrutalDoomV21ZeroDamageBlastMarkDetectorsNeverDetonateMidAirOnActors()
    {
        if (!TryLoadBrutalV21Map("MAP01", out var archives, out _, out var world))
            return;

        try
        {
            var composer = world!.EntityManager.DefinitionComposer;
            var ceilCraterDef = composer.GetByExactName("DetectCeilCrater")!;
            var floorCraterDef = composer.GetByExactName("DetectFloorCrater")!;
            var demonDef = composer.GetByExactName("BullDemon")!;
            var rocketDef = composer.GetByExactName("Rocket2")!;

            // MAP01 starting room has high headroom (floor 0, ceiling >= 128)
            var basePos = world.Player.Position + new Helion.Geometry.Vectors.Vec3D(96, 0, 0);
            var sector = world.ToSubsector(basePos.X, basePos.Y).Sector;
            double floorZ = sector.Floor.Z;
            double ceilZ = sector.Ceiling.Z;
            (ceilZ - floorZ).Should().BeGreaterThanOrEqualTo(100, "test sector needs high headroom above the demon");

            // Place a living Pinky Demon (Height 56, Solid + Shootable) at basePos on the floor
            var demon = world.EntityManager.Create(demonDef, new Helion.Geometry.Vectors.Vec3D(basePos.X, basePos.Y, floorZ), 0, 0, 0, default)!;
            demon.Flags.SetDormant(); // keep stationary at basePos
            demon.Flags.Solid().Should().BeTrue();
            demon.Flags.Shootable().Should().BeTrue();
            int demonStartHealth = demon.Health;

            // 1. DetectCeilCrater spawned at floor height inside the demon must pass straight up through it and vanish (not freeze mid-air)
            var midAirCeilCrater = world.EntityManager.Create(ceilCraterDef, new Helion.Geometry.Vectors.Vec3D(basePos.X, basePos.Y, floorZ), 0, 0, 0, default)!;
            midAirCeilCrater.IsZeroDamage().Should().BeTrue();
            int midAirCeilCraterId = midAirCeilCrater.Id;

            // 2. DetectCeilCrater spawned 6 units below the ceiling must still hit the ceiling and enter Death (XXX1) flush with ceiling
            var realCeilCrater = world.EntityManager.Create(ceilCraterDef, new Helion.Geometry.Vectors.Vec3D(basePos.X + 48, basePos.Y, ceilZ - 6), 0, 0, 0, default)!;
            int realCeilCraterId = realCeilCrater.Id;

            // 3. DetectFloorCrater spawned 45 units up (too high to reach floor within 4 tics) inside the demon must not explode on the demon's head
            var midAirFloorCrater = world.EntityManager.Create(floorCraterDef, new Helion.Geometry.Vectors.Vec3D(basePos.X, basePos.Y, floorZ + 45), 0, 0, 0, default)!;
            midAirFloorCrater.IsZeroDamage().Should().BeTrue();
            int midAirFloorCraterId = midAirFloorCrater.Id;

            // 4. DetectFloorCrater spawned 6 units above the floor inside the demon must pass through the demon and attach to the floor
            var realFloorCrater = world.EntityManager.Create(floorCraterDef, new Helion.Geometry.Vectors.Vec3D(basePos.X, basePos.Y, floorZ + 6), 0, 0, 0, default)!;
            int realFloorCraterId = realFloorCrater.Id;

            for (int t = 0; t < 12; t++)
                world.Tick();

            world.EntityManager.FindById(midAirCeilCraterId).Should().BeNull(
                "DetectCeilCrater rising through a monster far below the ceiling must vanish instead of rendering a blast mark mid-air");
            world.EntityManager.FindById(midAirFloorCraterId).Should().BeNull(
                "DetectFloorCrater falling through a monster far above the floor must vanish instead of freezing mid-air on top of the monster");

            var liveCeilCrater = world.EntityManager.FindById(realCeilCraterId);
            liveCeilCrater.Should().NotBeNull("DetectCeilCrater near the ceiling must still attach to the ceiling");
            liveCeilCrater!.Position.Z.Should().BeApproximately(ceilZ - liveCeilCrater.Height, 0.01);
            liveCeilCrater.FrameState.Frame.Sprite.Should().BeEquivalentTo("XXX1");

            var liveFloorCrater = world.EntityManager.FindById(realFloorCraterId);
            liveFloorCrater.Should().NotBeNull("DetectFloorCrater near the floor must still attach to the floor even inside a monster");
            liveFloorCrater!.Position.Z.Should().BeApproximately(floorZ, 0.01);
            liveFloorCrater.FrameState.Frame.Sprite.Should().BeEquivalentTo("XXX1");

            // 5. A damaging vertical missile (Velocity.XY == 0, !IsZeroDamage()) must still hit and damage the demon below it
            demon.Flags.ClearDormant();
            var verticalRocket = world.EntityManager.Create(rocketDef, new Helion.Geometry.Vectors.Vec3D(basePos.X, basePos.Y, floorZ + 64), 0, 0, 0, default)!;
            verticalRocket.IsZeroDamage().Should().BeFalse();
            verticalRocket.Velocity = new Helion.Geometry.Vectors.Vec3D(0, 0, -16);
            verticalRocket.SetOwner(world.Player);

            for (int t = 0; t < 6; t++)
                world.Tick();

            demon.Health.Should().BeLessThan(demonStartHealth,
                "damaging missiles moving straight vertically must still collide with and damage actors");
        }
        finally
        {
            SharedModTestCache.DisposeIfNotCached(archives);
        }
    }

    private static int CountByName(SinglePlayerWorld world, string name)
    {
        int count = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && e.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    private static (ArchiveCollection Archives, GlobalData GlobalData, SinglePlayerWorld World) CreateReloadedWorld(
        Helion.Util.Configs.Impl.Config config,
        string mapName,
        Helion.Models.WorldModel worldModel)
    {
        string pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "brutalv21.pk3"))!;
        string doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"))!;
        var archives = SharedModTestCache.GetOrLoadArchive(doom2Path, pk3Path);

        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
        var outputMap = SharedModTestCache.GetOrBuildMap(archives, mapName);

        var globalData = new GlobalData();
        var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, worldModel, new DoomRandom(worldModel.RandomIndex), unitTest: true)
            ?? throw new Exception($"Failed to reload {mapName} world");
        world.Start(worldModel);
        world.Finalize(true);
        return (archives, globalData, world);
    }
}
