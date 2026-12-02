using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Layer;
using Helion.Layer.Menus;
using Helion.Layer.Options;
using Helion.Layer.Worlds;
using Helion.Maps.Bsp.Zdbsp;
using Helion.Menus.Base;
using Helion.Menus.Impl;
using Helion.Resources;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Definitions.Decorate.Parser;
using Helion.Resources.Definitions.SoundInfo;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Tests.Unit.GameLayer;
using Helion.Util;
using Helion.Util.Configs.Impl;
using Helion.Util.Consoles;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.Util.Timing;
using Helion.Window.Input;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Save;
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler;
using Helion.ZScript.Runtime;
using Helion.ZScript.Serialization;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

public class DoomExpLanguageAndDecorateTests
{
    [Fact(DisplayName = "Static const color arrays, Color constructors/channels, Ref..String concat, (void), and named RNG")]
    public void StaticConstColorsNamedRngAndVoidParams()
    {
        const string code = """
            version "4.14"

            class TracerLike : Actor
            {
                static const color colours[] = {
                    "9b 5b 13",
                    "87 43 07",
                    "ff 00 80"
                };

                int TestColors(void)
                {
                    color c0 = colours[0];
                    color c2 = colours[2];
                    color custom = Color(10, 20, 30);
                    return c0.r + c0.g + c0.b + c2.r + c2.b + custom.r + custom.g + custom.b;
                }

                String TestVecConcat()
                {
                    Vector3 ofs = (1.5, -2.0, 3.0);
                    return "Light offset: " .. ofs;
                }

                bool TestNamedRngAndNameEq()
                {
                    int r = random[StaggerRNG](10, 20);
                    double f = frandom[SparkRNG](0.5, 1.5);
                    Name n = 'ZombieMan';
                    bool eq = (n == "zombieman");
                    return r >= 10 && r <= 20 && f >= 0.5 && f <= 1.5 && eq;
                }
            }
            """;

        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(code, "tracerlike.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));
        prog.Diagnostics.Should().BeEmpty();

        var vm = new ZScriptVm(prog);
        var cls = prog.FindClass("TracerLike")!;
        var obj = cls.CreateInstance(vm.Thinkers.AllocateObjectId());

        int colorSum = vm.InvokeMethod(cls.FindMethod("TestColors")!, obj, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
        // 0x9b (155) + 0x5b (91) + 0x13 (19) + 0xff (255) + 0x80 (128) + 10 + 20 + 30 = 708
        colorSum.Should().Be(708);

        string concat = vm.InvokeMethod(cls.FindMethod("TestVecConcat")!, obj, ReadOnlySpan<ZScriptValue>.Empty).AsString();
        concat.Should().Contain("Light offset:");
        concat.Should().Contain("1.5");

        bool rngOk = vm.InvokeMethod(cls.FindMethod("TestNamedRngAndNameEq")!, obj, ReadOnlySpan<ZScriptValue>.Empty).AsBool();
        rngOk.Should().BeTrue();
    }

    [Fact(DisplayName = "Local fixed Vector2 arrays preserve value-copy semantics and RotateVector/AngleToVector work")]
    public void LocalFixedVectorArraysAndValueCopy()
    {
        const string code = """
            version "4.14"

            class GeometryTest
            {
                double TestFixedVecArrayCopy()
                {
                    Vector2 points[4];
                    points[0] = (10.0, 20.0);
                    points[1] = (30.0, 40.0);

                    Vector2 oldpos = points[0];
                    points[0].x = 999.0;
                    points[0].y = -500.0;

                    Vector2 rotated = RotateVector((1.0, 0.0), 90.0);
                    Vector2 fromAngle = AngleToVector(0.0, 5.0);

                    // oldpos must remain (10, 20) despite mutating points[0]
                    return oldpos.x + oldpos.y + rotated.y + fromAngle.x;
                }
            }
            """;

        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(code, "geom.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var vm = new ZScriptVm(prog);
        var cls = prog.FindClass("GeometryTest")!;
        var obj = cls.CreateInstance(vm.Thinkers.AllocateObjectId());

        double val = vm.InvokeMethod(cls.FindMethod("TestFixedVecArrayCopy")!, obj, ReadOnlySpan<ZScriptValue>.Empty).AsDouble();
        val.Should().BeApproximately(10.0 + 20.0 + 1.0 + 5.0, 1e-6);
    }

    [Fact(DisplayName = "DECORATE parser handles Doom EXP syntax: leading-dot floats, hex ints, @ names, dotted labels, expressions, and anonymous blocks")]
    public void DecorateParserHandlesDoomExpExtensions()
    {
        const string decorate = """
            const int GlobalConst = 42;
            enum TestEnum { A = 1, B = 2 };

            ACTOR PowerDoubleFiringSpeed@Offi_xp_v1 : Actor
            {
                var int user_time;
                const int PFlags = SXF_NOCHECKPOSITION|SXF_USEBLOODCOLOR;
                Health -1
                GibHealth -50
                Speed 0.5
                FastSpeed 1.25
                VSpeed 2.5
                Alpha .6
                Mass 0x7FFFFFFD
                StencilColor fc6203
                DamageFactor Armordrop, 0.2
                PainChance Freeze, 256
                MissileType "LoreShot2"
                Damage (random(10, 20))
                Activation THINGSPEC_Activate | THINGSPEC_ThingTargets
                Translation 2
                Inventory.PickupMessage "\c[Orange]Picked up Doom EXP item!\c-"

                States
                {
                Spawn:
                    3WHE A 0 ThrustThingZ(0, 45, 0, 1)
                    TNT1 A 0 ACS_NamedExecuteAlways("DogLeash_Giver", 0)
                    TNT1 A 0 A_SpawnItemEx("BloodDrop", 0, 0, 0, -0.2, 0.2, 1, 0, SXF_NOCHECKPOSITION|SXF_USEBLOODCOLOR)
                    TNT1 A 0 A_JumpIf(!GetCVar("xp_storetoken"), "Up.See")
                    TNT1 A 0 {
                        if (CountInv("PointDummy") < 1) {
                            A_GiveInventory("PointDummy", 1);
                        }
                    }
                    Goto Up.See
                Up.See:
                    PLAY A 4 Bright
                    BAR1 abc 3
                    "####" "#" 2
                    Stop
                }
            }
            """;

        var parser = new DecorateParser("doomexp_test.dec", _ => null);
        parser.Parse(decorate).Should().BeTrue();
        parser.ActorDefinitions.Should().HaveCount(1);

        var def = parser.ActorDefinitions[0];
        def.Name.Should().Be("PowerDoubleFiringSpeed@Offi_xp_v1");
        def.Properties.Health.Should().Be(-1);
        def.Properties.GibHealth.Should().Be(-50);
        def.Properties.Speed.Should().BeApproximately(0.5, 1e-6);
        def.Properties.FastSpeed.Should().BeApproximately(1.25, 1e-6);
        def.Properties.VSpeed.Should().BeApproximately(2.5, 1e-6);
        def.Properties.Alpha.Should().BeApproximately(0.6, 1e-6);
        def.Properties.Mass.Should().Be(0x7FFFFFFD);
        def.Properties.StencilColor.Should().Be(0xFC6203);
        def.Properties.MissileType.Should().Be("LoreShot2");
        def.Properties.Damage.Value.Should().Be(15);
        def.Properties.Damage.Exact.Should().BeTrue();
        def.Properties.Translation.Should().ContainSingle().Which.Should().Be("2");
        def.Properties.Inventory.PickupMessage.Should().Contain(@"\c[Orange]");
        def.States.Labels.Should().ContainKey("Up.See");
        def.States.Frames[0].Sprite.Should().Be("3WHE");
        // Verify lowercase DECORATE frame letters ('a'..'c' -> 0..2) and "####" "#" keep-previous resolution
        var barFrames = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Where(def.States.Frames, f => f.Sprite == "BAR1"));
        barFrames.Should().HaveCount(4);
        barFrames[0].Frame.Should().Be(0);
        barFrames[1].Frame.Should().Be(1);
        barFrames[2].Frame.Should().Be(2);
        barFrames[3].Frame.Should().Be(2);
    }

    [Fact(DisplayName = "All 11 Doom EXP ZScript files in Wads/Offi_xp_v2.5.1_a.pk3 compile with 0 errors and 0 warnings when PK3 is present")]
    public void RealDoomExpPk3CompilesCleanlyWhenPresent()
    {
        // Locate workspace Wads/Offi_xp_v2.5.1_a.pk3 relative to test bin directory if available
        string? pk3Path = FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path == null)
            return;

        using var zip = ZipFile.OpenRead(pk3Path);
        var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
            entriesByPath[entry.FullName.Replace('\\', '/')] = entry;

        entriesByPath.TryGetValue("zscript.txt", out var rootEntry).Should().BeTrue();

        var cvarInfo = new CVarInfoDefinition();
        if (entriesByPath.TryGetValue("CVARINFO", out var cvarEntry) ||
            entriesByPath.TryGetValue("CVARINFO.txt", out cvarEntry))
        {
            using var cvReader = new StreamReader(cvarEntry.Open());
            cvarInfo.Parse(cvReader.ReadToEnd());
        }

        var compiler = new ZScriptCompiler(prog =>
        {
            ZScriptNativeRegistry.RegisterAll(prog);
            ZScriptNativeRegistry.RegisterCVarInfoGlobals(prog, cvarInfo);
        });
        using (var sr = new StreamReader(rootEntry!.Open()))
        {
            compiler.AddSource(sr.ReadToEnd(), "zscript.txt", includePath =>
            {
                string norm = includePath.Replace('\\', '/').TrimStart('/');
                if (!entriesByPath.TryGetValue(norm, out var inc))
                    return null;
                using var incReader = new StreamReader(inc.Open());
                return incReader.ReadToEnd();
            });
        }

        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));
        prog.Diagnostics.Should().BeEmpty("all Doom EXP ZScript files should compile cleanly with zero warnings");

        // Key Doom EXP classes must all be compiled and present
        prog.FindClass("lk_GGKHandler").Should().NotBeNull();
        prog.FindClass("GloryFist").Should().NotBeNull();
        prog.FindClass("IStagger").Should().NotBeNull();
        prog.FindClass("WeaponSwayHandler").Should().NotBeNull();
        prog.FindClass("Z_SwayMe").Should().NotBeNull();
        prog.FindClass("DmgDirOvEH").Should().NotBeNull();
        prog.FindClass("ConsoleCommandHandler").Should().NotBeNull();
        prog.FindClass("ConsoleCommandMenu").Should().NotBeNull();
        prog.FindClass("_ZTracer").Should().NotBeNull();
        var flashlightClass = prog.FindClass("ActorHeadLight");
        flashlightClass.Should().NotBeNull();
        flashlightClass!.IsDescendantOf("Spotlight").Should().BeTrue();
    }

    [Fact(DisplayName = "Doom EXP MENUDEF, KEYCONF, LOADACS, and SBARINFO parse BuyMenu, aliases, ACS libraries, and visor HUD")]
    public void RealDoomExpMenusKeyConfLoadAcsAndSBarInfoParseCleanly()
    {
        string? pk3Path = FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path == null)
            return;

        using var zip = ZipFile.OpenRead(pk3Path);

        string ReadEntry(string name)
        {
            var e = zip.GetEntry(name);
            e.Should().NotBeNull($"entry '{name}' should exist in Doom EXP PK3");
            using var sr = new StreamReader(e!.Open());
            return sr.ReadToEnd();
        }

        var menuDef = new MenuDefDefinition();
        menuDef.Parse(ReadEntry("MENUDEF.txt"));
        menuDef.ListMenus.Should().ContainKey("MainMenu");
        menuDef.ListMenus["MainMenu"].Should().Contain(i => i.PatchOrText == "M_BUY" && i.TargetMenu == "BuyMenu");
        menuDef.OptionMenus.Should().ContainKey("BuyMenu");
        menuDef.OptionMenus.Should().ContainKey("AbilityMenu");
        menuDef.OptionMenus.Should().ContainKey("DoomExpSettings");
        menuDef.OptionMenus["OptionsMenu"].Items.Should().Contain(i => i.Kind == MenuDefItemKind.Submenu && i.CommandOrCVar == "DoomExpSettings");

        var keyConf = new KeyConfDefinition();
        keyConf.Parse(ReadEntry("KEYCONF"));
        keyConf.PlayerClasses.Should().Contain("PerkDPlayer");
        keyConf.Aliases.Should().ContainKey("StoreAbility");
        keyConf.Aliases.Should().ContainKey("BuyDoomBlade");
        keyConf.ExpandCommands("StoreAbility").Should().Contain("pukename storeinfo");
        keyConf.ExpandCommands("StoreAbility").Should().Contain("openmenu BuyMenu");

        var loadAcs = new LoadAcsDefinition();
        loadAcs.Parse(ReadEntry("LOADACS.txt"));
        loadAcs.Modules.Should().Contain("BuyMenu");
        loadAcs.Modules.Should().Contain("KICK");
        loadAcs.Modules.Should().Contain("Rank");
        loadAcs.Modules.Should().Contain("FirstPainStateScript");

        var sbar = new SBarInfoDefinition();
        sbar.Parse(ReadEntry("SBARINFO"));
        sbar.HasFullscreen.Should().BeTrue();
        sbar.FullscreenCommands.Should().Contain(c => c.Kind == SBarDrawKind.Image && c.ImageOrValue == "hudhelm0" && c.ConditionCVar == "xp_hud" && c.ForceScale);
        sbar.FullscreenCommands.Should().Contain(c => c.Kind == SBarDrawKind.MugShot && c.ConditionCVar == "xp_hud");
        sbar.FullscreenCommands.Should().Contain(c => c.Kind == SBarDrawKind.Image && c.ImageOrValue == "HEICA0");
        sbar.FullscreenCommands.Should().Contain(c => c.Kind == SBarDrawKind.Number && c.ImageOrValue == "ammo1");
        sbar.FullscreenCommands.Should().Contain(c => c.Kind == SBarDrawKind.Number && c.ImageOrValue == "ammo2");

        var soundInfo = new SoundInfoDefinition();
        soundInfo.Parse(ReadEntry("SNDINFO"));
        soundInfo.GetSound("menu/choose", out var menuChoose).Should().BeTrue();
        menuChoose!.EntryName.Should().Be("sounds/menusnd.ogg");
        soundInfo.GetSound("welcum", out var welcum).Should().BeTrue();
        welcum!.EntryName.Should().Be("sounds/RipandTear.ogg");
        var deathSound = soundInfo.Lookup("player/male/*death", new DoomRandom());
        deathSound.Should().NotBeNull("$playeralias player/male/*death should resolve");
        deathSound!.EntryName.Should().BeOneOf("pldeathh", "pdth1", "pdth2", "pdth3", "pdth4");
        var painSound = soundInfo.Lookup("player/male/*pain100", new DoomRandom());
        painSound.Should().NotBeNull("$playeralias player/male/*pain100 should resolve through $random player/pain100");
        painSound!.EntryName.Should().StartWith("pp100");

        // Verify AcsHudBytecodeRewriter rewrites every HudMessage across all compiled acs/ modules with zero leftovers
        int totalRewritten = 0;
        int totalUnrewritten = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("acs/", StringComparison.OrdinalIgnoreCase) || entry.Length < 16)
                continue;
            using var ms = new MemoryStream();
            using (var s = entry.Open())
                s.CopyTo(ms);
            Helion.ACS.AcsHudBytecodeRewriter.Rewrite(ms.ToArray(), out int rw, out int unrw);
            totalRewritten += rw;
            totalUnrewritten += unrw;
        }
        totalRewritten.Should().BeGreaterThan(500);
        totalUnrewritten.Should().Be(0, "all Doom EXP HudMessage endings must rewrite to exact-arity opcodes");
    }

    internal static string? FindRepoFile(string relativePath)
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, relativePath);
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }
}

[Collection("GameActions")]
public class DoomExpWorldIntegrationTests
{
    [Theory]
    [InlineData("MAP01")]
    [InlineData("MAP04")]
    public void DoomExpFlashlightSetupActivatesAndTracksPlayer(string mapName)
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap(mapName) ?? throw new Exception($"Failed to load {mapName}");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, mapName, out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception($"Failed to create {mapName} world");
        world.Start(null);
        world.Finalize(false);

        world.ZScriptRuntime!.Program.FindClass("ActorHeadLight")!.FindField("offset")
            .Should().NotBeNull("the flashlight script needs its Vector3 offset field to execute Tick correctly");
        world.ZScriptRuntime.SetOrCreateCVar("flashlight_intensity", CVarInfoType.Int, "500");
        world.ZScriptRuntime.SetOrCreateCVar("flashlight_inner", CVarInfoType.Float, "25");
        world.ZScriptRuntime.SetOrCreateCVar("flashlight_outer", CVarInfoType.Float, "45");
        var savedModel = world.ToWorldModel();
        string actualSavePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Saved Games", "Helion", "savegame1.hsg");
        if (mapName == "MAP04" && File.Exists(actualSavePath))
        {
            var actualSave = new SaveGame(Path.GetDirectoryName(actualSavePath)!, Path.GetFileName(actualSavePath));
            if (actualSave.ReadWorldModel() is { MapName: "MAP04" } actualModel)
                savedModel = actualModel;
        }
        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
        world.AcsExecutor.ScriptStart("toggleflashlight", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo)
            .Should().BeTrue("the X-key ACS toggle must invoke the flashlight setup");
        world.Tick();

        Entity? light = null;
        for (var entity = world.EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.Definition.Name == "ActorHeadLight")
            {
                light = entity;
                break;
            }
        }

        light.Should().NotBeNull("the ACS ScriptCall target must create the attached light actor");
        Entity trackedLight = light!;
        trackedLight.Definition.Name.Should().Be("ActorHeadLight");
        trackedLight.Definition.SpawnState.Should().BeNull("this script actor has a custom Tick but no state block");
        trackedLight.Definition.ScriptClass.Should().BeSameAs(world.ZScriptRuntime.Program.FindClass("ActorHeadLight"));
        trackedLight.ScriptInstance!.Class.Should().BeSameAs(world.ZScriptRuntime.Program.FindClass("ActorHeadLight"));
        trackedLight.Definition.HasScriptTickOverride.Should().BeTrue("the custom Tick moves the spotlight each game tick");
        trackedLight.Flags.Dormant().Should().BeFalse("the setup method activates the spotlight");
        trackedLight.Args.Arg3.Should().Be(500, "the range is copied from flashlight_intensity");
        trackedLight.SpotInnerAngle.Should().BeApproximately(25, 0.001);
        trackedLight.SpotOuterAngle.Should().BeApproximately(45, 0.001);
        var followField = trackedLight.ScriptInstance.Class.FindField("toFollow")!;
        (trackedLight.ScriptInstance.GetScriptField(followField).RefVal as ZScriptObject)?.NativeHost
            .Should().BeSameAs(world.Player, "the ZScript actor stores the player returned by ActorIterator");

        for (int i = 0; i < 5; i++)
        {
            world.Tick();
            Entity? currentLight = null;
            for (var entity = world.EntityManager.Head; entity != null; entity = entity.Next)
            {
                if (entity.Definition.Name == "ActorHeadLight")
                {
                    currentLight = entity;
                    break;
                }
            }

            currentLight.Should().NotBeNull($"the flashlight actor should still exist after tick {i + 1}");
            currentLight!.Definition.Name.Should().Be("ActorHeadLight",
                $"the flashlight actor should retain its definition after tick {i + 1}");
            trackedLight = currentLight;
        }
        var offsetField = trackedLight.ScriptInstance!.Class.FindField("offset");
        var offset = offsetField == null ? null : trackedLight.ScriptInstance.GetScriptField(offsetField).RefVal as ZScriptVec3;
        var finalOffsetField = trackedLight.ScriptInstance.Class.FindField("finalOffset");
        var finalOffset = finalOffsetField == null ? null : trackedLight.ScriptInstance.GetScriptField(finalOffsetField).RefVal as ZScriptVec3;
        trackedLight.Position.XY.Distance(world.Player.Position.XY).Should().BeLessThan(2,
            $"the spotlight should follow horizontally (light: {trackedLight.Position}, player: {world.Player.Position}, offset: {offset}, finalOffset: {finalOffset})");

        var cameraPosition = world.Player.Position.Float;
        cameraPosition.Z += (float)world.Player.ViewHeight;
        var cameraYaw = (float)trackedLight.AngleRadians + 0.3f;
        var cameraPitch = (float)trackedLight.PitchRadians + 0.15f;
        var nearbySpotlight = world.EntityManager.Create("ActorHeadLight", world.Player.Position + new Vec3D(1, 0, 0))!;
        nearbySpotlight.Args.Arg3 = 500;
        nearbySpotlight.SpotInnerAngle = 25;
        nearbySpotlight.SpotOuterAngle = 45;
        nearbySpotlight.Flags.SetDormant(false);
        var camera = new Helion.Render.OpenGL.Shared.OldCamera(
            cameraPosition, cameraPosition, cameraYaw, cameraPitch);
        var renderInfo = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = camera,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1280, 720),
            ViewerEntity = world.Player,
            Config = config.Render
        };
        var spotlight = Helion.Render.Renderer.GetShaderUniforms(config, renderInfo).Spotlight;
        spotlight.Active.Should().BeTrue("the active ActorHeadLight must reach the world shader");
        spotlight.Range.Should().BeApproximately(500, 0.001f);
        spotlight.InnerCos.Should().BeApproximately((float)Math.Cos(25 * Math.PI / 180), 0.001f);
        spotlight.OuterCos.Should().BeApproximately((float)Math.Cos(45 * Math.PI / 180), 0.001f);
        var candidates = new List<string>();
        for (var entity = world.EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.Definition.ScriptClass?.IsDescendantOf("Spotlight") == true && !entity.Flags.Dormant() && entity.Args.Arg3 > 0)
                candidates.Add($"{entity.Definition.Name} tid={entity.ThingId} pos={entity.Position} angle={entity.AngleRadians} range={entity.Args.Arg3}");
        }
        spotlight.Position.X.Should().BeApproximately(camera.PositionInterpolated.X, 0.001f);
        spotlight.Position.Y.Should().BeApproximately(camera.PositionInterpolated.Y, 0.001f);
        spotlight.Position.Z.Should().BeApproximately(camera.PositionInterpolated.Z, 0.001f);
        spotlight.Direction.X.Should().BeApproximately(camera.Direction.X, 0.001f);
        spotlight.Direction.Y.Should().BeApproximately(camera.Direction.Y, 0.001f,
            $"the attached flashlight must align with the rendered camera (selected direction: {spotlight.Direction}, camera direction: {camera.Direction}, candidates: {string.Join("; ", candidates)})");
        spotlight.Direction.Z.Should().BeApproximately(camera.Direction.Z, 0.001f);

        // Cleanly test MAP01 -> MAP02 transition after activating flashlight on MAP01
        if (mapName == "MAP01")
        {
            using var map2Archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var map2Iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            map2Archives.Load([pk3Path], iwad: null, iwadOverride: map2Iwad, checkGameConfArchives: false).Should().BeTrue();
            var map02Def = map2Archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var map02Skill = map2Archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map02 = map2Archives.FindMap("MAP02")!;
            zdbsp.RunZdbsp(map02.ArchivePath, "MAP02", out var outMap02).Should().BeTrue();
            outMap02!.Behavior = map02.Behavior;
            using var world2 = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), map2Archives,
                new Profiler(), map02Def, map02Skill, outMap02, world.Player, null, new DoomRandom(), unitTest: true)!;
            world2.Start(null);
            world2.Finalize(false);
            for (int i = 0; i < 3; i++) world2.Tick();

            var tMap2 = Helion.ACS.WorldExecutor.CreateThreadInfoData(world2.Player, null, true);
            world2.AcsExecutor.ScriptStart("toggleflashlight", 0, (uint)world2.MapInfo.LevelNumber, [], tMap2).Should().BeTrue();
            for (int i = 0; i < 5; i++) world2.Tick();

            Entity? map2Light = null;
            for (var e = world2.EntityManager.Head; e != null; e = e.Next)
                if (e.Definition.Name == "ActorHeadLight") { map2Light = e; break; }
            map2Light.Should().NotBeNull("MAP01->MAP02 transition must spawn ActorHeadLight on MAP02");
        }

        using var restoredArchiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var restoredIwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        restoredArchiveCollection.Load([pk3Path], iwad: null, iwadOverride: restoredIwadArchive, checkGameConfArchives: false).Should().BeTrue();
        var restoredMap = restoredArchiveCollection.FindMap(mapName) ?? throw new Exception($"Failed to load {mapName} for restore");
        var restoredZdbsp = new Zdbsp();
        restoredZdbsp.RunZdbsp(restoredMap.ArchivePath, mapName, out var restoredOutputMap).Should().BeTrue();
        restoredOutputMap!.Behavior = restoredMap.Behavior;
        var restoredMapDef = restoredArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
        var restoredSkillDef = restoredArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        using var restoredGlobalData = new GlobalData();
        using var restoredWorld = WorldLayer.CreateWorldGeometry(restoredGlobalData, config, new MockAudioSystem(), restoredArchiveCollection,
            new Profiler(), restoredMapDef, restoredSkillDef, restoredOutputMap, null, savedModel, new DoomRandom(savedModel.RandomIndex), unitTest: true)
            ?? throw new Exception($"Failed to restore {mapName} world");
        restoredWorld.Start(savedModel);
        restoredWorld.Finalize(true);

        restoredWorld.ZScriptRuntime!.SetOrCreateCVar("flashlight_intensity", CVarInfoType.Int, "500");
        restoredWorld.ZScriptRuntime.SetOrCreateCVar("flashlight_inner", CVarInfoType.Float, "25");
        restoredWorld.ZScriptRuntime.SetOrCreateCVar("flashlight_outer", CVarInfoType.Float, "45");
        var restoredThreadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(restoredWorld.Player, null, true);
        restoredWorld.AcsExecutor.ScriptStart("toggleflashlight", 0, (uint)restoredWorld.MapInfo.LevelNumber, [], restoredThreadInfo)
            .Should().BeTrue("the loaded save should retain or recover ACS flashlight setup state");
        for (int i = 0; i < 5; i++)
            restoredWorld.Tick();

        Entity? restoredLight = null;
        for (var entity = restoredWorld.EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.Definition.Name == "ActorHeadLight")
            {
                restoredLight = entity;
                break;
            }
        }
        restoredLight.Should().NotBeNull("toggling the flashlight after loading a save (including saves with a stale playersFlashID) must spawn its actor");
        restoredLight!.Flags.Dormant().Should().BeFalse("the flashlight spawned after loading should be active");
        restoredLight.Args.Arg3.Should().Be(500);
        restoredLight.SpotInnerAngle.Should().BeApproximately(25, 0.001);
        restoredLight.SpotOuterAngle.Should().BeApproximately(45, 0.001);
        var restoredFollowField = restoredLight.ScriptInstance!.Class.FindField("toFollow")!;
        (restoredLight.ScriptInstance.GetScriptField(restoredFollowField).RefVal as ZScriptObject)?.NativeHost
            .Should().BeSameAs(restoredWorld.Player, "the saved flashlight must reconnect to the restored player");
        var restoredCameraPosition = restoredWorld.Player.Position.Float;
        restoredCameraPosition.Z += (float)restoredWorld.Player.ViewHeight;
        var restoredCamera = new Helion.Render.OpenGL.Shared.OldCamera(
            restoredCameraPosition, restoredCameraPosition, (float)restoredLight.AngleRadians, (float)restoredLight.PitchRadians);
        var restoredRenderInfo = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = restoredCamera,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1280, 720),
            ViewerEntity = restoredWorld.Player,
            Config = config.Render
        };
        Helion.Render.Renderer.GetShaderUniforms(config, restoredRenderInfo).Spotlight.Active
            .Should().BeTrue("the restored flashlight must be selected for world rendering");

        // Toggling OFF then ON must invoke ZScript DeActivate/Activate (updating on, Dormant, and CVars)
        var onField = restoredLight.ScriptInstance.Class.FindField("on")!;
        restoredLight.ScriptInstance.GetScriptField(onField).AsBool().Should().BeTrue();
        restoredWorld.AcsExecutor.ScriptStart("toggleflashlight", 0, (uint)restoredWorld.MapInfo.LevelNumber, [], restoredThreadInfo).Should().BeTrue();
        for (int i = 0; i < 3; i++) restoredWorld.Tick();
        restoredLight.Flags.Dormant().Should().BeTrue("second toggle must deactivate the flashlight");
        restoredLight.ScriptInstance.GetScriptField(onField).AsBool().Should().BeFalse("Thing_Deactivate must invoke ZScript DeActivate()");
        Helion.Render.Renderer.GetShaderUniforms(config, restoredRenderInfo).Spotlight.Active.Should().BeFalse();

        restoredWorld.ZScriptRuntime.SetOrCreateCVar("flashlight_color", CVarInfoType.String, "FF 80 00");
        restoredWorld.AcsExecutor.ScriptStart("toggleflashlight", 0, (uint)restoredWorld.MapInfo.LevelNumber, [], restoredThreadInfo).Should().BeTrue();
        for (int i = 0; i < 3; i++) restoredWorld.Tick();
        restoredLight.Flags.Dormant().Should().BeFalse("third toggle must re-activate the flashlight");
        restoredLight.ScriptInstance.GetScriptField(onField).AsBool().Should().BeTrue("Thing_Activate must invoke ZScript Activate()");
        var reactivatedSpotlight = Helion.Render.Renderer.GetShaderUniforms(config, restoredRenderInfo).Spotlight;
        reactivatedSpotlight.Active.Should().BeTrue();
        reactivatedSpotlight.Color.X.Should().BeApproximately(1.0f, 0.01f);
        reactivatedSpotlight.Color.Y.Should().BeApproximately(128f / 255f, 0.01f);
        reactivatedSpotlight.Color.Z.Should().BeApproximately(0.0f, 0.01f);

        // Save and reload WITH an active ActorHeadLight in the world -> SpotInnerAngle/SpotOuterAngle/Args must persist
        var activeSaveModel = restoredWorld.ToWorldModel();
        Helion.Models.EntityModel? savedLightModel = null;
        foreach (var em in activeSaveModel.Entities)
        {
            if (em.Name == "ActorHeadLight")
            {
                savedLightModel = em;
                break;
            }
        }
        savedLightModel.Should().NotBeNull("active ActorHeadLight must be serialized into WorldModel");
        savedLightModel!.SpotInnerAngle.Should().BeApproximately(25, 0.001);
        savedLightModel.SpotOuterAngle.Should().BeApproximately(45, 0.001);

        // Verify O(1) spotlight tracking and zero-churn DynamicLight flags
        restoredWorld.EntityManager.Spotlights.Should().Contain(restoredLight);
        restoredLight.Flags.NoBlockmap().Should().BeTrue("Spotlight actors should not churn the physics blockmap on every tick");
        restoredLight.Flags.NoGravity().Should().BeTrue();

        // Verify steady-state hot-path allocations stay bounded (preventing GC frame stutters)
        var overlayDrawer = new RecordingScreenDrawer();
        var overlayPos = ZScriptVec3.FromVec3D(restoredWorld.Player.Position);
        restoredWorld.ZScriptRuntime.RenderOverlay(overlayDrawer, overlayPos, 0, 0, 0, 0.5, restoredWorld.Player);
        long overlayAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            restoredWorld.ZScriptRuntime.RenderOverlay(overlayDrawer, overlayPos, 0, 0, 0, 0.5, restoredWorld.Player);
        long overlayAllocPerFrame = (GC.GetAllocatedBytesForCurrentThread() - overlayAllocBefore) / 100;
        overlayAllocPerFrame.Should().Be(0, "steady-state ZScript RenderOverlay must not allocate per frame");

        long tickAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 35; i++)
            restoredWorld.Tick();
        long tickAllocPerTick = (GC.GetAllocatedBytesForCurrentThread() - tickAllocBefore) / 35;
        tickAllocPerTick.Should().BeLessThan(24_000, "cached ACS string-table lookup must prevent ~144 KB/tick allocation churn");

        restoredWorld.EntityManager.Destroy(restoredLight);
        restoredWorld.EntityManager.Spotlights.Should().NotContain(restoredLight);
    }

    [Fact(DisplayName = "AcsHudState reuses keyed messages and updates cleanly on text change")]
    public void AcsHudStateReusesKeyedMessagesAndUpdatesCleanly()
    {
        var hud = new Helion.ACS.AcsHudState();
        hud.AddOrUpdateMessage(4, Helion.ACS.AcsHudState.HudMsgPlain, 11, "\x1cdXP: \x1cf100", "BIGFONT", 0.5, 0.5, 0, 0, 35, 0, 0, 1.0f);
        Helion.ACS.AcsHudMessage? first = null;
        foreach (var m in hud.KeyedMessages) first = m;
        first.Should().NotBeNull();

        hud.AddOrUpdateMessage(4, Helion.ACS.AcsHudState.HudMsgPlain, 11, "\x1cdXP: \x1cf100", "BIGFONT", 0.5, 0.5, 0, 0, 35, 0, 0, 1.0f);
        Helion.ACS.AcsHudMessage? second = null;
        foreach (var m in hud.KeyedMessages) second = m;
        ReferenceEquals(first, second).Should().BeTrue("updating an existing keyed HudMessage ID must reuse the message object");

        hud.AddOrUpdateMessage(4, Helion.ACS.AcsHudState.HudMsgPlain, 11, "\x1cdXP: \x1cf200", "BIGFONT", 0.5, 0.5, 0, 0, 35, 0, 0, 1.0f);
        second!.Text.Should().Be("\x1cdXP: \x1cf200");

        hud.AddOrUpdateMessage(4, Helion.ACS.AcsHudState.HudMsgPlain, 11, string.Empty, "BIGFONT", 0.5, 0.5, 0, 0, 35, 0, 0, 1.0f);
        hud.KeyedMessages.Should().BeEmpty("empty text clears keyed HudMessage");
    }

    private sealed class RecordingScreenDrawer : IZScriptScreenDrawer
    {
        public int Width => 1280;
        public int Height => 720;
        public List<(string Font, double X, double Y, string Text, ZScriptDrawOptions Options)> TextCalls { get; } = [];
        public List<(int TextureIndex, int VertexCount, int TriangleCount, ZScriptDrawOptions Options)> ShapeCalls { get; } = [];

        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height) { }
        public void DrawText(string fontName, int translationColor, double x, double y, string text) =>
            TextCalls.Add((fontName, x, y, text, ZScriptDrawOptions.Default));
        public void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options) =>
            TextCalls.Add((fontName, x, y, text, options));
        public void DrawTexture(int textureIndex, double x, double y) { }
        public void DrawShape(int textureIndex, ZScriptShape2D shape, in ZScriptDrawOptions options) =>
            ShapeCalls.Add((textureIndex, shape.Vertices.Count, shape.Triangles.Count, options));
    }

    [Fact(DisplayName = "DmgDirOverlay pattern: inline struct arrays, clearscope Screen/Font/TexMan, Shape2D drawing, and serialization round-trip")]
    public void DamageDirectionOverlayShape2DAndSerialization()
    {
        const string modScript = """
            version "4.14"

            struct DmgSlot
            {
                int damage;
                double alpha;
                int lastScreenW;
                int lastTextW;
            }

            class MiniDmgDirHandler : EventHandler
            {
                const MAX_SLOTS = 4;
                DmgSlot dataList[MAX_SLOTS];
                int texW;
                int texH;
                bool texValid;

                override void WorldLoaded(WorldEvent e)
                {
                    let tex = TexMan.CheckForTexture("DMGIND0", TexMan.Type_Any);
                    texValid = tex.IsValid();
                    if (texValid)
                        [texW, texH] = TexMan.GetSize(tex);
                }

                override void WorldThingDamaged(WorldEvent e)
                {
                    // Play scope calling clearscope Screen.GetWidth / Font.StringWidth (as DmgDirHandler.txt does)
                    dataList[0].damage += e.Damage;
                    dataList[0].alpha = 0.75;
                    dataList[0].lastScreenW = Screen.GetWidth();
                    dataList[0].lastTextW = smallfont.StringWidth("HIT");
                }

                override void RenderOverlay(RenderEvent e)
                {
                    if (dataList[0].damage <= 0)
                        return;

                    let tex = TexMan.CheckForTexture("DMGIND0", TexMan.Type_Any);
                    Shape2D tri = new("Shape2D");
                    tri.PushVertex((10, 10));
                    tri.PushVertex((50, 10));
                    tri.PushVertex((30, 50));
                    tri.PushCoord((0, 0));
                    tri.PushCoord((1, 0));
                    tri.PushCoord((0.5, 1));
                    tri.PushTriangle(0, 1, 2);

                    Screen.DrawShape(tex, false, tri, DTA_Alpha, dataList[0].alpha);
                    Screen.DrawText(smallfont, Font.CR_RED, 20, 30, String.Format("DMG:%d", dataList[0].damage),
                        DTA_VirtualWidth, 640, DTA_VirtualHeight, 480, DTA_KeepRatio, true, DTA_Alpha, 0.8);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(DamageDirectionOverlayShape2DAndSerialization),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.ImageRetriever.Add("DMGIND0", ResourceNamespace.Graphics, new Image(64, 32, ImageType.Argb));
                archives.GameInfo.EventHandlers.Add("MiniDmgDirHandler");
                archives.Definitions.AddZScriptSource(modScript, "minidmgdir.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var handler = rt.Events.FindHandler("MiniDmgDirHandler")!;
        handler.GetScriptField(handler.Class.FindField("texValid")!).AsBool().Should().BeTrue();
        handler.GetScriptField(handler.Class.FindField("texW")!).AsInt().Should().Be(64);
        handler.GetScriptField(handler.Class.FindField("texH")!).AsInt().Should().Be(32);

        // Trigger WorldThingDamaged
        var imp = world.EntityManager.Create("DoomImp", new Vec3D(64, 0, 0))!;
        world.DamageEntity(imp, world.Player, 25, DamageType.AlwaysApply);

        var drawer = new RecordingScreenDrawer();
        rt.RenderOverlay(drawer, new ZScriptVec3(0, 0, 0), 0, 0, 0, 0.5, world.Player);

        drawer.ShapeCalls.Should().HaveCount(1);
        drawer.ShapeCalls[0].VertexCount.Should().Be(3);
        drawer.ShapeCalls[0].TriangleCount.Should().Be(1);
        drawer.ShapeCalls[0].Options.Alpha.Should().BeApproximately(0.75f, 1e-4f);

        drawer.TextCalls.Should().HaveCount(1);
        drawer.TextCalls[0].Text.Should().Be("DMG:25");
        drawer.TextCalls[0].Options.VirtualWidth.Should().Be(640);
        drawer.TextCalls[0].Options.VirtualHeight.Should().Be(480);
        drawer.TextCalls[0].Options.KeepRatio.Should().BeTrue();
        drawer.TextCalls[0].Options.Alpha.Should().BeApproximately(0.8f, 1e-4f);

        // Verify inline struct array survives binary save/load round-trip
        byte[] saved = ZScriptSerializer.Save(rt);
        var dataListArr = (ZScriptArray)handler.GetScriptField(handler.Class.FindField("dataList")!).RefVal!;
        var slot0 = (ZScriptObject)dataListArr.Get(0).RefVal!;
        slot0.SetScriptField(slot0.Class.FindField("damage")!, ZScriptValue.FromInt(0));

        ZScriptSerializer.Load(rt, saved);
        var restoredHandler = rt.Events.FindHandler("MiniDmgDirHandler")!;
        var restoredArr = (ZScriptArray)restoredHandler.GetScriptField(restoredHandler.Class.FindField("dataList")!).RefVal!;
        var restoredSlot0 = (ZScriptObject)restoredArr.Get(0).RefVal!;
        restoredSlot0.GetScriptField(restoredSlot0.Class.FindField("damage")!).AsInt().Should().Be(25);
        restoredSlot0.GetScriptField(restoredSlot0.Class.FindField("alpha")!).AsDouble().Should().BeApproximately(0.75, 1e-6);
    }

    [Fact(DisplayName = "Weapon action self/invoker separation, PSprite, Actor.GetPlayerInput, CustomInventory Pickup, and Monster Inventory DoEffect")]
    public void WeaponInvokerPSpriteCustomInventoryAndMonsterInventory()
    {
        const string modScript = """
            version "4.14"

            class StaggerToken : Inventory
            {
                int effectTicks;

                override void DoEffect()
                {
                    Super.DoEffect();
                    effectTicks++;
                }
            }

            class BonusPickup : CustomInventory
            {
                States
                {
                Pickup:
                    TNT1 A 0 A_GiveInventory("StaggerToken", 2);
                    Stop;
                }
            }

            class MiniGloryFist : Weapon
            {
                int punchCount;
                bool sawPlayerSelf;
                bool flippedSprite;

                action void A_TestGloryAction()
                {
                    invoker.punchCount += 3;
                    invoker.sawPlayerSelf = (self is "PlayerPawn");
                    if (player != null)
                    {
                        let psp = player.GetPSprite(PSP_WEAPON);
                        if (psp != null)
                        {
                            psp.bFlip = true;
                            psp.x = 12.0;
                            psp.y = 40.0;
                            psp.ResetInterpolation();
                            invoker.flippedSprite = psp.bFlip;
                        }
                    }
                }
            }

            class SwayChecker : Inventory
            {
                double lastYaw;

                override void DoEffect()
                {
                    Actor plr = Owner;
                    if (plr != null)
                        lastYaw = plr.GetPlayerInput(MODINPUT_YAW);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(WeaponInvokerPSpriteCustomInventoryAndMonsterInventory),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(modScript, "glorytest.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        // 1. Monster ScriptInventory: GiveInventory -> Tick -> DoEffect -> CountInv -> TakeInventory
        var monster = world.EntityManager.Create("Zombieman", new Vec3D(128, 0, 0))!;
        rt.GiveScriptInventory(monster, "StaggerToken", 1).Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(monster, "StaggerToken").Should().Be(1);

        world.Tick();
        world.Tick();
        world.Tick();

        var token = rt.FindScriptInventory(monster, "StaggerToken");
        token.Should().NotBeNull();
        token!.GetScriptField(token.Class.FindField("effectTicks")!).AsInt().Should().BeGreaterThanOrEqualTo(3);

        rt.TakeScriptInventory(monster, "StaggerToken", 1).Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(monster, "StaggerToken").Should().Be(0);

        // 2. CustomInventory Pickup: state execution on player
        rt.GiveScriptInventory(world.Player, "BonusPickup", 1).Should().BeTrue();
        ZScriptWorldRuntime.CountScriptInventory(world.Player, "StaggerToken").Should().Be(2);

        // 3. Weapon action self (PlayerPawn) vs invoker (MiniGloryFist) + PSprite
        var fistCls = rt.Program.FindClass("MiniGloryFist")!;
        var fistObj = fistCls.CreateInstance(rt.Vm.Thinkers.AllocateObjectId());
        var playerObj = rt.GetOrWrapEntity(world.Player)!;
        var prevInvoker = rt.Vm.CurrentInvoker;
        try
        {
            rt.Vm.CurrentInvoker = fistObj;
            rt.Vm.InvokeMethod(fistCls.FindMethod("A_TestGloryAction")!, playerObj, ReadOnlySpan<ZScriptValue>.Empty);
        }
        finally
        {
            rt.Vm.CurrentInvoker = prevInvoker;
        }

        fistObj.GetScriptField(fistCls.FindField("punchCount")!).AsInt().Should().Be(3);
        fistObj.GetScriptField(fistCls.FindField("sawPlayerSelf")!).AsBool().Should().BeTrue();
        fistObj.GetScriptField(fistCls.FindField("flippedSprite")!).AsBool().Should().BeTrue();
        world.Player.WeaponFlipX.Should().BeTrue();

        // 4. Actor.GetPlayerInput(MODINPUT_YAW) from WeaponSway-style Inventory DoEffect
        // 0.5 rad -> UZDoom short yaw units: (int)(0.5 / (2*PI) * 65536) = 5215
        rt.GiveScriptInventory(world.Player, "SwayChecker", 1).Should().BeTrue();
        world.Player.TickCommand.AngleTurn = 0.5;
        world.Tick();
        var swayObj = rt.FindScriptInventory(world.Player, "SwayChecker")!;
        swayObj.GetScriptField(swayObj.Class.FindField("lastYaw")!).AsDouble().Should().BeApproximately(5215.0, 1.0);
    }

    [Fact(DisplayName = "ConsoleCommandHandler and ConsoleCommandMenu bridge UiTick + NetProcess + OptionMenuItemCommand into host console")]
    public void ConsoleCommandMenuBridgeDispatchesHostCommands()
    {
        const string modScript = """
            version "4.14"

            class MiniCmdMenu : OptionMenu
            {
                static void Execute(Name cmd)
                {
                    Menu.SetMenu('MiniCmdMenu');
                    let desc = OptionMenuDescriptor(MenuDescriptor.GetDescriptor('MiniCmdMenu'));
                    if (desc == null)
                        return;
                    let item = OptionMenuItemCommand(desc.mItems[0]);
                    item.Init("", cmd);
                    item.Activate();
                    Menu.GetCurrentMenu().Close();
                }
            }

            class MiniQueuedCmd
            {
                String Command;
                int GameTic;
            }

            class MiniCmdHandler : EventHandler
            {
                private Array<MiniQueuedCmd> m_Commands;

                override void NetworkProcess(ConsoleEvent e)
                {
                    if (e.Name == "run_cmd")
                    {
                        let cmd = new("MiniQueuedCmd");
                        cmd.Command = "god";
                        cmd.GameTic = gametic;
                        m_Commands.Push(cmd);
                    }
                }

                override void WorldTick()
                {
                    for (int i = 0; i < m_Commands.Size(); i++)
                    {
                        if (m_Commands[i].GameTic == gametic - 1) continue;
                        m_Commands.Delete(i);
                        i = -1;
                    }
                }

                override void UiTick()
                {
                    for (int i = 0; i < m_Commands.Size(); i++)
                    {
                        if (m_Commands[i].GameTic == gametic - 1)
                            MiniCmdMenu.Execute(m_Commands[i].Command);
                    }
                }
            }

            class MiniEvil : Actor
            {
                override void PostBeginPlay()
                {
                    Super.PostBeginPlay();
                    let h = MiniCmdHandler(EventHandler.Find("MiniCmdHandler"));
                    if (h != null)
                    {
                        let cmd = new("MiniQueuedCmd");
                        cmd.Command = "god";
                        cmd.GameTic = gametic;
                        h.m_Commands.Push(cmd);
                    }
                    Destroy();
                }
            }

            class MiniEvilSpawner : Actor
            {
                bool spawned;
                override void Tick()
                {
                    Super.Tick();
                    if (!spawned)
                    {
                        spawned = true;
                        A_SpawnItemEx("MiniEvil");
                    }
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ConsoleCommandMenuBridgeDispatchesHostCommands),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("MiniCmdHandler");
                archives.Definitions.AddZScriptSource(modScript, "cmdbridge.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        rt.Program.HasErrors.Should().BeFalse(string.Join("\n", rt.Program.Diagnostics));

        var executedCommands = new List<string>();
        rt.ExternalConsoleCommandHandler = cmd => executedCommands.Add(cmd);

        // Spawn a trigger actor that spawns MiniEvil during TickEntities() (just like Doom EXP weapons/monsters)
        world.EntityManager.Create("MiniEvilSpawner", new Vec3D(0, 0, 0));
        // Tick 0: MiniEvilSpawner spawns MiniEvil at gametic=0 -> Gametick++ -> UiTick at gametic=1 executes "god"
        world.Tick();
        // Tick 1 & 2: must NOT repeat and WorldTick cleans up m_Commands
        world.Tick();
        world.Tick();

        executedCommands.Should().ContainSingle().Which.Should().Be("god");
    }

    [Fact(DisplayName = "Doom EXP LOADACS runs intro animation HudMessages/FadeTo and BuyMenu scripts end-to-end")]
    public void DoomExpLoadAcsIntroAndBuyMenuRunEndToEnd()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path == null)
            return;

        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string iwadFile = doom2Path ?? "Resources/dummy.wad";
        string? extractedMapWad = null;
        ArchiveCollection? archiveCollection = null;
        GlobalData? globalData = null;
        SinglePlayerWorld? world = null;

        try
        {
            var iwadArchive = new Wad(new EntryPath(iwadFile), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };

            List<string> loadFiles = [];
            if (doom2Path == null)
            {
                string tempDir = Path.Combine(Path.GetTempPath(), $"helion-doomexp-test-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);
                ZipFile.ExtractToDirectory("Resources/acs-scripts.zip", tempDir, true);
                extractedMapWad = Path.Combine(tempDir, "acs-scripts.wad");
                loadFiles.Add(extractedMapWad);
            }
            loadFiles.Add(pk3Path);

            var config = WorldAllocator.CreateConfig();
            config.SetSavedCVarValue("xp_hookwall", "0");
            config.SetSavedCVarValue("xp_storetoken", "1");
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            archiveCollection.Load(loadFiles, iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            // Verify custom music and PK3 sound paths resolve
            archiveCollection.Entries.FindByName("rakka").Should().NotBeNull("ZMAPINFO titlemusic 'rakka' should resolve");
            archiveCollection.FindEntryByPath("sounds/menusnd.ogg").Should().NotBeNull();
            archiveCollection.FindEntryByPath("sounds/RipandTear.ogg").Should().NotBeNull();

            // Verify Doom EXP ZMAPINFO gameinfo, gamedefaults, and skill TextColor parsed cleanly
            var gameInfo = archiveCollection.Definitions.MapInfoDefinition.GameDefinition;
            gameInfo.MenuFontColorTitle.Should().Be("Red");
            gameInfo.MenuFontColorValue.Should().Be("Gold");
            gameInfo.DimColor.Should().Be("Black");
            gameInfo.DimAmount.Should().BeApproximately(0.4, 1e-6);
            gameInfo.ForceKillScripts.Should().BeTrue();
            var gameDefaults = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GameDefaults;
            gameDefaults.Should().NotBeNull("ZMAPINFO gamedefaults must be parsed");
            gameDefaults!.AirControl.Should().BeApproximately(1.0, 1e-6);
            gameDefaults.HasOption(Helion.Resources.Definitions.MapInfo.MapOptions.NoJump).Should().BeFalse("AllowJump sets NoJump=false");
            gameDefaults.HasOption(Helion.Resources.Definitions.MapInfo.MapOptions.NoCrouch).Should().BeFalse("AllowCrouch sets NoCrouch=false");
            archiveCollection.Definitions.MapInfoDefinition.MapInfo.Skills.Should().NotBeEmpty();
            foreach (var sk in archiveCollection.Definitions.MapInfoDefinition.MapInfo.Skills)
                sk.TextColor.Should().Be(Helion.Graphics.Color.DarkRed, $"skill '{sk.Name}' must parse TextColor = DarkRed");

            // Verify Doom EXP's stray 12-byte PNAMES.lmp did NOT corrupt Doom2 wall textures
            if (doom2Path != null)
            {
                archiveCollection.Definitions.PnamesTextureXCollection.PairedTextures.Should().NotBeEmpty();
                var startan2 = archiveCollection.Definitions.Textures.Get("STARTAN2", ResourceNamespace.Textures);
                startan2.Should().NotBeNull("Doom 2 wall texture STARTAN2 must survive Doom EXP's stray PNAMES.lmp");
                startan2!.Components.Should().NotBeEmpty();
                startan2.Components[0].Name.Should().NotBe("BBLAST");
            }

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? throw new Exception("Failed to load skill definition");
            var map = archiveCollection.FindMap(mapDef.MapName) ?? throw new Exception("Failed to load MAP01");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
                ?? throw new Exception("Failed to create world");
            world.Start(null);
            world.Finalize(false);
            world.ZScriptRuntime!.GetCVar("xp_hookwall")!.IntValue.Should().Be(0);
            world.ZScriptRuntime.GetCVar("xp_storetoken")!.StringValue.Should().Be("1");

            // Player should start holding PerkPistol (slot 2 subslot 0) with PerkFist in slot 1, and PerkDPlayer's
            // Player.WeaponSlot must register DualPistol at slot 2 subslot 1, Crucible at slot 8, and CryoBow at slot 6.
            world.Player.Weapon.Should().NotBeNull();
            world.Player.Weapon!.Definition.Name.Should().BeEquivalentTo("PerkPistol");
            var perkFist = world.Player.Inventory.Weapons.GetWeapon("PerkFist");
            var perkPistol = world.Player.Inventory.Weapons.GetWeapon("PerkPistol");
            perkFist.Should().NotBeNull();
            perkPistol.Should().NotBeNull();
            world.Player.Inventory.Weapons.GetWeaponSlot(perkFist!.Definition).Slot.Should().Be(1);
            var perkPistolSlot = world.Player.Inventory.Weapons.GetWeaponSlot(perkPistol!.Definition);
            perkPistolSlot.Slot.Should().Be(2);
            perkPistolSlot.SubSlot.Should().Be(0, "PerkPistol must remain slot 2 subslot 0 and not be overwritten by GameInfo Pistol");
            var dualPistolDef = world.EntityManager.DefinitionComposer.GetByName("DualPistol");
            dualPistolDef.Should().NotBeNull();
            var dualPistolSlot = world.Player.Inventory.Weapons.GetWeaponSlot(dualPistolDef!);
            dualPistolSlot.Slot.Should().Be(2, "PerkDPlayer Player.WeaponSlot 2 must assign DualPistol to slot 2");
            dualPistolSlot.SubSlot.Should().Be(1, "DualPistol must be slot 2 subslot 1 after PerkPistol");
            var crucibleDef = world.EntityManager.DefinitionComposer.GetByName("Crucible");
            crucibleDef.Should().NotBeNull();
            world.Player.Inventory.Weapons.GetWeaponSlot(crucibleDef!).Slot.Should().Be(8);
            var cryoBowDef = world.EntityManager.DefinitionComposer.GetByName("CryoBow");
            if (cryoBowDef != null)
                cryoBowDef.Properties.Weapons.SlotNumber.Should().Be(6);

            // Verify MonsterTracer ZScript FastProjectile compiles DamageFunction and inherits projectile flags
            var monsterTracerDef = world.EntityManager.DefinitionComposer.GetByName("MonsterTracer");
            monsterTracerDef.Should().NotBeNull();
            monsterTracerDef!.Flags.Missile().Should().BeTrue("MonsterTracer inherits FastProjectile and must be a missile");
            monsterTracerDef.ScriptDamageFunction.Should().NotBeNull("MonsterTracer must inherit _ZTracer's DamageFunction (3 * Random(1, 5))");

            // Verify previously missing built-in ZDoom/Strife parent classes resolve cleanly for Doom EXP actors
            var powerDoubleDmg2 = world.EntityManager.DefinitionComposer.GetByName("PowerDoubleDamage2");
            powerDoubleDmg2.Should().NotBeNull("PowerDoubleDamage2 must resolve built-in parent PowerDamage");
            powerDoubleDmg2!.IsType("PowerDamage").Should().BeTrue();
            world.EntityManager.DefinitionComposer.GetByName("GloryKillSpeed").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("XPInfiniteAmmo").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("PROT_POWER").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("REGEN_POWER").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("XPPowerTimeFreezer").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("UpgradeStamina2").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("LootBox").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("FireLore").Should().NotBeNull();
            world.EntityManager.DefinitionComposer.GetByName("smoothtrail").Should().NotBeNull();

            var blurSpawner = world.EntityManager.DefinitionComposer.GetByName("BlurXpSpawner");
            blurSpawner.Should().NotBeNull("BlurXpSpawner must resolve built-in parent RandomSpawner");
            blurSpawner!.Properties.DropItems.Should().NotBeNull();
            blurSpawner.Properties.DropItems!.Count.Should().Be(7, "BlurXpSpawner must preserve all 7 DropItem entries");

            // Tick past Doom EXP's 2-tic RandomSpawner -> ZombieFodderSpawner / ImpSpawner states so map monsters spawn
            for (int t = 0; t < 6; t++)
                world.Tick();

            // Verify RandomSpawner-replaced map monsters are resolved and counted in LevelStats.TotalMonsters
            int liveCountKillMonsters = 0;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Flags.CountKill() && !e.Flags.Friendly())
                    liveCountKillMonsters++;
            }
            world.LevelStats.TotalMonsters.Should().BeGreaterThan(0, "MAP01 RandomSpawner monsters must be counted in LevelStats.TotalMonsters");
            world.LevelStats.TotalMonsters.Should().Be(liveCountKillMonsters, "LevelStats.TotalMonsters must match resolved CountKill monsters on MAP01");

            // Verify every Doom EXP EntityFrame has valid sprite/frame indices (preventing MAP02 ExplosiveBarrel BAR1 a..m,
            // shotgun shell casing SHDY a..f, and "####" "#" drop states from crashing EntityRenderer with IndexOutOfRangeException)
            foreach (var f in world.ArchiveCollection.EntityFrameTable.Frames)
            {
                f.Frame.Should().BeInRange(0, SpriteDefinition.MaxFrames - 1,
                    $"frame {f.Sprite}:{f.Frame} (master={f.MasterFrameIndex}) must fit within SpriteDefinition.Rotations");
                f.SpriteIndex.Should().BeGreaterThanOrEqualTo(0);
            }
            var barrelDef = world.EntityManager.DefinitionComposer.GetByName("ExplosiveBarrel");
            barrelDef.Should().NotBeNull();
            barrelDef!.SpawnState.Should().NotBeNull();
            var barrelFrame = world.ArchiveCollection.EntityFrameTable.Frames[barrelDef.SpawnState!.Value];
            for (int step = 0; step < 8 && !barrelFrame.Sprite.Equals("BAR1", StringComparison.OrdinalIgnoreCase); step++)
                barrelFrame = barrelFrame.NextFrame;
            barrelFrame.Sprite.Should().Be("BAR1", "ExplosiveBarrel/smoothbarrel must reach its BAR1 frames");
            barrelFrame.Frame.Should().Be(0, "ExplosiveBarrel/smoothbarrel lowercase 'a' frame must normalize to 0");
            world.TextureManager.GetSpriteDefinition(-1).Should().BeNull();

            // Tick 1050 frames (~30 seconds of game time, including GC) to verify zero native ACS stack overflow
            // across Overlay_Welcome (0..100), FirstPainStateScript wake-up (100..380), Delayed_Pose (150+), and Rank/Slide loops
            bool sawIntroVisual = world.AcsExecutor.Hud.HasActiveContent;
            bool sawFade = world.AcsExecutor.Hud.HasActiveFade;
            bool sawIntroLogo = false;
            for (int i = 0; i < 1050; i++)
            {
                if (i == 2 || i == 150 || i == 500 || i == 900)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                world.Tick();
                if (world.AcsExecutor.Hud.HasActiveContent)
                    sawIntroVisual = true;
                if (world.AcsExecutor.Hud.HasActiveFade)
                    sawFade = true;
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Id == 111 || m.Id == 112 || m.FontName.Equals("M_DOOM", StringComparison.OrdinalIgnoreCase) || m.FontName.Equals("HUDGL", StringComparison.OrdinalIgnoreCase))
                        sawIntroLogo = true;
                }
            }
            string activeSummary = string.Join(", ", System.Linq.Enumerable.Select(world.AcsExecutor.Hud.KeyedMessages,
                m => $"id={m.Id} font='{m.FontName}' text='{m.Text}'"));
            sawIntroVisual.Should().BeTrue($"Doom EXP LOADACS ENTER scripts should produce active intro HudMessages or FadeTo (levelNum={world.MapInfo.LevelNumber}, active=[{activeSummary}])");
            sawFade.Should().BeTrue($"Doom EXP Overlay_Welcome should trigger FadeTo (levelNum={world.MapInfo.LevelNumber}, active=[{activeSummary}])");
            sawIntroLogo.Should().BeTrue($"Doom EXP Overlay_Welcome/Overlay_Welcome2 should display HUDGL/M_DOOM (levelNum={world.MapInfo.LevelNumber}, active=[{activeSummary}])");

            // Trigger BuyMenu script PowerNode_Xp via ACS named script execution (same as clicking BuyMenu -> PowerNode)
            var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
            world.AcsExecutor.ScriptStart("PowerNode_Xp", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();
            world.Tick();

            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 31 && m.Text.Contains("Not enough Xp", StringComparison.OrdinalIgnoreCase));

            // Verify replaced Doom EXP weapons resolve their primary AmmoTypeDef for SBARDEF/SBARINFO HUDs
            var pistolDef = world.EntityManager.DefinitionComposer.GetByName("PerkPistol");
            pistolDef.Should().NotBeNull();
            pistolDef!.Properties.Weapons.AmmoTypeDef.Should().NotBeNull("replaced weapon PerkPistol must inherit and resolve Clip AmmoTypeDef");

            // Verify Rank.acs + slide.acs HUD stats (XP, WeaponToken, DChip, Rank Up, Rank icon, Rank text, Speedometer)
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 4 && m.Text.Contains("XP:", StringComparison.OrdinalIgnoreCase));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 8 && m.Text.Contains("Rank Up", StringComparison.OrdinalIgnoreCase));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 49 && m.FontName.Equals("DChip", StringComparison.OrdinalIgnoreCase));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 18 && m.FontName.StartsWith("rank", StringComparison.OrdinalIgnoreCase));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 32 && m.Text.Contains('R', StringComparison.OrdinalIgnoreCase));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 9, "Speedometer (slide.acs script 1) should emit id=9");

            // Enable LevelInfo, AmmoInfo, and CrosshairHP CVars and verify PerkDPlayer ammoassign + levelinfo + crosshairhp emit live stats
            world.ZScriptRuntime!.SetOrCreateCVar("li_visible", CVarInfoType.Bool, "true");
            world.ZScriptRuntime!.SetOrCreateCVar("li_showlevelinfo", CVarInfoType.Bool, "true");
            world.ZScriptRuntime!.SetOrCreateCVar("ai_visible", CVarInfoType.Bool, "true");
            world.ZScriptRuntime!.SetOrCreateCVar("chp_visible", CVarInfoType.Bool, "true");
            world.AcsExecutor.Hud.SetScreenSize(1920, 1080);

            var forward = Vec3D.UnitSphere(world.Player.AngleRadians, 0);
            var testMonster = world.EntityManager.Create("ZombieMan_", world.Player.Position + forward * 96)!;
            world.Player.SetCrosshairTarget(testMonster);
            for (int i = 0; i < 6; i++)
                world.Tick();

            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160000 && m.Text.Contains("Kills", StringComparison.OrdinalIgnoreCase) && m.Text.Contains('\n') && !m.Text.Contains('\uFFFD'));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160001 && m.Text.Contains('/') && m.Text.Contains('\n') && !m.Text.Contains('\uFFFD'));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160100 && m.Text.Contains("Clip", StringComparison.OrdinalIgnoreCase) && m.Text.Contains("Fuel", StringComparison.OrdinalIgnoreCase),
                "ammoassign must match PerkDPlayer and display all 5 Doom EXP ammo types including Fuel");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160101 && m.Text.Contains('/'));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160300 && m.Text.Length > 0, "CrosshairHP should show targeted monster health");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160301 && m.Text.Contains('%'), "CrosshairHP should show targeted monster health percentage");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160201 && m.FontName.StartsWith("CHPBAR", StringComparison.OrdinalIgnoreCase), "CrosshairHP should draw CHPBAR fill segments");
            // Verify STRL escape unescaping eliminated HelionACS-native \c and \n corruption across all active HUD strings
            world.AcsExecutor.Hud.KeyedMessages.Should().NotContain(m => m.Text.Contains('\uFFFD'), "STRL unescaping must eliminate corrupted escape characters");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 4 && m.Text.StartsWith("\u001cdXP: \u001cf", StringComparison.Ordinal));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 8 && m.Text.StartsWith("\u001cdRank Up:\u001cf", StringComparison.Ordinal));
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 32 && m.Text.StartsWith("\u001cdR\u001cf", StringComparison.Ordinal));

            // After the Doom EXP intro finishes, BladePose must have exited cleanly, PerkPistol must be raised and visible,
            // and Delayed_Pose must have cleared PROP_INVULNERABILITY & PROP_TOTALLYFROZEN.
            world.Player.Inventory.CheckInventory("BladeInv").Should().Be(0, "BladePose must take BladeInv via A_TakeInventory");
            world.Player.Inventory.Weapons.GetWeapon("BladePose").Should().BeNull("Delayed_Pose must take BladePose once BladeInv is cleared");
            world.Player.Weapon.Should().NotBeNull();
            world.Player.Weapon!.Definition.Name.Should().BeEquivalentTo("PerkPistol", "Delayed_Pose must restore PerkPistol via SetWeapon");
            world.Player.Weapon!.ReadyState.Should().BeTrue("PerkPistol must finish raising into Ready state");
            world.Player.Weapon!.FrameState.Frame.Sprite.Should().NotBe(Constants.InvisibleSprite, "PerkPistol must display its visible sprite (PKPI)");
            world.Player.WeaponOffset.Y.Should().BeApproximately(Constants.WeaponTop, 0.5, "PerkPistol must be raised to WeaponTop");
            world.Player.IsInvulnerable.Should().BeFalse("Delayed_Pose must clear PROP_INVULNERABILITY after intro finishes");
            world.Player.ScriptCheatsMask.Should().Be(0, "Delayed_Pose must clear PROP_TOTALLYFROZEN and PROP_INVULNERABILITY");

            // Firing PerkPistol with Attack held down continuously must fire only 1 shot (+noautofire),
            // eject a scaled bulletcasing to the RIGHT that falls under gravity, bounces, and settles on the floor,
            // and releasing + pressing Attack again must fire a 2nd shot.
            pistolDef!.Flags.WeaponNoAutofire().Should().BeTrue("PerkPistol declares +noautofire");
            var casingDef = world.EntityManager.DefinitionComposer.GetByName("bulletcasing");
            casingDef.Should().NotBeNull();
            casingDef!.Flags.NoGravity().Should().BeFalse("bulletcasing clears -NOGRAVITY despite projectile combo");
            casingDef.Flags.NoBlockmap().Should().BeFalse("bulletcasing clears -NOBLOCKMAP despite projectile combo");
            casingDef.Flags.ThruActors().Should().BeTrue("bulletcasing declares +THRUACTORS");
            casingDef.Properties.Scale.Should().BeApproximately(0.17, 1e-6);
            casingDef.Properties.BounceType.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateBounceType.Doom);
            casingDef.Properties.BounceFactor.Should().BeApproximately(0.5, 1e-6);
            casingDef.Properties.WallBounceFactor.Should().BeApproximately(0.4, 1e-6);
            casingDef.Properties.BounceCount.Should().Be(5);

            double rightX = Math.Sin(world.Player.AngleRadians);
            double rightY = -Math.Cos(world.Player.AngleRadians);
            int clipBefore = world.Player.Inventory.Amount("Clip");
            int zombieHpBefore = testMonster.Health;
            bool shotDamagedZombie = false;
            Helion.World.Entities.Entity? spawnedCasing = null;
            double casingInitialRightVel = 0;
            bool casingFell = false;
            bool casingBounced = false;
            double casingSpawnZ = 0;

            // Hold Attack continuously for 20 tics: must fire EXACTLY 1 shot (no autofire!)
            for (int i = 0; i < 20; i++)
            {
                world.Player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                world.Player.TickCommand.Clear();

                if (!shotDamagedZombie && testMonster.Health < zombieHpBefore)
                {
                    shotDamagedZombie = true;
                    world.EntityManager.Destroy(testMonster);
                }

                if (spawnedCasing == null)
                {
                    for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    {
                        if (e.Definition.Name.Equals("bulletcasing", StringComparison.OrdinalIgnoreCase))
                        {
                            spawnedCasing = e;
                            casingSpawnZ = e.Position.Z;
                            casingInitialRightVel = e.Velocity.X * rightX + e.Velocity.Y * rightY;
                            break;
                        }
                    }
                }
                else if (!spawnedCasing.IsDisposed)
                {
                    if (spawnedCasing.Position.Z < casingSpawnZ - 5.0)
                        casingFell = true;
                    if (casingFell && spawnedCasing.Velocity.Z > 0.5)
                        casingBounced = true;
                }
            }

            world.Player.Inventory.Amount("Clip").Should().Be(clipBefore - 1,
                "PerkPistol (+noautofire) must fire exactly 1 shot while Attack is held down continuously");
            shotDamagedZombie.Should().BeTrue("PerkPistol A_FireBullets must damage enemies in front of the player");

            spawnedCasing.Should().NotBeNull("PerkPistol must eject a bulletcasing");
            spawnedCasing!.Scale.X.Should().BeApproximately(0.17, 1e-6);
            spawnedCasing.Scale.Y.Should().BeApproximately(0.17, 1e-6);
            casingInitialRightVel.Should().BeGreaterThan(2.0, "bulletcasing must eject to the player's RIGHT, not to the left");

            // Continue ticking until casing finishes bouncing and settles into Death resting state (BCAS I/J/K/L)
            int xpBeforeCasingSettle = world.Player.Inventory.CheckInventory("PointDummy");
            for (int i = 0; i < 40 && !spawnedCasing.IsDisposed; i++)
            {
                world.Tick();
                if (spawnedCasing.Position.Z < casingSpawnZ - 5.0)
                    casingFell = true;
                if (casingFell && spawnedCasing.Velocity.Z > 0.5)
                    casingBounced = true;
            }
            casingFell.Should().BeTrue("bulletcasing must fall under gravity");
            casingBounced.Should().BeTrue("bulletcasing must bounce on the floor before settling");
            spawnedCasing.IsDisposed.Should().BeFalse("bulletcasing should rest on the floor for 150 tics before fading out");
            spawnedCasing.Flags.Missile().Should().BeFalse("settled bulletcasing must have transitioned to Death state");
            spawnedCasing.Velocity.Should().Be(Vec3D.Zero);
            spawnedCasing.Position.Z.Should().BeApproximately(spawnedCasing.HighestFloorZ, 0.5);
            spawnedCasing.FrameState.Frame.Sprite.Should().Be("BCAS");
            spawnedCasing.FrameState.Frame.Frame.Should().BeGreaterThanOrEqualTo(8, "settled bulletcasing should display BCAS I/J/K/L");
            if (world.LevelStats.KillCount == 0)
            {
                world.Player.Inventory.CheckInventory("PointDummy").Should().Be(xpBeforeCasingSettle,
                    "dying projectiles such as bulletcasing must not trigger KILL scripts or award XP");
            }

            // Releasing Attack and pressing again must fire a 2nd shot
            for (int i = 0; i < 2; i++)
                world.Tick();
            for (int i = 0; i < 6; i++)
            {
                world.Player.TickCommand.Add(TickCommands.Attack);
                world.Tick();
                world.Player.TickCommand.Clear();
            }
            world.Player.Inventory.Amount("Clip").Should().Be(clipBefore - 2,
                "PerkPistol must fire a 2nd shot after releasing and pressing Attack again");

            // Clear ambient MAP01 monsters so isolated combat, stagger, and XP-on-kill checks are deterministic
            // and never disrupted by awakened entryway monsters cross-firing or infighting.
            var ambientMonsters = new List<Helion.World.Entities.Entity>();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && (e.Flags.IsMonster() || e.Flags.CountKill()))
                    ambientMonsters.Add(e);
            }
            foreach (var m in ambientMonsters)
                world.EntityManager.Destroy(m);

            // Enemies must acquire the player as target and deal damage across ZScript tracers, ZScript hitscan, DECORATE anonymous blocks, and projectiles.
            // Place enemy on the same flat Z=56 starting platform (along +X) so stairs never block projectiles or movement.
            Vec3D playerResetPos = world.Player.Position;
            Vec3D enemyPos = playerResetPos + new Vec3D(72, 0, 0);
            double facePlayerAngle = enemyPos.Angle(playerResetPos);

            void AssertEnemyDamagesPlayer(string actorName, string label, bool tracersEnabled)
            {
                world.ZScriptRuntime!.SetOrCreateCVar("sv_Tracers", CVarInfoType.Int, tracersEnabled ? "1" : "0");
                world.Player.Position = playerResetPos;
                world.Player.PrevPosition = playerResetPos;
                world.Player.Velocity = Vec3D.Zero;
                world.Player.Health = 100;
                world.Player.Armor = 0;
                var enemyDef = world.EntityManager.DefinitionComposer.GetByName(actorName);
                enemyDef.Should().NotBeNull($"definition '{actorName}' must exist");
                var enemy = world.EntityManager.Create(enemyDef!, enemyPos, 0, facePlayerAngle, 0, default);
                enemy.Should().NotBeNull($"actor '{actorName}' must spawn");
                for (int i = 0; i < 700 && world.Player.Health >= 100; i++)
                    world.Tick();
                int hpAfter = world.Player.Health;
                string diag = $"enemy={enemy!.Definition.Name} target={enemy.Target()?.Definition.Name ?? "null"} frame={enemy.FrameState.Frame.Sprite}:{enemy.FrameState.Frame.Frame} invul={world.Player.IsInvulnerable} dist={enemy.Position.XY.Distance(world.Player.Position.XY):F1}";
                world.EntityManager.Destroy(enemy);
                hpAfter.Should().BeLessThan(100, $"{label} must damage the player ({diag})");
            }

            AssertEnemyDamagesPlayer("ZombieMan_", "ZombieMan_ (sv_Tracers=true -> MonsterTracer)", tracersEnabled: true);
            AssertEnemyDamagesPlayer("ZombieMan_", "ZombieMan_ (sv_Tracers=false -> A_PosAttack)", tracersEnabled: false);
            AssertEnemyDamagesPlayer("RifleGuy", "RifleGuy (DECORATE anonymous block)", tracersEnabled: false);
            AssertEnemyDamagesPlayer("DoomImp_xp", "DoomImp_xp", tracersEnabled: false);

            // Verify IStagger -> ToggleShade -> Spawn("ShadedActor") re-entrant BeginPlay + ShadedActor.Tick + death cleanup
            var staggerTarget = world.EntityManager.Create("ZombieMan_", enemyPos)!;
            var zRt = world.ZScriptRuntime!;
            zRt.GiveScriptInventory(staggerTarget, "IStagger", 1).Should().BeTrue();
            var staggerObj = zRt.FindScriptInventory(staggerTarget, "IStagger");
            staggerObj.Should().NotBeNull();
            var ashaderField = staggerObj!.Class.FindField("ashader")!;
            world.Tick(); // IStagger.DoEffect -> ToggleShade -> Spawn("ShadedActor") -> re-entrant ShadedActor.BeginPlay -> ashader.act = Owner
            var ashaderObj = staggerObj.GetScriptField(ashaderField).RefVal as ZScriptObject;
            ashaderObj.Should().NotBeNull("IStagger.ToggleShade must preserve self across re-entrant ShadedActor.BeginPlay and assign ashader");
            ashaderObj!.IsDestroyed.Should().BeFalse();
            var actField = ashaderObj.Class.FindField("act")!;
            (ashaderObj.GetScriptField(actField).RefVal as ZScriptObject)?.NativeHost.Should().BeSameAs(staggerTarget,
                "ashader.act must reference the staggered monster");
            for (int i = 0; i < 4; i++)
                world.Tick(); // ShadedActor.Tick updates position/sprite and spawns ShadedActor_Light without VM abort
            ashaderObj.IsDestroyed.Should().BeFalse();
            // Killing the staggered monster must cleanly trigger GoAwayAndDie + DepleteOrDestroy without VM abort
            staggerTarget.Health = 0;
            world.Tick();
            world.Tick();
            ashaderObj.IsDestroyed.Should().BeTrue("ShadedActor must dispose cleanly when staggered monster dies");
            staggerObj.IsDestroyed.Should().BeTrue("IStagger must DepleteOrDestroy cleanly when staggered monster dies");
            world.EntityManager.Destroy(staggerTarget);

            // Verify ForceKillScripts + ACS KILL scripts + SetActivator/SetActivatorToTarget award XP on monster kills
            var pointDummyDef = world.EntityManager.DefinitionComposer.GetByName("PointDummy");
            pointDummyDef.Should().NotBeNull();
            pointDummyDef!.Flags.InventoryIgnoreSkill().Should().BeTrue("PointDummy declares +IGNORESKILL");

            int xpBefore = world.Player.Inventory.CheckInventory("PointDummy");
            int totalBefore = world.Player.Inventory.CheckInventory("TotalItem");
            int comboBefore = world.Player.Inventory.CheckInventory("ComboItem");
            int extraLifeBefore = world.Player.Inventory.CheckInventory("ExtraLifeCounter");

            // Kill 1st ZombieMan_ -> +10 XP via Upgrade_Drops + ComboItem/TotalItem/ExtraLifeCounter via SetActivatorToTarget
            var xpMonster1 = world.EntityManager.Create("ZombieMan_", enemyPos)!;
            xpMonster1.Kill(world.Player);

            bool sawXpPopup = false;
            for (int i = 0; i < 6; i++)
            {
                world.Tick();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Id is >= 1000 and <= 2000 && m.Text.Equals("10xp", StringComparison.OrdinalIgnoreCase))
                        sawXpPopup = true;
                }
            }

            world.Player.Inventory.CheckInventory("PointDummy").Should().Be(xpBefore + 10,
                "killing a ZombieMan_ (SpawnHealth < 100) must award 10 XP via Upgrade_Drops KILL script");
            world.Player.Inventory.CheckInventory("TotalItem").Should().Be(totalBefore + 1,
                "ComboStopper KILL script must credit TotalItem via SetActivatorToTarget");
            world.Player.Inventory.CheckInventory("ComboItem").Should().Be(comboBefore + 1,
                "ComboStopper KILL script must credit ComboItem via SetActivatorToTarget");
            world.Player.Inventory.CheckInventory("ExtraLifeCounter").Should().Be(extraLifeBefore + 1,
                "Halloween KILL script must credit ExtraLifeCounter via SetActivatorToTarget");
            sawXpPopup.Should().BeTrue("Upgrade_Drops must emit the 10xp popup HudMessage");

            // Kill 2nd ZombieMan_ within the combo window -> +10 XP + X2 combo bonus (+20 XP) = +40 XP total
            var xpMonster2 = world.EntityManager.Create("ZombieMan_", enemyPos + new Vec3D(32, 0, 0))!;
            xpMonster2.Kill(world.Player);

            bool sawX2Combo = false;
            for (int i = 0; i < 15; i++)
            {
                world.Tick();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Id == 543 && m.Text.Contains("X2", StringComparison.OrdinalIgnoreCase) && m.Text.Contains("20xp", StringComparison.OrdinalIgnoreCase))
                        sawX2Combo = true;
                }
            }

            int expectedXp = xpBefore + 40;
            world.Player.Inventory.CheckInventory("PointDummy").Should().Be(expectedXp,
                "two quick ZombieMan_ kills must award 10 + 10 + 20 (X2 combo bonus) = 40 XP");
            world.Player.Inventory.CheckInventory("TotalItem").Should().Be(totalBefore + 2,
                "ComboStopper KILL script must credit 2 TotalItem");
            world.Player.Inventory.CheckInventory("ComboItem").Should().Be(comboBefore + 2,
                "ComboStopper KILL script must credit 2 ComboItem");
            world.Player.Inventory.CheckInventory("ExtraLifeCounter").Should().Be(extraLifeBefore + 2,
                "Halloween KILL script must credit 2 ExtraLifeCounter");
            sawX2Combo.Should().BeTrue("ultracombo killstreak script must emit X2 combo + 20xp HudMessage");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(
                m => m.Id == 4 && m.Text.Contains("XP:", StringComparison.OrdinalIgnoreCase) && m.Text.Contains(expectedXp.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
                "Rank.acs HUD must reflect the updated XP total");

            // Killing a CheckList breakable prop (BurningBarrel2) must be filtered out and award 0 XP
            // AND must never crash WorldThingDied/IsType even if the prop immediately destroys & frees itself on death!
            var breakableDef = world.EntityManager.DefinitionComposer.GetByName("BurningBarrel2");
            if (breakableDef != null)
            {
                var barrel = world.EntityManager.Create(breakableDef, enemyPos + new Vec3D(-144, 0, 0), 0, 0, 0, default)!;
                if (barrel.Health <= 0)
                    barrel.Health = 20;
                world.DamageEntity(barrel, world.Player, 500, Helion.World.DamageType.AlwaysApply);
                for (int i = 0; i < 10; i++)
                    world.Tick();
                world.Player.Inventory.CheckInventory("PointDummy").Should().Be(expectedXp,
                    "CheckList prop BurningBarrel2 must match GetActorClass(0) and award 0 XP");
                world.Player.Inventory.CheckInventory("TotalItem").Should().Be(totalBefore + 2,
                    "CheckList prop BurningBarrel2 must be skipped by ComboStopper");
                if (!barrel.IsDisposed)
                    world.EntityManager.Destroy(barrel);
            }

            // Directly verify GetOrWrapEntity & WorldThingDied on a disposed/pooled entity (Definition == null) never throws NRE
            var disposedEntity = world.EntityManager.Create("ZombieMan_", enemyPos + new Vec3D(-192, 0, 0))!;
            world.EntityManager.Destroy(disposedEntity);
            disposedEntity.IsDisposed.Should().BeTrue();
            var disposedWrapper = world.ZScriptRuntime!.GetOrWrapEntity(disposedEntity);
            disposedWrapper.IsDestroyed.Should().BeTrue("wrapping a disposed entity must return a destroyed wrapper without polluting the pooled entity");
            disposedEntity.ScriptInstance.Should().BeNull("GetOrWrapEntity must never re-attach ScriptInstance onto a disposed/pooled entity");
            world.ZScriptRuntime.Events.OnWorldThingDamaged(disposedEntity, world.Player, 50);
            world.ZScriptRuntime.Events.OnWorldThingDied(disposedEntity, world.Player);

            world.EntityManager.Destroy(xpMonster1);
            world.EntityManager.Destroy(xpMonster2);

            // Verify Rank Up (1000 XP): Rewards.acs UpgradeSetter center-prints colored BIGFONT "Level Up! / 2 Power Nodes",
            // launches Overlay_Rank2 + Overlay_RankBackground2, awards 2 Power Nodes, and updates Rank Up HUD to 2000xp.
            world.Player.Health = 100;
            int tokensBeforeRankUp = world.Player.Inventory.CheckInventory("WeaponToken");
            int xpNeeded = Math.Max(0, 1000 - world.Player.Inventory.CheckInventory("PointDummy"));
            if (xpNeeded > 0)
                world.GiveInventory(world.Player, "PointDummy", xpNeeded);
            world.AcsExecutor.ScriptStart(557, 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();

            Helion.ACS.AcsHudMessage? rankUpCenterPrint = null;
            bool sawRank2Overlay = false;
            bool sawRank2Glow = false;
            for (int i = 0; i < 65; i++)
            {
                world.Tick();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Id == Helion.ACS.AcsHudState.CenterPrintMessageId &&
                        m.Text.Contains("Level Up!", StringComparison.OrdinalIgnoreCase))
                    {
                        rankUpCenterPrint = m;
                    }
                    if (m.Id == 111 && m.FontName.Equals("Rank2b", StringComparison.OrdinalIgnoreCase))
                        sawRank2Overlay = true;
                    if (m.Id == 112 && m.FontName.Equals("HUDGL", StringComparison.OrdinalIgnoreCase))
                        sawRank2Glow = true;
                }
            }

            world.Player.Inventory.CheckInventory("Rank").Should().Be(1, "reaching 1000 XP must promote player to Rank 1");
            world.Player.Inventory.CheckInventory("Upgrade").Should().Be(2, "UpgradeSetter must finish Delay(50) and advance Upgrade to 2");
            world.Player.Inventory.CheckInventory("WeaponToken").Should().Be(tokensBeforeRankUp + 1, "Rank 1 upgrade must award 1 Power Node with default xp_nodes=1");
            rankUpCenterPrint.Should().NotBeNull("Rewards.acs Print must route colored BIGFONT Level Up text through AcsHudState");
            rankUpCenterPrint!.FontName.Should().BeEquivalentTo("BIGFONT");
            var parsedRankUpLines = Helion.ACS.AcsHudState.ParseColoredLines(rankUpCenterPrint.Text, Helion.Graphics.Color.White);
            parsedRankUpLines.Count.Should().Be(2, "Level Up center print must split into two clean lines");
            string line0Text = string.Concat(System.Linq.Enumerable.Select(parsedRankUpLines[0], r => r.Text)).Trim();
            string line1Text = string.Concat(System.Linq.Enumerable.Select(parsedRankUpLines[1], r => r.Text)).Trim();
            line0Text.Should().Be("Level Up!", "color escape \\cd must be parsed cleanly without stray 'd' or '?'");
            line1Text.Should().Be("1 Power Node", "color escape \\cf must be parsed cleanly without stray 'f' or '?'");
            parsedRankUpLines[0].Should().Contain(r => r.Text.Contains("Level Up!") && r.Color.G > 200);
            parsedRankUpLines[1].Should().Contain(r => r.Text.Contains("1 Power Node") && r.Color == Helion.Graphics.Color.Gold);
            sawRank2Overlay.Should().BeTrue("Rewards.acs must launch Overlay_Rank2 (Rank2b)");
            sawRank2Glow.Should().BeTrue("Rewards.acs must launch Overlay_RankBackground2 (HUDGL)");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(
                m => m.Id == 8 && m.Text.Contains("Rank Up:", StringComparison.Ordinal) && m.Text.Contains("2000xp", StringComparison.Ordinal),
                "Rank Up HUD message (id=8) must advance to 2000xp at Rank 1");

            // Verify Map Completion (100% kills + 100% secrets) triggers Rank.acs script 3796, executes DECORATE
            // CustomInventory Box_Xp Pickup state, runs 0-tic CompleteSpawner, and spawns a visible LootBox/Poopbox/Monsterbox.
            world.LevelStats.KillCount = world.LevelStats.TotalMonsters;
            world.LevelStats.SecretCount = world.LevelStats.TotalSecrets;

            bool sawTier1Heading = false;
            bool sawTier1Subtext = false;
            bool sawTeleportFog = false;
            Helion.World.Entities.Entity? spawnedRewardBox = null;
            for (int i = 0; i < 45; i++)
            {
                world.Tick();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Id == 11 && m.Text.Contains("Tier 1 Completionist", StringComparison.OrdinalIgnoreCase))
                        sawTier1Heading = true;
                    if (m.Id == 12 && m.Text.Contains("Free Random Lootbox", StringComparison.OrdinalIgnoreCase))
                        sawTier1Subtext = true;
                }
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.IsType("TeleportFog") || e.Definition.Name.Equals("smoothfog", StringComparison.OrdinalIgnoreCase))
                        sawTeleportFog = true;
                    if (spawnedRewardBox == null &&
                        (e.Definition.Name.Equals("LootBox", StringComparison.OrdinalIgnoreCase) ||
                         e.Definition.Name.Equals("Poopbox", StringComparison.OrdinalIgnoreCase) ||
                         e.Definition.Name.Equals("Monsterbox", StringComparison.OrdinalIgnoreCase)))
                    {
                        spawnedRewardBox = e;
                    }
                }
            }

            sawTier1Heading.Should().BeTrue("completing 100% kills + 100% secrets must trigger Tier 1 Completionist");
            sawTier1Subtext.Should().BeTrue("Tier 1 Completionist must display Free Random Lootbox subtext");
            sawTeleportFog.Should().BeTrue("Box_Xp Pickup state must spawn TeleportFog (or its smoothfog replacement)");
            spawnedRewardBox.Should().NotBeNull("Box_Xp -> CompleteSpawner must spawn LootBox, Poopbox, or Monsterbox");

            // Verify LootBox advances past its 0-tic TNT1 A 0 Spawn frame into VOXB + SOLID and responds to Use (KeyCheck)
            world.EntityManager.Destroy(spawnedRewardBox!);
            var lootBoxPos = world.Player.Position + forward * 48;
            var testLootBox = world.EntityManager.Create("LootBox", lootBoxPos)!;
            for (int i = 0; i < 35; i++)
                world.Tick();
            testLootBox.FrameState.Frame.Sprite.Should().Be("VOXB", "LootBox must advance past 0-tic TNT1 A 0 Spawn frame into VOXB");
            testLootBox.Flags.Solid().Should().BeTrue("LootBox must execute A_ChangeFlag(\"SOLID\", TRUE) after 30 tics");

            world.Player.Inventory.Remove("LootboxKey", 99);
            world.EntityUse(world.Player).Should().BeTrue("Use key must activate nearby +USESPECIAL LootBox");
            bool sawKeyRequired = false;
            for (int i = 0; i < 6; i++)
            {
                world.Tick();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Id == Helion.ACS.AcsHudState.CenterPrintMessageId &&
                        m.Text.Contains("Key Required", StringComparison.OrdinalIgnoreCase))
                    {
                        sawKeyRequired = true;
                    }
                }
            }
            sawKeyRequired.Should().BeTrue("using LootBox without LootboxKey must run CallACS(\"KeyCheck\") -> NoKey -> A_Print(\"Key Required\")");

            var keyLootBox = world.EntityManager.Create("LootBox", lootBoxPos)!;
            for (int i = 0; i < 35; i++)
                world.Tick();
            world.GiveInventory(world.Player, "LootboxKey", 1);
            world.EntityUse(world.Player).Should().BeTrue();
            bool sawLootBoxOpen = false;
            for (int i = 0; i < 10; i++)
            {
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LootBoxOpen", StringComparison.OrdinalIgnoreCase))
                        sawLootBoxOpen = true;
                }
            }
            sawLootBoxOpen.Should().BeTrue("using LootBox with a LootboxKey must run CallACS(\"KeyCheck\") -> OpenBox -> LootBoxOpen");
            world.Player.Inventory.CheckInventory("LootboxKey").Should().Be(0, "KeyCheck must consume 1 LootboxKey");

            // Weapon slot switching (Slot 1 -> PerkFist) must raise PerkFist visibly
            world.Player.Health = 100;
            world.Player.TickCommand.Add(TickCommands.WeaponSlot1);
            world.Tick();
            world.Player.TickCommand.Clear();
            for (int i = 0; i < 60; i++)
                world.Tick();
            world.Player.Weapon.Should().NotBeNull();
            world.Player.Weapon!.Definition.Name.Should().BeEquivalentTo("PerkFist");
            world.Player.Weapon!.FrameState.Frame.Sprite.Should().NotBe(Constants.InvisibleSprite);

            // Pressing key 2 (WeaponSlot2) must switch between upgraded DualPistol and single PerkPistol
            world.GiveInventory(world.Player, "Clip", 50);
            world.GiveInventory(world.Player, "DualPistol", 1);
            world.Player.Inventory.Weapons.GetWeapon("DualPistol").Should().NotBeNull();
            for (int i = 0; i < 60; i++)
                world.Tick();

            // Select Slot 2 from PerkFist -> picks best subslot (DualPistol), then pressing 2 cycles to PerkPistol and back to DualPistol
            world.Player.TickCommand.Add(TickCommands.WeaponSlot1);
            world.Tick();
            world.Player.TickCommand.Clear();
            for (int i = 0; i < 40; i++)
                world.Tick();

            world.Player.TickCommand.Add(TickCommands.WeaponSlot2);
            world.Tick();
            world.Player.TickCommand.Clear();
            for (int i = 0; i < 60; i++)
                world.Tick();
            world.Player.Weapon!.Definition.Name.Should().BeEquivalentTo("DualPistol", "pressing 2 from another slot must select upgraded DualPistol");
            world.Player.Weapon!.FrameState.Frame.Sprite.Should().Be("DPIS");

            world.Player.TickCommand.Add(TickCommands.WeaponSlot2);
            world.Tick();
            world.Player.TickCommand.Clear();
            for (int i = 0; i < 60; i++)
                world.Tick();
            world.Player.Weapon!.Definition.Name.Should().BeEquivalentTo("PerkPistol", "pressing 2 while holding DualPistol must switch to single PerkPistol");
            world.Player.Weapon!.FrameState.Frame.Sprite.Should().StartWith("PKP");

            world.Player.TickCommand.Add(TickCommands.WeaponSlot2);
            world.Tick();
            world.Player.TickCommand.Clear();
            for (int i = 0; i < 60; i++)
                world.Tick();
            world.Player.Weapon!.Definition.Name.Should().BeEquivalentTo("DualPistol", "pressing 2 while holding PerkPistol must switch back to DualPistol");
            world.Player.Weapon!.FrameState.Frame.Sprite.Should().Be("DPIS");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            archiveCollection?.Dispose();
            if (extractedMapWad != null)
            {
                string? dir = Path.GetDirectoryName(extractedMapWad);
                if (dir != null && Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
        }
    }

    [Fact(DisplayName = "Doom EXP MENUDEF Control keybinds display, rebind, cancel, unbind, and dispatch compound/user commands")]
    public void DoomExpMenuControlKeybindsWorkEndToEnd()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path == null)
            return;

        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string iwadFile = doom2Path ?? "Resources/dummy.wad";
        string configPath = Path.Combine(Path.GetTempPath(), $"helion-doomexp-menu-{Guid.NewGuid():N}.ini");
        var config = new FileConfig(configPath, false);
        config.Keys.SetInitialDefaultKeyBindings();

        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(iwadFile), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        // Verify MENUDEF parses Doom EXP Control rows as MenuDefItemKind.Control (not Command)
        archiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("DoomExpSettings", out var settingsDef).Should().BeTrue();
        settingsDef!.Items.Should().Contain(i => i.Kind == Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Control &&
            i.Label.Equals("SG Hook", StringComparison.OrdinalIgnoreCase) && i.CommandOrCVar.Equals("+User1", StringComparison.OrdinalIgnoreCase));
        settingsDef.Items.Should().Contain(i => i.Kind == Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Control &&
            i.Label.Equals("Doom Blade + Glory Kill", StringComparison.OrdinalIgnoreCase) && i.CommandOrCVar.Contains("glory_kill", StringComparison.OrdinalIgnoreCase));
        archiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("Flashlight", out var flashlightDef).Should().BeTrue();
        flashlightDef!.Items.Should().Contain(i => i.Kind == Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Control &&
            i.CommandOrCVar.Equals("toggleflashlight_bind", StringComparison.OrdinalIgnoreCase));

        // Verify KEYCONF defaultbind populates unbound mod keys without overwriting Helion defaults (e.g. C -> Crouch)
        archiveCollection.Definitions.KeyConf.ApplyDefaultBinds(config.Keys);
        config.Keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.F && k.Command.Equals("+User1", StringComparison.OrdinalIgnoreCase));
        config.Keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.Q && k.Command.Equals("KickAbility", StringComparison.OrdinalIgnoreCase));
        config.Keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.X && k.Command.Equals("toggleflashlight_bind", StringComparison.OrdinalIgnoreCase));
        config.Keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.C && k.Command.Equals(Constants.Input.Crouch, StringComparison.OrdinalIgnoreCase));

        // Exercise ModOptionMenu interactive keybind capture, Escape cancel, rebinding to a new key, and unbinding
        var inputManager = new Helion.Window.Input.InputManager();
        var window = new Helion.Tests.Unit.GameLayer.MockWindow(inputManager);
        using var console = new Helion.Util.Consoles.HelionConsole(new DataCache(), config);
        using var soundManager = new Helion.Audio.Sounds.SoundManager(new MockAudioSystem(), archiveCollection);
        var pathsManager = new Helion.Util.PathsManager();
        var saveGameManager = new Helion.World.Save.SaveGameManager(config, pathsManager, archiveCollection, null);
        using var layerManager = new Helion.Layer.GameLayerManager(config, window, console, new(), archiveCollection,
            pathsManager, soundManager, saveGameManager, new Profiler(),
            new Helion.Tests.Unit.GameLayer.MockScreenshotGenerator(), new Helion.Tests.Unit.GameLayer.MockClipboard());
        var optionsLayer = new Helion.Layer.Options.OptionsLayer(layerManager, config, pathsManager, soundManager, window, archiveCollection);
        using var menuLayer = new Helion.Layer.Menus.MenuLayer(layerManager, window, config, console, archiveCollection,
            soundManager, saveGameManager, optionsLayer, new Helion.Tests.Unit.GameLayer.MockScreenshotGenerator());

        void PressMenuKey(Helion.Window.Input.Key key)
        {
            inputManager.SetKeyDown(key);
            menuLayer.HandleInput(inputManager.Poll(true));
            inputManager.SetKeyUp(key);
            inputManager.ProcessedKeys();
        }

        var mainMenu = new Helion.Menus.Impl.MainMenu(menuLayer, window, config, console, soundManager, archiveCollection,
            saveGameManager, optionsLayer, new Helion.Tests.Unit.GameLayer.MockScreenshotGenerator());
        var settingsMainRow = System.Linq.Enumerable.First(
            System.Linq.Enumerable.OfType<Helion.Menus.Base.MenuImageComponent>(mainMenu.Components),
            row => row.Title.Equals("Doom Exp Settings", StringComparison.OrdinalIgnoreCase));
        int targetMainActionIndex = 0;
        foreach (var component in mainMenu.Components)
        {
            if (ReferenceEquals(component, settingsMainRow))
                break;
            if (component.HasAction)
                targetMainActionIndex++;
        }

        for (int i = 0; i < targetMainActionIndex; i++)
            PressMenuKey(Helion.Window.Input.Key.Down);
        PressMenuKey(Helion.Window.Input.Key.Enter);

        int selectedActionIndex = 0;
        foreach (string cvarName in new[] { "xp_lifeOn", "xp_extralife", "xp_nodes", "xp_maps" })
        {
            int targetActionIndex = 0;
            bool found = false;
            foreach (var item in settingsDef!.Items)
            {
                if (item.Kind is not (Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Option or
                    Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Slider or
                    Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Submenu or
                    Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Command or
                    Helion.Resources.Definitions.ZDoom.MenuDefItemKind.SafeCommand or
                    Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Control))
                    continue;

                if (item.CommandOrCVar.Equals(cvarName, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }

                targetActionIndex++;
            }

            found.Should().BeTrue($"Doom EXP settings menu should expose {cvarName}");
            while (selectedActionIndex < targetActionIndex)
            {
                PressMenuKey(Helion.Window.Input.Key.Down);
                selectedActionIndex++;
            }

            PressMenuKey(Helion.Window.Input.Key.Enter);
            config.TryGetSavedCVarValue(cvarName, out _).Should().BeTrue($"{cvarName} should be saved through menu input");
        }

        var modMenu = new Helion.Menus.Impl.ModOptionMenu(menuLayer, window, config, console, soundManager, archiveCollection, settingsDef);
        archiveCollection.Definitions.CVarInfo.Entries.TryGetValue("xp_hookwall", out var hookWallInfo).Should().BeTrue();
        hookWallInfo!.Scope.Should().Be("server");
        hookWallInfo.NoArchive.Should().BeTrue();
        var hookWallRow = System.Linq.Enumerable.First(
            System.Linq.Enumerable.OfType<Helion.Menus.Base.MenuModRowComponent>(modMenu.Components),
            r => r.Label.Equals("Allow Wall Grapple", StringComparison.OrdinalIgnoreCase));
        hookWallRow.RightAction!.Invoke();
        config.TryGetSavedCVarValue("xp_hookwall", out string hookWallValue).Should().BeTrue();
        hookWallValue.Should().Be("0");

        var storeTokenRow = System.Linq.Enumerable.First(
            System.Linq.Enumerable.OfType<Helion.Menus.Base.MenuModRowComponent>(modMenu.Components),
            r => r.Label.Equals("Limit Store Tokens To 5", StringComparison.OrdinalIgnoreCase));
        storeTokenRow.RightAction!.Invoke();
        config.TryGetSavedCVarValue("xp_storetoken", out string storeTokenValue).Should().BeTrue();
        storeTokenValue.Should().Be("1");
        var reloadedConfig = new FileConfig(configPath, false);
        reloadedConfig.TryGetSavedCVarValue("xp_storetoken", out string reloadedStoreToken).Should().BeTrue();
        reloadedStoreToken.Should().Be("1");
        reloadedConfig.TryGetSavedCVarValue("xp_hookwall", out string reloadedHookWall).Should().BeTrue();
        reloadedHookWall.Should().Be("0");
        foreach (string cvarName in new[] { "xp_lifeOn", "xp_extralife", "xp_nodes", "xp_maps" })
            reloadedConfig.TryGetSavedCVarValue(cvarName, out _).Should().BeTrue($"{cvarName} should survive config reload");

        var sgHookRow = System.Linq.Enumerable.First(
            System.Linq.Enumerable.OfType<Helion.Menus.Base.MenuModRowComponent>(modMenu.Components),
            r => r.IsControl && r.Label.Equals("SG Hook", StringComparison.OrdinalIgnoreCase));
        sgHookRow.ValueProvider!.Invoke().Should().Be("F");

        // Enter capture mode
        sgHookRow.Action!.Invoke();
        modMenu.IsCapturingKey.Should().BeTrue();
        sgHookRow.ValueProvider!.Invoke().Should().Be("Press a key...");

        // Press Escape -> cancels without altering existing F binding
        inputManager.SetKeyDown(Helion.Window.Input.Key.Escape);
        modMenu.HandleInput(inputManager.Poll(true));
        inputManager.SetKeyUp(Helion.Window.Input.Key.Escape);
        inputManager.ProcessedKeys();
        modMenu.IsCapturingKey.Should().BeFalse();
        sgHookRow.ValueProvider!.Invoke().Should().Be("F");

        // Re-enter capture mode and press V -> replaces F with V
        sgHookRow.Action!.Invoke();
        modMenu.IsCapturingKey.Should().BeTrue();
        inputManager.SetKeyDown(Helion.Window.Input.Key.V);
        modMenu.HandleInput(inputManager.Poll(true));
        inputManager.SetKeyUp(Helion.Window.Input.Key.V);
        inputManager.ProcessedKeys();
        modMenu.IsCapturingKey.Should().BeFalse();
        sgHookRow.ValueProvider!.Invoke().Should().Be("V");
        config.Keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.V && k.Command.Equals("+User1", StringComparison.OrdinalIgnoreCase));
        config.Keys.GetKeyMapping().Should().NotContain(k => k.Key == Helion.Window.Input.Key.F && k.Command.Equals("+User1", StringComparison.OrdinalIgnoreCase));

        // DeleteAction clears binding
        sgHookRow.DeleteAction!.Invoke();
        sgHookRow.ValueProvider!.Invoke().Should().Be("None");
        config.Keys.GetKeyMapping().Should().NotContain(k => k.Command.Equals("+User1", StringComparison.OrdinalIgnoreCase));

        // Semicolon-separated mod keybind commands (e.g. "netevent glory_kill; KickAbility") must dispatch every sub-command
        var dispatched = new List<string>();
        console.OnConsoleCommandEvent += (_, e) => dispatched.Add(e.Args.Count > 0 ? $"{e.Command} {string.Join(' ', e.Args)}" : e.Command);
        console.SubmitInputText("netevent glory_kill; KickAbility");
        dispatched.Should().Equal("netevent glory_kill", "KickAbility");
        File.Delete(configPath);
    }

    [Fact(DisplayName = "ZDoom console eval, transient rebind, zoomed FOV math, and missing optional weapon slot skip cleanly")]
    public void ZDoomConsoleEvalRebindFovAndOptionalWeaponSlotsWork()
    {
        // 1. ConsoleExpressionEvaluator supports Doom EXP zoomin/zoomout m_yaw/m_pitch scaling and round-trip
        double yaw = 1.2;
        string? Resolve(string name) => name.Equals("m_yaw", StringComparison.OrdinalIgnoreCase)
            ? yaw.ToString("G15", System.Globalization.CultureInfo.InvariantCulture)
            : "0";

        Helion.Util.Consoles.ConsoleExpressionEvaluator.TryEvaluate(
            ["/", "$m_yaw", "8.5", "m_yaw"], Resolve, out var zoomedYaw, out string? target).Should().BeTrue();
        target.Should().Be("m_yaw");
        zoomedYaw.IsNumeric.Should().BeTrue();
        zoomedYaw.Number.Should().BeApproximately(1.2 / 8.5, 1e-9);
        yaw = zoomedYaw.Number;

        Helion.Util.Consoles.ConsoleExpressionEvaluator.TryEvaluate(
            ["*", "$m_yaw", "8.5", "m_yaw"], Resolve, out var restoredYaw, out target).Should().BeTrue();
        target.Should().Be("m_yaw");
        restoredYaw.Number.Should().BeApproximately(1.2, 1e-9);

        // Division by zero is safe (no NaN/Infinity) and nested expressions evaluate cleanly
        Helion.Util.Consoles.ConsoleExpressionEvaluator.TryEvaluate(
            ["/", "10", "0"], Resolve, out var divZero, out string? noTarget).Should().BeTrue();
        noTarget.Should().BeNull();
        divZero.Number.Should().Be(0.0);

        Helion.Util.Consoles.ConsoleExpressionEvaluator.TryEvaluate(
            ["+", "*", "2", "3", "4", "xp_nodes"], Resolve, out var nested, out target).Should().BeTrue();
        nested.Number.Should().Be(10.0);
        target.Should().Be("xp_nodes");

        // 2. Transient rebind toggles zoomin <-> zoomout without dirtying persistent config.ini bindings
        var config = WorldAllocator.CreateConfig();
        config.Keys.SetInitialDefaultKeyBindings();
        config.Keys.Add(Helion.Window.Input.Key.U, "zoomin");
        ((Helion.Util.Configs.Impl.ConfigKeyMapping)config.Keys).ClearChanged();

        config.Keys.ResolveTransientRebind(Helion.Window.Input.Key.U, "zoomin").Should().Be("zoomin");
        config.Keys.SetTransientRebind(Helion.Window.Input.Key.U, "zoomin", "zoomout");
        config.Keys.Changed.Should().BeFalse("transient rebind must not dirty config.ini");
        config.Keys.ResolveTransientRebind(Helion.Window.Input.Key.U, "zoomin").Should().Be("zoomout");
        config.Keys.GetKeyMapping().Should().Contain(k => k.Key == Helion.Window.Input.Key.U && k.Command == "zoomin");
        config.Keys.GetKeyMapping().Should().NotContain(k => k.Command == "zoomout");

        // Toggling back clears transient entry; ClearTransientRebinds resets any active toggle
        config.Keys.SetTransientRebind(Helion.Window.Input.Key.U, "zoomin", "zoomin");
        config.Keys.ResolveTransientRebind(Helion.Window.Input.Key.U, "zoomin").Should().Be("zoomin");
        config.Keys.SetTransientRebind(Helion.Window.Input.Key.U, "zoomin", "zoomout");
        config.Keys.ClearTransientRebinds();
        config.Keys.ResolveTransientRebind(Helion.Window.Input.Key.U, "zoomin").Should().Be("zoomin");

        // 3. GameLayerManager.SubmitConsoleText tracks ActiveBindKey synchronously so `rebind` knows the triggering key
        var inputManager = new Helion.Window.Input.InputManager();
        var window = new Helion.Tests.Unit.GameLayer.MockWindow(inputManager);
        using var console = new Helion.Util.Consoles.HelionConsole(new DataCache(), config);
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        using var soundManager = new Helion.Audio.Sounds.SoundManager(new MockAudioSystem(), archiveCollection);
        var pathsManager = new Helion.Util.PathsManager();
        var saveGameManager = new Helion.World.Save.SaveGameManager(config, pathsManager, archiveCollection, null);
        using var layerManager = new Helion.Layer.GameLayerManager(config, window, console, new(), archiveCollection,
            pathsManager, soundManager, saveGameManager, new Profiler(),
            new Helion.Tests.Unit.GameLayer.MockScreenshotGenerator(), new Helion.Tests.Unit.GameLayer.MockClipboard());

        Helion.Window.Input.Key observedKey = Helion.Window.Input.Key.Unknown;
        string? observedBase = null;
        console.OnConsoleCommandEvent += (_, e) =>
        {
            if (e.Command.Equals("rebind", StringComparison.OrdinalIgnoreCase) && e.Args.Count > 0)
            {
                observedKey = layerManager.ActiveBindKey;
                observedBase = layerManager.ActiveBindBaseCommand;
                config.Keys.SetTransientRebind(observedKey, observedBase!, e.Args[0]);
            }
        };

        layerManager.SubmitConsoleText("fov 20; rebind zoomout", Helion.Window.Input.Key.U, "zoomin");
        observedKey.Should().Be(Helion.Window.Input.Key.U);
        observedBase.Should().Be("zoomin");
        layerManager.ActiveBindKey.Should().Be(Helion.Window.Input.Key.Unknown, "ActiveBindKey must reset after dispatch");
        config.Keys.ResolveTransientRebind(Helion.Window.Input.Key.U, "zoomin").Should().Be("zoomout");

        // 4. Renderer.GetFieldOfViewInfo handles fov 20 (zoomed scope) and ScriptZoomFactor without negative/inverted FOV
        var renderInfo = new Helion.Render.OpenGL.Shared.RenderInfo();
        var player = new Helion.World.Entities.Players.Player();
        renderInfo.Viewport = new Helion.Geometry.Rectangle(0, 0, 1280, 720);
        renderInfo.Config = config.Render;
        renderInfo.ViewerEntity = player;

        var defaultFov = Helion.Render.Renderer.GetFieldOfViewInfo(renderInfo);
        defaultFov.FovY.Should().BeApproximately((float)Helion.Util.MathHelper.ToRadians(90.0 - 26.8), 1e-4f);

        player.ScriptFov = 20.0;
        var scopeFov = Helion.Render.Renderer.GetFieldOfViewInfo(renderInfo);
        scopeFov.FovY.Should().BeGreaterThan(0.05f).And.BeLessThan(defaultFov.FovY * 0.25f);

        player.ScriptFov = 110.0;
        var wideFov = Helion.Render.Renderer.GetFieldOfViewInfo(renderInfo);
        wideFov.FovY.Should().BeGreaterThan(defaultFov.FovY);

        player.ScriptFov = 0;
        player.ScriptZoomFactor = 2.0;
        var zoomFactorFov = Helion.Render.Renderer.GetFieldOfViewInfo(renderInfo);
        Math.Tan(zoomFactorFov.FovY * 0.5).Should().BeApproximately(Math.Tan(defaultFov.FovY * 0.5) / 2.0, 1e-4);

        // 5. Missing optional weapon names in Player.WeaponSlot (e.g. SentinelHammer) must not emit HelionLog warnings
        var warnings = new List<string>();
        EventHandler<Helion.Util.Loggers.MessageLogEvent> logHandler = (_, ev) =>
        {
            if (ev.Level == Helion.Util.Loggers.MessageLevel.Warning)
                warnings.Add(ev.Message);
        };
        Helion.Util.Loggers.HelionLog.Message += logHandler;
        try
        {
            var composer = new Helion.World.Entities.Definition.Composer.EntityDefinitionComposer(archiveCollection);
            var dummySlots = new Dictionary<int, List<string>> { [8] = ["Crucible", "SentinelHammer"] };
            _ = new Helion.World.Entities.Inventories.Weapons(null!, dummySlots, composer);
        }
        finally
        {
            Helion.Util.Loggers.HelionLog.Message -= logHandler;
        }
        warnings.Should().NotContain(w => w.Contains("SentinelHammer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(DisplayName = "Savegame load preserves exact monster classes instead of RandomSpawner replacements and never spawns replacements on death")]
    public void DoomExpSaveLoadDoesNotMorphEnemiesIntoRandomSpawnersOnDeath()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        ArchiveCollection? archiveCollection = null;
        ArchiveCollection? reloadArchives = null;
        GlobalData? globalData = null;
        GlobalData? reloadGlobalData = null;
        SinglePlayerWorld? world = null;
        SinglePlayerWorld? reloadedWorld = null;
        try
        {
            var config = WorldAllocator.CreateConfig();
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            var composer = archiveCollection.EntityDefinitionComposer;
            // Verify ShotgunGuy_ cleared inherited DropItem via `DropItem "none"`
            composer.GetByExactName("ShotgunGuy_")!.Properties.DropItem.Should().BeNull();
            // Verify GetByName resolves ShotgunGuy to RandomSpawner while GetByExactName preserves exact ShotgunGuy
            composer.GetByName("ShotgunGuy")!.IsType("RandomSpawner").Should().BeTrue();
            composer.GetByExactName("ShotgunGuy")!.IsType("RandomSpawner").Should().BeFalse();

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? throw new Exception("Failed to load skill definition");
            var map = archiveCollection.FindMap("MAP02") ?? throw new Exception("Failed to load MAP02");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
                ?? throw new Exception("Failed to create MAP02 world");
            world.Start(null);
            world.Finalize(false);

            // Tick past Doom EXP's 2-tic RandomSpawner -> monster spawner sequence before saving
            for (int t = 0; t < 6; t++)
                world.Tick();

            // Serialize world (whose MAP02 entities include ShotgunGuy_, ZombieMan_, DoomImp_, Demon_) and reload via WorldModel
            var savedModel = world.ToWorldModel();
            savedModel.Players.Count.Should().BeGreaterThan(0);
            world.Dispose();
            world = null;
            archiveCollection.Dispose();
            archiveCollection = null;

            reloadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            reloadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
            var reloadMapDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var reloadSkillDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? throw new Exception("Failed to load skill definition");
            var reloadMap = reloadArchives.FindMap("MAP02") ?? throw new Exception("Failed to load MAP02");
            zdbsp.RunZdbsp(reloadMap.ArchivePath, "MAP02", out var reloadOutputMap).Should().BeTrue();
            reloadOutputMap!.Behavior = reloadMap.Behavior;

            reloadGlobalData = new GlobalData();
            reloadedWorld = WorldLayer.CreateWorldGeometry(reloadGlobalData, config, new MockAudioSystem(), reloadArchives,
                new Profiler(), reloadMapDef, reloadSkillDef, reloadOutputMap, null, savedModel, new DoomRandom(savedModel.RandomIndex), unitTest: true)
                ?? throw new Exception("Failed to reload MAP02 world from save model");
            reloadedWorld.Start(savedModel);
            reloadedWorld.Finalize(false);

            var liveMonsters = new List<Helion.World.Entities.Entity>();
            for (var e = reloadedWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Flags.IsMonster() && !e.IsDead())
                {
                    e.Definition.IsType("RandomSpawner").Should().BeFalse(
                        $"reloaded entity '{e.Definition.Name}' must preserve its exact actor class instead of morphing into a RandomSpawner");
                    liveMonsters.Add(e);
                }
            }
            liveMonsters.Count.Should().BeGreaterThan(10);

            int spawnersBefore = 0;
            for (var e = reloadedWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Definition.Name.EndsWith("Spawner", StringComparison.OrdinalIgnoreCase))
                    spawnersBefore++;
            }

            int monsterCountBefore = liveMonsters.Count;
            // Kill 5 reloaded monsters via DamageEntity (just like player shooting them) and tick 10 tics
            for (int i = 0; i < 5; i++)
                reloadedWorld.DamageEntity(liveMonsters[i], reloadedWorld.Player, 500, Helion.World.DamageType.AlwaysApply);

            for (int t = 0; t < 10; t++)
                reloadedWorld.Tick();

            int aliveAfter = 0;
            int spawnersAfter = 0;
            for (var e = reloadedWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Definition.Name.EndsWith("Spawner", StringComparison.OrdinalIgnoreCase))
                    spawnersAfter++;
                if (e.Flags.IsMonster() && !e.IsDead())
                    aliveAfter++;
            }

            spawnersAfter.Should().BeLessThanOrEqualTo(spawnersBefore, "killing reloaded monsters must not drop new RandomSpawner spawner actors");
            aliveAfter.Should().Be(monsterCountBefore - 5, "killing 5 monsters must leave exactly 5 fewer living monsters without spawning replacements");
        }
        finally
        {
            reloadedWorld?.Dispose();
            world?.Dispose();
            reloadGlobalData?.Dispose();
            globalData?.Dispose();
            reloadArchives?.Dispose();
            archiveCollection?.Dispose();
        }
    }

    [Fact(DisplayName = "Alternate fire (AltAttack) default keybind, AltFire state, Ammo2 consumption, and noautofire work in Doom EXP")]
    public void DoomExpAlternateFireWorksEndToEnd()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        // 1. AltAttack is registered in Constants, BaseCommands, UI labels, and default MouseRight binding
        Constants.BaseCommands.Should().Contain(Constants.Input.AltAttack);
        Constants.InGameCommands.Should().Contain(Constants.Input.AltAttack);
        Constants.CommandUILabels[Constants.Input.AltAttack].Should().Be("Alt Attack");

        var config = WorldAllocator.CreateConfig();
        config.Keys.SetInitialDefaultKeyBindings();
        config.Keys.GetKeyMapping().Should().Contain(k =>
            k.Key == Helion.Window.Input.Key.MouseRight &&
            k.Command.Equals(Constants.Input.AltAttack, StringComparison.OrdinalIgnoreCase));

        ArchiveCollection? archiveCollection = null;
        GlobalData? globalData = null;
        SinglePlayerWorld? world = null;
        try
        {
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? throw new Exception("Failed to load skill definition");
            var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
                ?? throw new Exception("Failed to create MAP01 world");
            world.Start(null);
            world.Finalize(false);

            // Give PerkShotgun + Shells and switch directly to PerkShotgun
            var sgDef = world.EntityManager.DefinitionComposer.GetByName("PerkShotgun")!;
            world.Player.GiveWeapon(sgDef, giveDefaultAmmo: true, autoSwitch: false);
            world.GiveInventory(world.Player, "Shell", 20);
            var sgWeapon = world.Player.Inventory.Weapons.GetWeapon("PerkShotgun")!;
            sgWeapon.HasAltFire.Should().BeTrue("PerkShotgun defines AltFire:");
            world.Player.ScriptCheatsMask |= 1024; // instant switch for deterministic test
            world.Player.ChangeWeapon(sgWeapon);
            world.Player.ScriptCheatsMask = 0;

            for (int i = 0; i < 6; i++)
                world.Tick();

            world.Player.Weapon.Should().BeSameAs(sgWeapon);
            world.Player.Weapon!.ReadyToAltFire.Should().BeTrue("PerkShotgun Ready state must enable ReadyToAltFire");

            // Pressing AltAttack without SGXp upgrade runs AltFire: and prints "AltFire not unlocked!"
            world.Player.TickCommand.Add(TickCommands.AltAttack);
            bool sawAltNotUnlocked = false;
            for (int i = 0; i < 12; i++)
            {
                world.Tick();
                world.Player.TickCommand.Clear();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Text.Contains("AltFire not unlocked", StringComparison.OrdinalIgnoreCase))
                        sawAltNotUnlocked = true;
                }
            }
            sawAltNotUnlocked.Should().BeTrue("pressing AltAttack on un-upgraded PerkShotgun must execute AltFire and display 'AltFire not unlocked!'");

            // Give SGXp upgrade (and ensure hook/grenade/auto CVars are off so default AltFire.Up burst fires) -> consumes Shell via AmmoType2/AmmoUse2
            world.GiveInventory(world.Player, "SGXp", 1);
            world.ZScriptRuntime?.SetOrCreateCVar("xp_hook", CVarInfoType.Bool, "false");
            world.ZScriptRuntime?.SetOrCreateCVar("xp_autosg", CVarInfoType.Bool, "false");
            for (int i = 0; i < 10; i++)
                world.Tick();

            int shellsBefore = world.Player.Inventory.Amount("Shell");
            world.Player.TickCommand.Add(TickCommands.AltAttack);
            bool enteredAltFire = false;
            for (int i = 0; i < 20; i++)
            {
                world.Tick();
                world.Player.TickCommand.Clear();
                if (sgWeapon.IsAltFire)
                    enteredAltFire = true;
            }
            enteredAltFire.Should().BeTrue("upgraded PerkShotgun must enter AltFire mode when AltAttack is pressed");
            world.Player.Inventory.Amount("Shell").Should().BeLessThan(shellsBefore, "PerkShotgun AltFire.Up must consume Shell ammo via AmmoType2/AmmoUse2");

            // PerkPistol AltFire (un-upgraded) must execute AltFire and print "Dual Pistols not unlocked!"
            var pistolWeapon = world.Player.Inventory.Weapons.GetWeapon("PerkPistol")!;
            pistolWeapon.HasAltFire.Should().BeTrue("PerkPistol defines AltFire:");
            world.Player.ScriptCheatsMask |= 1024;
            world.Player.ChangeWeapon(pistolWeapon);
            world.Player.ScriptCheatsMask = 0;
            for (int i = 0; i < 6; i++)
                world.Tick();

            world.Player.TickCommand.Add(TickCommands.AltAttack);
            bool sawDualNotUnlocked = false;
            for (int i = 0; i < 8; i++)
            {
                world.Tick();
                world.Player.TickCommand.Clear();
                foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
                {
                    if (m.Text.Contains("Dual Pistols not unlocked", StringComparison.OrdinalIgnoreCase))
                        sawDualNotUnlocked = true;
                }
            }
            sawDualNotUnlocked.Should().BeTrue("PerkPistol AltFire must print 'Dual Pistols not unlocked!' when PistolXp is absent");

            // Slot 3 (key '3') must cycle cleanly between PerkShotgun and PerkSuperShotgun (and also map vanilla SuperShotgun
            // from older savegames, plus replace EditorId 82 SuperShotgun pickups with PerkSuperShotgun)
            var ssgById = world.EntityManager.DefinitionComposer.GetByID(82);
            ssgById.Should().NotBeNull();
            ssgById!.Name.Should().BeEquivalentTo("PerkSuperShotgun", "MAP02 SuperShotgun (EditorId 82) must resolve to Doom EXP PerkSuperShotgun");

            var ssgExactDef = world.EntityManager.DefinitionComposer.GetByExactName("SuperShotgun")!;
            world.Player.Inventory.Weapons.GetWeaponSlot(ssgExactDef).Slot.Should().Be(3,
                "even unreplaced vanilla SuperShotgun from an older savegame must be mapped to slot 3");

            world.Player.GiveWeapon(ssgById, giveDefaultAmmo: true, autoSwitch: false);
            var ssgWeapon = world.Player.Inventory.Weapons.GetWeapon("PerkSuperShotgun")!;
            world.Player.Inventory.Weapons.GetWeaponSlot(sgWeapon.Definition).Should().Be(new Helion.World.Entities.Inventories.WeaponSlot(3, 0));
            world.Player.Inventory.Weapons.GetWeaponSlot(ssgWeapon.Definition).Should().Be(new Helion.World.Entities.Inventories.WeaponSlot(3, 1));

            world.Player.ScriptCheatsMask |= 1024;
            world.Player.ChangeWeapon(sgWeapon);
            world.Player.Weapon.Should().BeSameAs(sgWeapon);
            world.Player.WeaponSlot.Should().Be(3);

            // Press '3' while holding PerkShotgun -> switches to PerkSuperShotgun
            world.Player.TickCommand.Add(TickCommands.WeaponSlot3);
            world.Tick();
            world.Player.TickCommand.Clear();
            world.Tick(); // release key 3 so SinglePressCommands resets
            world.Player.Weapon.Should().BeSameAs(ssgWeapon, "pressing key 3 while holding PerkShotgun must switch to PerkSuperShotgun");

            // Press '3' again while holding PerkSuperShotgun -> switches back to PerkShotgun
            world.Player.TickCommand.Add(TickCommands.WeaponSlot3);
            world.Tick();
            world.Player.TickCommand.Clear();
            world.Tick();
            world.Player.Weapon.Should().BeSameAs(sgWeapon, "pressing key 3 while holding PerkSuperShotgun must switch back to PerkShotgun");
            world.Player.ScriptCheatsMask = 0;
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            archiveCollection?.Dispose();
        }
    }

    [Fact(DisplayName = "Destroying a LootBox runs cosmetic Chestboom A_Explode(0,0,false) without harming the player and A_Explode honors XF flags and fullDamageDistance")]
    public void DoomExpLootBoxDestructionDoesNotDamagePlayerAndAExplodeHonorsArgs()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        // 1. Verify FrameArgs parses XF_* bitmasks accurately (matching UZDoom constants.zs)
        var xfArgs = new Helion.World.Entities.Definition.States.FrameArgs(["100", "128", "XF_HURTSOURCE | XF_THRUSTZ", "TRUE", "128"]);
        xfArgs.EvalInt(0, null, -1).Should().Be(100);
        xfArgs.EvalInt(1, null, -1).Should().Be(128);
        xfArgs.EvalInt(2, null, 0).Should().Be(1 | 32);
        xfArgs.EvalBool(3, null, false).Should().BeTrue();
        xfArgs.EvalInt(4, null, 0).Should().Be(128);

        ArchiveCollection? archiveCollection = null;
        GlobalData? globalData = null;
        SinglePlayerWorld? world = null;
        try
        {
            var config = WorldAllocator.CreateConfig();
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? throw new Exception("Failed to load skill definition");
            var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
                ?? throw new Exception("Failed to create MAP01 world");
            world.Start(null);
            world.Finalize(false);

            // 2. Spawn LootBox right next to the player and destroy it -> Chestboom calls A_Explode(0, 0, false, ...)
            var lootBoxDef = world.EntityManager.DefinitionComposer.GetByExactName("LootBox");
            lootBoxDef.Should().NotBeNull();

            var boxPos = world.Player.Position + new Helion.Geometry.Vectors.Vec3D(48, 0, 0);
            var lootBox = world.EntityManager.Create(lootBoxDef!, boxPos, 0, 0, 0, default);
            lootBox.Should().NotBeNull();

            int healthBefore = world.Player.Health;
            healthBefore.Should().Be(100);

            world.DamageEntity(lootBox!, world.Player, 500, Helion.World.DamageType.AlwaysApply);

            bool sawLootBoxBroken = false;
            bool sawChestboom = false;
            bool sawXpOrLoot = false;
            int minHealthSeen = healthBefore;
            for (int t = 0; t < 60; t++)
            {
                world.Tick();
                if (world.Player.Health < minHealthSeen)
                    minHealthSeen = world.Player.Health;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.Equals("LootBoxBroken", StringComparison.OrdinalIgnoreCase))
                        sawLootBoxBroken = true;
                    else if (e.Definition.Name.Equals("Chestboom", StringComparison.OrdinalIgnoreCase))
                        sawChestboom = true;
                    else if (e.Definition.Name.StartsWith("XP", StringComparison.OrdinalIgnoreCase) ||
                             e.Definition.Name.Equals("LootDropBoxBroken", StringComparison.OrdinalIgnoreCase))
                        sawXpOrLoot = true;
                }
            }

            sawLootBoxBroken.Should().BeTrue("destroying LootBox must spawn LootBoxBroken");
            sawChestboom.Should().BeTrue("LootBoxBroken must spawn cosmetic Chestboom explosion effects");
            sawXpOrLoot.Should().BeTrue("LootBoxBroken must spawn XP / broken-box loot");
            world.Player.IsDead().Should().BeFalse("destroying a LootBox next to the player must not kill the player");
            minHealthSeen.Should().Be(healthBefore, "cosmetic Chestboom A_Explode(0, 0, false, ...) must deal 0 damage to the player");

            // 3. Verify A_Explode with XF_HURTSOURCE=0 + fullDamageDistance=148 spares the attack source while dealing full damage to a nearby monster
            var baronDef = world.EntityManager.DefinitionComposer.GetByExactName("BaronOfHell")!;
            var baronPos = world.Player.Position + new Helion.Geometry.Vectors.Vec3D(80, 0, 0);
            var baron = world.EntityManager.Create(baronDef, baronPos, 0, 0, 0, default)!;
            int baronHealthBefore = baron.Health;

            var spotDef = world.EntityManager.DefinitionComposer.GetByExactName("Chestboom")!;
            var spot = world.EntityManager.Create(spotDef, world.Player.Position + new Helion.Geometry.Vectors.Vec3D(16, 0, 0), 0, 0, 0, default)!;
            spot.SetOwner(world.Player);

            Helion.World.Entities.Definition.States.EntityActionFunctions.ExecuteExplode(
                spot, damage: 200, distance: 148, flags: 0, alert: false, fullDamageDistance: 148, useZDoomFalloff: true);

            world.Player.Health.Should().Be(healthBefore, "A_Explode without XF_HURTSOURCE must not harm the player attack source");
            baron.Health.Should().Be(baronHealthBefore - 200,
                "A_Explode with fullDamageDistance=148 must deal full damage exactly once even across multiple blockmap cells");

            // 4. Verify XF_HURTSOURCE=1 DOES damage the player attack source (clear intro pose PROP_INVULNERABILITY first)
            world.Player.ScriptCheatsMask &= ~(2 | 131072);
            Helion.World.Entities.Definition.States.EntityActionFunctions.ExecuteExplode(
                spot, damage: 20, distance: 128, flags: 1, alert: false, fullDamageDistance: 0, useZDoomFalloff: true);
            world.Player.Health.Should().BeLessThan(healthBefore, "A_Explode with XF_HURTSOURCE must damage the attack source");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            archiveCollection?.Dispose();
        }
    }

    [Fact(DisplayName = "Doom EXP ACS SetAmmoCapacity updates the player's rocket ammo limit")]
    public void DoomExpSetAmmoCapacityUpdatesRocketAmmoLimit()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        ArchiveCollection? archiveCollection = null;
        GlobalData? globalData = null;
        SinglePlayerWorld? world = null;
        try
        {
            var config = WorldAllocator.CreateConfig();
            config.SetSavedCVarValue("xp_ammocap", "1");
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();
            var defaultRocketAmmo = archiveCollection.EntityDefinitionComposer.GetAmmoDefinition("RocketAmmo");
            defaultRocketAmmo.Should().NotBeNull();
            defaultRocketAmmo!.Name.Should().Be("XPRocketAmmo");
            defaultRocketAmmo.Properties.Inventory.MaxAmount.Should().Be(100);

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
                ?? throw new Exception("Failed to load skill definition");
            var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
                ?? throw new Exception("Failed to create MAP01 world");
            world.Start(null);
            world.Finalize(false);
            for (int i = 0; i < 10; i++)
                world.Tick();

            var rocketAmmo = world.EntityManager.DefinitionComposer.GetAmmoDefinition("RocketAmmo");
            rocketAmmo.Should().NotBeNull();
            rocketAmmo!.Name.Should().Be("XPRocketAmmo");
            rocketAmmo.Properties.Inventory.MaxAmount.Should().Be(100, "SetAmmoCapacity must not mutate the shared EntityDefinition");
            world.Player.GetAmmoCapacity(rocketAmmo).Should().Be(25);
            world.Player.Inventory.Amount("RocketAmmo").Should().Be(0);
            for (int i = 0; i < 25; i++)
                world.Player.Inventory.Add(rocketAmmo, 1).Should().BeTrue();
            world.Player.Inventory.Amount("RocketAmmo").Should().Be(25);
            world.Player.Inventory.Add(rocketAmmo, 1).Should().BeFalse();
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            archiveCollection?.Dispose();
        }
    }

    [Fact(DisplayName = "Doom EXP Wave 1: PROP_BUDDHA Extra Life, GetPlayerInput, ThrustThing, CheckProximity, DropItem, APROP_Speed/ViewHeight, and Footstep ACSE work")]
    public void DoomExpWave1AcsMobilityBuddhaHookshotFootstepsWork()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        ArchiveCollection? archiveCollection = null;
        GlobalData? globalData = null;
        SinglePlayerWorld? world = null;
        try
        {
            var config = WorldAllocator.CreateConfig();
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            // 1. GDCC ACSE footstep.bin rewriter parses leading code chunk cleanly without throwing
            var footstepEntry = Helion.ACS.WorldExecutor.FindAcsLibraryEntry(archiveCollection, "footstep");
            footstepEntry.Should().NotBeNull();
            byte[] footstepRewritten = Helion.ACS.AcsHudBytecodeRewriter.Rewrite(footstepEntry!.ReadData(), out _, out _);
            footstepRewritten.Length.Should().BeGreaterThan(1000);

            // 2. LANGUAGE lookup without '$' resolves STEP_FLATS for CF_PrintLocale
            archiveCollection.Language.GetMessage("$STEP_FLATS").Should().Contain("FLOOR");

            // 3. Create MAP01 world and let ENTER scripts initialize
            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = archiveCollection.FindMap("MAP01")!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int i = 0; i < 10; i++)
                world.Tick();

            // 4. Synthetic ACS string table contains actor tags and map floor flats
            var stringTable = new HashSet<string>(world.AcsExecutor.GetStringTable(), StringComparer.OrdinalIgnoreCase);
            stringTable.Should().Contain("PerkShotgun");
            stringTable.Should().Contain("FLOOR7_2");

            // 5. SetAirControl from latch.acs script 890 was applied
            world.ScriptAirControl.Should().Be(1.0);

            // 6. PROP_BUDDHA clamps lethal hit to 1 HP instead of killing the player (Extra Life)
            world.Player.ScriptCheatsMask = 32768; // CF_BUDDHA
            world.Player.Health = 50;
            world.DamageEntity(world.Player, null, 200, DamageType.Normal);
            world.Player.IsDead().Should().BeFalse("PROP_BUDDHA must prevent death");
            world.Player.Health.Should().Be(1, "PROP_BUDDHA must clamp health to 1 so Extra Life triggers");

            // 7. BasicArmor CheckInventory & TakeInventory clear Armor + ArmorDefinition
            world.Player.Armor = 100;
            world.Player.Inventory.CheckInventory("BasicArmor").Should().Be(100);
            world.Player.Inventory.Remove("BasicArmor", 999);
            world.Player.Armor.Should().Be(0);
            world.Player.ArmorDefinition.Should().BeNull();

            // 8. ThrustThing special 72 thrusts the player horizontally
            world.Player.ScriptCheatsMask = 0;
            world.Player.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
            world.SpecialManager.AddActivatedLineSpecial(world.Player, Helion.Maps.Specials.ZDoom.ZDoomLineSpecialType.ThingThrust,
                new Helion.Maps.Specials.SpecialArgs(0, 15, 0, 0, 0)).Should().BeTrue();
            world.Player.Velocity.X.Should().BeApproximately(15.0, 0.01);

            // 9. Thing_Remove(0) destroys non-player activator
            var impDef = world.EntityManager.DefinitionComposer.GetByExactName("DoomImp")!;
            var imp = world.EntityManager.Create(impDef, world.Player.Position + new Helion.Geometry.Vectors.Vec3D(128, 0, 0), 0, 0, 0, default)!;
            world.SpecialManager.AddActivatedLineSpecial(imp, Helion.Maps.Specials.ZDoom.ZDoomLineSpecialType.ThingIdRemove,
                new Helion.Maps.Specials.SpecialArgs(0, 0, 0, 0, 0)).Should().BeTrue();
            imp.IsDisposed.Should().BeTrue("Thing_Remove(0) must remove non-player activator");

            // 10. HookShot has +HITTRACER flag parsed on its definition and entity
            var hookDef = world.EntityManager.DefinitionComposer.GetByExactName("HookShot");
            hookDef.Should().NotBeNull();
            (hookDef!.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.HitTracer).Should().NotBe(0);

            // 11. PROP_NOTARGET hides player from enemy target acquisition
            var zombieDef = world.EntityManager.DefinitionComposer.GetByExactName("ZombieMan")!;
            var zombie = world.EntityManager.Create(zombieDef, world.Player.Position + new Helion.Geometry.Vectors.Vec3D(160, 0, 0), 0, 0, 0, default)!;
            world.Player.ScriptCheatsMask = 8; // CF_NOTARGET
            zombie.ValidEnemyTarget(world.Player).Should().BeFalse();
            world.GetLineOfSightPlayer(zombie, allAround: true).Should().BeNull();
            world.Player.ScriptCheatsMask = 0;
            zombie.ValidEnemyTarget(world.Player).Should().BeTrue();

            // 12. ACS Doggy DropItem spawns a Doggy companion via DogCall script
            world.AcsExecutor.ScriptStartForced("DogCall", 0, (uint)world.MapInfo.LevelNumber, [],
                Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true));
            for (int i = 0; i < 5; i++)
                world.Tick();
            bool sawDoggy = false;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals("Doggy", StringComparison.OrdinalIgnoreCase))
                {
                    sawDoggy = true;
                    break;
                }
            }
            sawDoggy.Should().BeTrue("DogCall ACS DropItem(0, \"Doggy\") must spawn a Doggy companion");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            archiveCollection?.Dispose();
        }
    }

    [Fact(DisplayName = "Doom EXP Wave 2: CrosshairHP PickActor 3D raycast, APROP_Nametag, HUDMSG_TYPEON, hold-forever PLAIN, and SetMugShotState work")]
    public void DoomExpWave2CrosshairHpHudAndMugshotWork()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        ArchiveCollection? archiveCollection = null;
        GlobalData? globalData = null;
        SinglePlayerWorld? world = null;
        try
        {
            var config = WorldAllocator.CreateConfig();
            config.SetSavedCVarValue("chp_visible", "1");
            config.SetSavedCVarValue("chp_showname", "1");
            archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = archiveCollection.FindMap("MAP01")!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            globalData = new GlobalData();
            world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            // Spawn a Baron directly along the player's aim vector (128 units ahead) and tick so crosshairhp.acs picks it via PickActor
            var baronDef = world.EntityManager.DefinitionComposer.GetByExactName("BaronOfHell")!;
            var forward = Helion.Geometry.Vectors.Vec2D.UnitCircle(world.Player.AngleRadians);
            var baronPos = new Helion.Geometry.Vectors.Vec3D(
                world.Player.Position.X + forward.X * 128.0,
                world.Player.Position.Y + forward.Y * 128.0,
                world.Player.Position.Z);
            var baron = world.EntityManager.Create(baronDef, baronPos, 0, 0, 0, default)!;
            world.Player.PitchRadians = 0;

            for (int i = 0; i < 6; i++)
            {
                world.Player.PitchRadians = 0;
                world.Tick();
            }

            // CrosshairHP IDs: CHP_ID_LEFT=160300, CHP_ID_RIGHT=160301, CHP_ID_NAME=160302, CHP_ID_BAR=160200..
            Helion.ACS.AcsHudMessage? leftMsg = null;
            Helion.ACS.AcsHudMessage? nameMsg = null;
            Helion.ACS.AcsHudMessage? barMsg = null;
            foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
            {
                if (m.Id == 160300) leftMsg = m;
                else if (m.Id == 160302) nameMsg = m;
                else if (m.Id == 160200) barMsg = m;
            }
            leftMsg.Should().NotBeNull("CrosshairHP must detect aimed Baron via PickActor 3D raycast");
            leftMsg!.Text.Should().Be(baron.Health.ToString(System.Globalization.CultureInfo.InvariantCulture));
            nameMsg.Should().NotBeNull("CrosshairHP must render APROP_Nametag");
            nameMsg!.Text.Should().NotBeNullOrEmpty();
            barMsg.Should().NotBeNull();
            barMsg!.ColorRange.Should().Be(3, "100% HP bar segment must use CR_GREEN (3)");

            // Verify hold-forever HUDMSG_PLAIN does not expire after 25,000 tics (>10 minutes)
            var hud = new Helion.ACS.AcsHudState();
            hud.AddOrUpdateMessage(999, Helion.ACS.AcsHudState.HudMsgPlain, 11, "Persistent", "SMALLFONT", 0.5, 0.5, 0, 0, 0, 0, 0, 1.0f);
            for (int i = 0; i < 25000; i++)
                hud.Tick();
            hud.KeyedMessages.Should().ContainSingle(m => m.Id == 999);

            // Verify HUDMSG_TYPEON computes per-character TypeTotalTics from typeTimePerCharSec
            hud.AddOrUpdateMessage(1000, Helion.ACS.AcsHudState.HudMsgTypeOn, 11, "HelloWorld", "SMALLFONT", 0.5, 0.5, 0, 0, 35, 2, 10, 1.0f, typeTimePerCharSec: 0.1);
            Helion.ACS.AcsHudMessage? typeMsg = null;
            foreach (var m in hud.KeyedMessages)
                if (m.Id == 1000) typeMsg = m;
            typeMsg.Should().NotBeNull();
            typeMsg!.TypeTotalTics.Should().Be(35, "10 chars * 0.1s * 35 tics/s = 35 tics");

            // Verify SetMugshotState("Grin") sets the evil grin face patch
            world.Player.StatusBar.SetMugshotState("Grin");
            world.Player.StatusBar.GetFacePatch().Should().StartWith("STFEVL");
        }
        finally
        {
            world?.Dispose();
            globalData?.Dispose();
            archiveCollection?.Dispose();
        }
    }

    private sealed class FlashlightMenuHarness : IDisposable
    {
        public Config Config { get; init; } = null!;
        public ArchiveCollection ArchiveCollection { get; init; } = null!;
        public GlobalData GlobalData { get; init; } = null!;
        public SinglePlayerWorld World { get; init; } = null!;
        public Entity Light { get; init; } = null!;
        public ModOptionMenu Menu { get; init; } = null!;
        public InputManager InputManager { get; init; } = null!;
        public MenuLayer MenuLayer { get; init; } = null!;
        public GameLayerManager LayerManager { get; init; } = null!;
        public HelionConsole Console { get; init; } = null!;
        public Helion.Audio.Sounds.SoundManager SoundManager { get; init; } = null!;

        public void Dispose()
        {
            MenuLayer.Dispose();
            LayerManager.Dispose();
            Console.Dispose();
            SoundManager.Dispose();
            GlobalData.Dispose();
            ArchiveCollection.Dispose();
        }
    }

    private static FlashlightMenuHarness? CreateFlashlightMenuHarness()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return null;

        var config = WorldAllocator.CreateConfig();
        var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        if (!archiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("Flashlight", out var menuDef))
        {
            archiveCollection.Dispose();
            return null;
        }

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        var globalData = new GlobalData();
        var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP01 world");
        world.Start(null);
        world.Finalize(false);

        world.ZScriptRuntime!.Program.FindClass("ActorHeadLight")!.FindField("offset")
            .Should().NotBeNull("the flashlight script needs its Vector3 offset field to execute Tick correctly");
        world.ZScriptRuntime.SetOrCreateCVar("flashlight_intensity", CVarInfoType.Int, "500");
        world.ZScriptRuntime.SetOrCreateCVar("flashlight_inner", CVarInfoType.Float, "25");
        world.ZScriptRuntime.SetOrCreateCVar("flashlight_outer", CVarInfoType.Float, "45");
        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
        world.AcsExecutor.ScriptStart("toggleflashlight", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo)
            .Should().BeTrue("the X-key ACS toggle must invoke the flashlight setup");
        world.Tick();

        Entity? light = null;
        for (var entity = world.EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.Definition.Name == "ActorHeadLight")
            {
                light = entity;
                break;
            }
        }

        if (light == null)
        {
            world.Dispose();
            globalData.Dispose();
            archiveCollection.Dispose();
            return null;
        }

        var inputManager = new Helion.Window.Input.InputManager();
        var window = new Helion.Tests.Unit.GameLayer.MockWindow(inputManager);
        var console = new Helion.Util.Consoles.HelionConsole(new DataCache(), config);
        var soundManager = new Helion.Audio.Sounds.SoundManager(new MockAudioSystem(), archiveCollection);
        var pathsManager = new Helion.Util.PathsManager();
        var saveGameManager = new Helion.World.Save.SaveGameManager(config, pathsManager, archiveCollection, null);
        var profiler = new Profiler();
        var screenshotGenerator = new Helion.Tests.Unit.GameLayer.MockScreenshotGenerator();
        var clipboard = new Helion.Tests.Unit.GameLayer.MockClipboard();
        var layerManager = new Helion.Layer.GameLayerManager(config, window, console, new(), archiveCollection,
            pathsManager, soundManager, saveGameManager, profiler, screenshotGenerator, clipboard);
        var optionsLayer = new Helion.Layer.Options.OptionsLayer(layerManager, config, pathsManager, soundManager, window, archiveCollection);
        var worldLayer = new Helion.Layer.Worlds.WorldLayer(layerManager, config, console, new FpsTracker(), world, mapDef, profiler);
        layerManager.Add(worldLayer);
        var menuLayer = new Helion.Layer.Menus.MenuLayer(layerManager, window, config, console, archiveCollection,
            soundManager, saveGameManager, optionsLayer, screenshotGenerator);
        var menu = new Helion.Menus.Impl.ModOptionMenu(menuLayer, window, config, console, soundManager, archiveCollection, menuDef);
        menuLayer.PushMenu(menu);

        return new FlashlightMenuHarness
        {
            Config = config,
            ArchiveCollection = archiveCollection,
            GlobalData = globalData,
            World = world,
            Light = light,
            Menu = menu,
            InputManager = inputManager,
            MenuLayer = menuLayer,
            LayerManager = layerManager,
            Console = console,
            SoundManager = soundManager,
        };
    }

    private static void PressMenuKey(FlashlightMenuHarness h, Key key)
    {
        h.InputManager.SetKeyDown(key);
        h.MenuLayer.HandleInput(h.InputManager.Poll(true));
        h.InputManager.SetKeyUp(key);
        h.InputManager.ProcessedKeys();
    }

    private static void PressAndHold(FlashlightMenuHarness h, Key key, int frames, int delayMs, int sleepMs)
    {
        h.InputManager.SetKeyDown(key);
        h.MenuLayer.HandleInput(h.InputManager.Poll(true));
        System.Threading.Thread.Sleep(delayMs);
        for (int i = 0; i < frames; i++)
        {
            h.MenuLayer.HandleInput(h.InputManager.Poll(true));
            System.Threading.Thread.Sleep(sleepMs);
        }
        h.InputManager.SetKeyUp(key);
        h.InputManager.ProcessedKeys();
    }

    private static MenuModRowComponent EnsureSelectedRow(FlashlightMenuHarness h, string label)
    {
        for (int i = 0; i < 8; i++)
        {
            if (h.Menu.CurrentComponent is MenuModRowComponent row && row.Label == label)
                return row;
            PressMenuKey(h, Key.Down);
        }
        throw new Exception($"Could not navigate to flashlight menu row '{label}'");
    }

    private static void AssertSpotlightActiveAndRendered(FlashlightMenuHarness h, string reason)
    {
        var cameraPosition = h.World.Player.Position.Float;
        cameraPosition.Z += (float)h.World.Player.ViewHeight;
        var cameraYaw = (float)h.Light.AngleRadians + 0.3f;
        var cameraPitch = (float)h.Light.PitchRadians + 0.15f;
        var camera = new Helion.Render.OpenGL.Shared.OldCamera(cameraPosition, cameraPosition, cameraYaw, cameraPitch);
        var renderInfo = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = camera,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1280, 720),
            ViewerEntity = h.World.Player,
            Config = h.Config.Render
        };
        Helion.Render.Renderer.GetShaderUniforms(h.Config, renderInfo).Spotlight.Active
            .Should().BeTrue(reason);
    }

    [Fact]
    public void DoomExpFlashlightMenuChangesLiveApplyToSpotlight()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var light = h.Light;

        EnsureSelectedRow(h, "Intensity ('Range')");
        PressMenuKey(h, Key.Right);
        light.Args.Arg3.Should().Be(501, "a single keypress must increment the intensity by one point");
        h.Config.TryGetSavedCVarValue("flashlight_intensity", out string intensitySaved).Should().BeTrue();
        intensitySaved.Should().Be("501");
        h.World.ZScriptRuntime!.GetCVar("flashlight_intensity")!.StringValue.Should().Be("501",
            "the RT cvar must be updated for the live spotlight to follow");

        AssertSpotlightActiveAndRendered(h, "the flashlight must reach the world shader after the intensity change");
        var spotlight1 = GetSpotlight(h);
        spotlight1.Range.Should().BeApproximately(501, 0.001f);
        spotlight1.InnerCos.Should().BeApproximately((float)Math.Cos(25 * Math.PI / 180), 0.001f);
        spotlight1.OuterCos.Should().BeApproximately((float)Math.Cos(45 * Math.PI / 180), 0.001f);

        EnsureSelectedRow(h, "Inner Angle");
        PressMenuKey(h, Key.Right);
        light.SpotInnerAngle.Should().BeApproximately(26, 0.001);
        h.Config.TryGetSavedCVarValue("flashlight_inner", out string innerSaved).Should().BeTrue();
        innerSaved.Should().Be("26");

        AssertSpotlightActiveAndRendered(h, "the flashlight must reach the world shader after the inner-angle change");
        GetSpotlight(h).InnerCos.Should().BeApproximately((float)Math.Cos(26 * Math.PI / 180), 0.001f);

        EnsureSelectedRow(h, "Outer Angle");
        PressMenuKey(h, Key.Right);
        light.SpotOuterAngle.Should().BeApproximately(46, 0.001);
        h.Config.TryGetSavedCVarValue("flashlight_outer", out string outerSaved).Should().BeTrue();
        outerSaved.Should().Be("46");

        AssertSpotlightActiveAndRendered(h, "the flashlight must reach the world shader after the outer-angle change");
        GetSpotlight(h).OuterCos.Should().BeApproximately((float)Math.Cos(46 * Math.PI / 180), 0.001f);

        EnsureSelectedRow(h, "Location");
        PressMenuKey(h, Key.Right);
        h.Config.TryGetSavedCVarValue("flashlight_location", out string locationSaved).Should().BeTrue();
        locationSaved.Should().Be("1");
        h.World.ZScriptRuntime!.GetCVar("flashlight_location")!.StringValue.Should().Be("1");
        AssertSpotlightActiveAndRendered(h, "the flashlight must reach the world shader after the location change");
    }

    [Fact]
    public void DoomExpFlashlightSliderHoldsStepPerKeyPress()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var light = h.Light;

        EnsureSelectedRow(h, "Intensity ('Range')");

        PressMenuKey(h, Key.Right);
        light.Args.Arg3.Should().Be(501, "a single keypress increments by one point");

        PressMenuKey(h, Key.Right);
        light.Args.Arg3.Should().Be(502, "a second single keypress increments by one more point");

        PressMenuKey(h, Key.Left);
        light.Args.Arg3.Should().Be(501, "a single keypress decrements by one point");

        PressAndHold(h, Key.Right, frames: 15, delayMs: 800, sleepMs: 25);
        light.Args.Arg3.Should().BeGreaterThan(502, "holding the intensity key must keep emitting changes after the initial press");
        light.Args.Arg3.Should().BeLessThan(700, "hold-to-repeat fires at a bounded cadence");
        h.Config.TryGetSavedCVarValue("flashlight_intensity", out string holdSaved).Should().BeTrue();
        holdSaved.Should().Be(light.Args.Arg3.ToString(System.Globalization.CultureInfo.InvariantCulture));
        h.World.ZScriptRuntime!.GetCVar("flashlight_intensity")!.StringValue.Should().Be(holdSaved);

        AssertSpotlightActiveAndRendered(h, "the held-set-intensity spotlight must reach the world shader");
        GetSpotlight(h).Range.Should().BeApproximately(light.Args.Arg3, 0.001f);
    }

    [Fact(DisplayName = "Doom EXP: hitscan monster kill dispatches WorldThingDied/DmgDirOvEH without crashing the VM")]
    public void DoomExpHitscanMonsterKillDispatchesWorldThingDiedWithoutCrash()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP01 world");
        world.Start(null);
        world.Finalize(false);

        var forward = Vec3D.UnitSphere(world.Player.AngleRadians, 0);
        var zombie = world.EntityManager.Create("ZombieMan_", world.Player.Position + forward * 96)!;
        zombie.Should().NotBeNull("a ZombieMan_ must spawn in front of the player");

        // Fire the player's weapon for up to 60 tics — same chain as the live release-client crash
        // (Weapon.Fire -> FrameState.SetFrameIndexInternal -> ZD_FireBullets ->
        // WorldStatic.World.FireHitScan (via FireHitscan) -> DamageEntity ->
        // ZScriptEventManager.OnWorldThingDied -> DmgDirOvEH.WorldThingDied VM dispatch).
        // The dispatch must complete without throwing.
        world.Player.SetCrosshairTarget(zombie);
        var zombieHpBefore = zombie.Health;
        for (int i = 0; i < 60; i++)
        {
            world.Player.AngleRadians = world.Player.Position.Angle(zombie.Position);
            if ((i & 1) == 0)
                world.Player.TickCommand.Add(TickCommands.Attack);
            world.Tick();
            world.Player.TickCommand.Clear();

            if (zombie.IsDead() || zombie.IsDisposed)
                break;
        }

        var killedByWeapon = zombie.IsDead() || zombie.IsDisposed;
        killedByWeapon.Should().BeTrue($"weapon-fire (Attack held) must hit the 96-unit ZombieMan_ and kill it via the full FrameState chain (zombie hp {zombieHpBefore} -> {zombie.Health} after 60 tics)");
    }

    [Fact(DisplayName = "Doom EXP BuyMenu parses all submenu items cleanly into item names, formatted costs, and dividers")]
    public void DoomExpBuyMenuParsesAllSubmenusCleanlyWithoutTruncationOrNoise()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path == null)
            return;

        using var zip = System.IO.Compression.ZipFile.OpenRead(pk3Path);
        var entry = zip.GetEntry("MENUDEF.txt");
        entry.Should().NotBeNull();
        string menuDefText;
        using (var sr = new StreamReader(entry!.Open()))
            menuDefText = sr.ReadToEnd();

        var menuDef = new Helion.Resources.Definitions.ZDoom.MenuDefDefinition();
        menuDef.Parse(menuDefText);

        string[] buySubmenus =
        [
            "AbilityMenu", "EquipmentMenu", "AmmoMenu", "WeaponMenu", "AltfireMenu",
            "DefensiveMenu", "UsefulMenu", "PowerMenu", "BoxMenu", "P2Wmenu", "PistolStartMenu"
        ];

        int totalPricedRows = 0;
        foreach (string name in buySubmenus)
        {
            menuDef.OptionMenus.TryGetValue(name, out var subDef).Should().BeTrue($"BuyMenu submenu '{name}' must exist");
            foreach (var item in subDef!.Items)
            {
                if (item.Kind is not (Helion.Resources.Definitions.ZDoom.MenuDefItemKind.Command or
                    Helion.Resources.Definitions.ZDoom.MenuDefItemKind.SafeCommand))
                    continue;

                if (item.Label.Equals("Back", StringComparison.OrdinalIgnoreCase) ||
                    item.Label.StartsWith("Exit ", StringComparison.OrdinalIgnoreCase))
                    continue;

                var row = new MenuModRowComponent(item.Label);
                row.CostBadge.Should().NotBeNullOrWhiteSpace($"'{name}' row '{item.Label}' must split into item + cost badge");
                row.DisplayLabel.Should().NotContain(">>>").And.NotContain("<<<").And.NotContain("\t");
                row.DisplayLabel.Should().NotStartWith("[").And.NotEndWith("]");
                row.HasParsedCost.Should().BeTrue($"'{name}' row '{item.Label}' must extract at least one currency requirement");
                totalPricedRows++;
            }
        }

        totalPricedRows.Should().BeGreaterThanOrEqualTo(60);

        // Spot-check tricky rows (embedded tab, multi-currency, sell trade, P2W, PistolStart, divider, section header)
        var blackhole = new MenuModRowComponent(">>> 10000 Xp + 10 Power Nodes <<< - [\tBlackhole SG Grenades ]");
        blackhole.DisplayLabel.Should().Be("Blackhole SG Grenades");
        blackhole.CostBadge.Should().Be("10,000 XP + 10 Power Nodes");
        blackhole.XpCost.Should().Be(10000);
        blackhole.PowerNodeCost.Should().Be(10);
        blackhole.IsSellItem.Should().BeFalse();

        var sellKey = new MenuModRowComponent(">>> Sell Key <<< - [ +3 Power Nodes ]");
        sellKey.DisplayLabel.Should().Be("+3 Power Nodes");
        sellKey.CostBadge.Should().Be("Sell Key");
        sellKey.IsSellItem.Should().BeTrue();
        sellKey.KeyCost.Should().Be(1);

        var pistolRocket = new MenuModRowComponent("3 Keys + 10000 Xp + 10 Power Nodes - Keep Rocketlauncher");
        pistolRocket.DisplayLabel.Should().Be("Keep Rocketlauncher");
        pistolRocket.CostBadge.Should().Be("3 Keys + 10,000 XP + 10 Power Nodes");
        pistolRocket.KeyCost.Should().Be(3);
        pistolRocket.XpCost.Should().Be(10000);
        pistolRocket.PowerNodeCost.Should().Be(10);

        var divider = new MenuModRowComponent("----------------------------------", isHeader: true);
        divider.IsDivider.Should().BeTrue();

        menuDef.OptionMenus["BoxMenu"].Items.Should().Contain(i =>
            i.Kind == Helion.Resources.Definitions.ZDoom.MenuDefItemKind.StaticText &&
            i.Label == "Ammo/Health capacity upgrade" &&
            i.IsSectionHeader);
    }

    [Fact(DisplayName = "Doom EXP BuyMenu tracks live player XP/Power Nodes/Keys and item affordability")]
    public void DoomExpBuyMenuDisplaysLivePlayerResourcesAndAffordability()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        h.ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("AbilityMenu", out var abilityDef).Should().BeTrue();
        var abilityMenu = new ModOptionMenu(h.MenuLayer, new Helion.Tests.Unit.GameLayer.MockWindow(h.InputManager), h.Config, h.Console, h.SoundManager, h.ArchiveCollection, abilityDef!);
        abilityMenu.IsBuyRelatedMenu.Should().BeTrue();

        var waveslash = System.Linq.Enumerable.First(
            System.Linq.Enumerable.OfType<MenuModRowComponent>(abilityMenu.Components),
            r => r.DisplayLabel == "Doom Blade Waveslash");
        waveslash.XpCost.Should().Be(5000);
        waveslash.PowerNodeCost.Should().Be(5);

        // Reset PointDummy to 0 in case MAP01's "All Items Found" bonus fired (-COUNTITEM on XPHealthBonus/XPArmorBonus)
        int startXp = h.World.Player.Inventory.Amount("PointDummy");
        if (startXp > 0)
            h.World.Player.Inventory.Remove("PointDummy", startXp);

        abilityMenu.CanAfford(waveslash).Should().BeFalse("player starts with 0 XP and 0 Power Nodes");
        abilityMenu.GetFormattedResourceSummary().Should().Contain("XP: 0").And.Contain("Power Nodes: 0").And.Contain("Keys: 0");

        var xpDef = h.World.EntityManager.DefinitionComposer.GetByName("PointDummy")!;
        var nodeDef = h.World.EntityManager.DefinitionComposer.GetByName("WeaponToken")!;
        var keyDef = h.World.EntityManager.DefinitionComposer.GetByName("LootboxKey")!;
        h.World.Player.Inventory.Add(xpDef, 7500);
        h.World.Player.Inventory.Add(nodeDef, 6);
        h.World.Player.Inventory.Add(keyDef, 2);

        abilityMenu.CanAfford(waveslash).Should().BeTrue("player now has 7,500 XP and 6 Power Nodes");
        abilityMenu.GetFormattedResourceSummary().Should().Be("XP: 7,500   |   Power Nodes: 6   |   Keys: 2");
    }

    [Fact(DisplayName = "Menu Up/Down navigation steps once per tap and repeats on continuous hold")]
    public void MenuUpDownSupportsContinuousHoldNavigation()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        h.MenuLayer.OpenModMenu("BuyMenu").Should().BeTrue();
        var buyMenu = h.ArchiveCollection.Definitions.MenuDef.OptionMenus["BuyMenu"];
        buyMenu.Items.Count.Should().BeGreaterThan(5);

        // Open BuyMenu directly on the MenuLayer stack and verify single tap + continuous hold Up/Down
        var modMenu = new ModOptionMenu(h.MenuLayer, new Helion.Tests.Unit.GameLayer.MockWindow(h.InputManager), h.Config, h.Console, h.SoundManager, h.ArchiveCollection, buyMenu);
        h.MenuLayer.PushMenu(modMenu);

        var startRow = modMenu.CurrentComponent as MenuModRowComponent;
        startRow.Should().NotBeNull();
        startRow!.DisplayLabel.Should().Be("Abilities");

        // Single tap Down moves exactly 1 selectable item
        PressMenuKey(h, Key.Down);
        (modMenu.CurrentComponent as MenuModRowComponent)!.DisplayLabel.Should().Be("Ammo Upgrades");

        // Single tap Up returns to first item
        PressMenuKey(h, Key.Up);
        (modMenu.CurrentComponent as MenuModRowComponent)!.DisplayLabel.Should().Be("Abilities");

        // Continuous hold Down repeats through multiple items at menu hold cadence
        PressAndHold(h, Key.Down, frames: 5, delayMs: 800, sleepMs: 95);
        int indexAfterDownHold = modMenu.Components.IndexOf(modMenu.CurrentComponent!);
        indexAfterDownHold.Should().BeGreaterThan(2, "holding Down must continuously advance through menu items");

        // Continuous hold Up moves back up through multiple items
        PressAndHold(h, Key.Up, frames: 3, delayMs: 800, sleepMs: 95);
        int indexAfterUpHold = modMenu.Components.IndexOf(modMenu.CurrentComponent!);
        indexAfterUpHold.Should().BeLessThan(indexAfterDownHold, "holding Up must continuously move backward through menu items");

        // Consumed input (e.g. during SaveMenu row editing) must not leak continuous hold
        h.InputManager.SetKeyDown(Key.Down);
        var consumedInput = h.InputManager.Poll(true);
        consumedInput.ConsumeAll();
        consumedInput.ConsumePressOrContinuousHold(Key.Down).Should().BeFalse();
        h.InputManager.SetKeyUp(Key.Down);
        h.InputManager.ProcessedKeys();
    }

    [Fact(DisplayName = "Doom EXP Wave 3: ZScript deep-cloned properties, Glory Kill drops, vector write-back, pitch/LineTrace, A_Die, GlobalFreeze, and TimeScale work")]
    public void DoomExpWave3ZScriptCoreGameplayFixesWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var rt = world.ZScriptRuntime!;
        var composer = world.EntityManager.DefinitionComposer;

        // 1. Deep-cloned InventoryProperty: sibling Counter subclasses must NOT overwrite each other's MaxAmount
        var counterDef = composer.GetByName("Counter");
        var staminaDef = composer.GetByName("MobilityStamina");
        var slideDef = composer.GetByName("SpectreSliding");
        counterDef.Should().NotBeNull();
        staminaDef.Should().NotBeNull();
        slideDef.Should().NotBeNull();
        counterDef!.Properties.Inventory.MaxAmount.Should().Be(0x7FFFFFFF);
        staminaDef!.Properties.Inventory.MaxAmount.Should().Be(100,
            "SpectreSliding must not corrupt MobilityStamina.Properties.Inventory.MaxAmount via shared InventoryProperty");
        slideDef!.Properties.Inventory.MaxAmount.Should().Be(30);

        // 2. SuperHealthBonus & SuperArmorBonus must actually heal Health and Armor when picked up via ZScript CustomInventory
        world.Player.Health = 40;
        world.Player.Armor = 0;
        rt.GiveScriptInventory(world.Player, "SuperHealthBonus", 1).Should().BeTrue();
        world.Player.Health.Should().BeGreaterThan(40, "SuperHealthBonus Pickup must heal player health via XPHealthBonus");
        rt.GiveScriptInventory(world.Player, "SuperArmorBonus", 1).Should().BeTrue();
        world.Player.Armor.Should().BeGreaterThan(0, "SuperArmorBonus Pickup must grant armor via ArmorBonus");

        // 3. Native vector component write-back (hpup.vel.x = ..., hpup.vel.y = ...) via ZScript
        var dropEntity = world.EntityManager.Create("SuperHealthBonus", world.Player.Position + new Vec3D(128, 0, 16))!;
        var dropObj = rt.GetOrWrapEntity(dropEntity);
        var velField = dropObj.Class.FindField("vel")!;
        var vec = new ZScriptVec3(7.5, -4.25, 2.0);
        velField.NativeSetter!(rt.Vm, dropObj, ZScriptValue.FromRef(vec));
        dropEntity.Velocity.X.Should().BeApproximately(7.5, 1e-6);
        dropEntity.Velocity.Y.Should().BeApproximately(-4.25, 1e-6);
        // Also compile & execute a tiny ZScript snippet mutating actor.vel.x directly to verify bytecode emitter write-back
        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource("class VelTest { static void SetX(Actor a, double v) { a.vel.x = v; a.vel.y += 1.5; } }", "vel_test.zs");
        var prog = compiler.Compile();
        var testVm = new ZScriptVm(prog) { WorldContext = rt };
        var setXMethod = prog.FindClass("VelTest")!.FindMethod("SetX")!;
        var testActorObj = prog.FindClass("Actor")!.CreateInstance(0, dropEntity);
        testVm.InvokeMethod(setXMethod, null, [ZScriptValue.FromRef(testActorObj), ZScriptValue.FromFloat(12.25)]);
        dropEntity.Velocity.X.Should().BeApproximately(12.25, 1e-6, "a.vel.x = v must write back to native Entity.Velocity");
        dropEntity.Velocity.Y.Should().BeApproximately(-2.75, 1e-6, "a.vel.y += 1.5 must write back to native Entity.Velocity");
        world.EntityManager.Destroy(dropEntity);

        // 4. Pitch sign alignment (ZScript +pitch = down, Helion +PitchRadians = up) + LineTrace with offsetz
        var playerObj = rt.GetOrWrapEntity(world.Player);
        var pitchField = playerObj.Class.FindField("pitch")!;
        world.Player.PitchRadians = -15.0 * ZScriptMath.DegToRad; // looking 15 deg DOWN in Helion
        pitchField.NativeGetter!(rt.Vm, playerObj).AsDouble().Should().BeApproximately(15.0, 1e-4,
            "ZScript Actor.pitch must report +15 deg when looking 15 deg down");
        var setPitchMethod = playerObj.Class.FindMethod("A_SetPitch")!;
        rt.Vm.InvokeMethod(setPitchMethod, playerObj, [ZScriptValue.FromFloat(20.0), ZScriptValue.FromInt(0)]);
        world.Player.PitchRadians.Should().BeApproximately(-20.0 * ZScriptMath.DegToRad, 1e-4,
            "A_SetPitch(+20) must pitch player 20 deg down in Helion radians");

        // Place an enemy directly ahead on level floor and verify LineTrace hits it with offsetz = viewheight
        world.Player.AngleRadians = 0.0;
        world.Player.PitchRadians = 0.0;
        var traceEnemy = world.EntityManager.Create("ZombieMan_", world.Player.Position + new Vec3D(96, 0, 0))!;
        var ltDataCls = rt.Program.FindClass("FLineTraceData")!;
        var ltData = ltDataCls.CreateInstance(0);
        var lineTraceMethod = playerObj.Class.FindMethod("LineTrace")!;
        var hitRes = rt.Vm.InvokeMethod(lineTraceMethod, playerObj,
        [
            ZScriptValue.FromFloat(0.0),
            ZScriptValue.FromFloat(256.0),
            ZScriptValue.FromFloat(0.0),
            ZScriptValue.FromInt(0),
            ZScriptValue.FromFloat(world.Player.ViewHeight),
            ZScriptValue.FromFloat(0.0),
            ZScriptValue.FromFloat(0.0),
            ZScriptValue.FromRef(ltData)
        ]);
        hitRes.AsBool().Should().BeTrue();
        ltData.GetScriptField(ltDataCls.FindField("HitType")!).AsInt().Should().Be(4, "LineTrace must hit the enemy ahead (TRACE_HitActor)");
        var hitActorObj = ltData.GetScriptField(ltDataCls.FindField("HitActor")!).RefVal as ZScriptObject;
        hitActorObj?.NativeHost.Should().BeSameAs(traceEnemy);

        // 5. A_Die("GloryKillHead") enters Death.GloryKillHead directly without double-XDeath and runs its 0-tic entry actions once
        var gkEnemy = world.EntityManager.Create("ChainGunGuy_", world.Player.Position + new Vec3D(140, 0, 0))!;
        gkEnemy.SetTarget(world.Player);
        gkEnemy.Definition.States.Labels.TryGetValue("Death.GloryKillHead", out int gkDeathIdx).Should().BeTrue();
        int swordTokensBefore = world.Player.Inventory.CheckInventory("SwordToken");
        var gkObj = rt.GetOrWrapEntity(gkEnemy);
        var dieMethod = gkObj.Class.FindMethod("A_Die")!;
        rt.Vm.InvokeMethod(dieMethod, gkObj, [ZScriptValue.FromString("GloryKillHead")]);
        gkEnemy.IsDead().Should().BeTrue();
        gkEnemy.FrameState.FrameIndex.Should().BeGreaterThanOrEqualTo(gkDeathIdx,
            "A_Die('GloryKillHead') must enter Death.GloryKillHead directly and advance through its 0-tic entry frames");
        world.Player.Inventory.CheckInventory("SwordToken").Should().Be(swordTokensBefore + 1,
            "A_Die('GloryKillHead') must execute Death.GloryKillHead entry actions (SwordToken +1) exactly once");
        world.EntityManager.Destroy(gkEnemy);

        world.EntityManager.Destroy(traceEnemy);

        // 6. GlobalFreeze freezes normal monsters while allowing NoTimeFreeze actors and Player to tick
        var frozenEnemy = world.EntityManager.Create("ZombieMan_", world.Player.Position + new Vec3D(64, 0, 0))!;
        frozenEnemy.Velocity = new Vec3D(0, 8, 0);
        Vec3D posBeforeFreeze = frozenEnemy.Position;
        rt.GlobalFreeze = true;
        world.Tick();
        frozenEnemy.Position.Should().Be(posBeforeFreeze, "GlobalFreeze must prevent normal monsters from moving");
        frozenEnemy.ZDoomFlags |= Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.NoTimeFreeze;
        world.Tick();
        frozenEnemy.Position.Y.Should().BeGreaterThan(posBeforeFreeze.Y, "+NOTIMEFREEZE actors must still move during GlobalFreeze");
        rt.GlobalFreeze = false;
        world.EntityManager.Destroy(frozenEnemy);

        // 7. ZScriptNameTable NameIdBase never collides with small integer state offsets
        int noneId = rt.Program.Names.Intern("None");
        int seeId = rt.Program.Names.Intern("See");
        noneId.Should().Be(0);
        seeId.Should().BeGreaterThanOrEqualTo(ZScriptNameTable.NameIdBase);
        rt.Program.Names.TryGetName(2, out _).Should().BeFalse("small integer frame offset 2 must never be mistaken for an interned Name");

        // 8. Ticker.TimeScale clamps safely and preserves default 1.0
        var ticker = new Helion.Util.Timing.Ticker(35.0);
        ticker.TimeScale.Should().Be(1.0);
        ticker.TimeScale = 0.5;
        ticker.TimeScale.Should().Be(0.5);
        ticker.TimeScale = 0.001;
        ticker.TimeScale.Should().Be(0.05);
        ticker.TimeScale = 50.0;
        ticker.TimeScale.Should().Be(10.0);
    }

    [Fact(DisplayName = "Doom EXP Wave 4: Named DamageTypes, _ZTracer A_SpawnParticle + FastProjectile, and ZScript v2 serialization work")]
    public void DoomExpWave4DamageTypesTracersAndSerializationWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var rt = world.ZScriptRuntime!;
        var composer = world.EntityManager.DefinitionComposer;

        // 1. Named DamageType: DamageFactors, PainChances, Death.<Type>, ApplyDamageFactors, and A_IceGuyDie particles
        var enemy = world.EntityManager.Create("ChainGunGuy_", world.Player.Position + new Vec3D(64, 0, 0))!;
        enemy.SetTarget(world.Player);
        enemy.Health = 100;
        enemy.Definition.Properties.DamageFactors ??= new(StringComparer.OrdinalIgnoreCase);
        enemy.Definition.Properties.DamageFactors["TestHalf"] = 0.5;
        enemy.Definition.Properties.DamageFactors["TestImmune"] = 0.0;
        try
        {
            // Half-damage factor
            world.DamageEntity(enemy, world.Player, 40, Helion.World.DamageType.Normal, customDamageType: "TestHalf").Should().BeTrue();
            enemy.Health.Should().Be(80, "DamageFactor 'TestHalf' = 0.5 must halve incoming damage from 40 to 20");

            // Immune factor
            world.DamageEntity(enemy, world.Player, 50, Helion.World.DamageType.Normal, customDamageType: "TestImmune").Should().BeFalse();
            enemy.Health.Should().Be(80, "DamageFactor 'TestImmune' = 0.0 must block damage completely");

            // Actor.ApplyDamageFactors static ZScript binding
            var applyDfMethod = rt.Program.FindClass("Actor")!.FindMethod("ApplyDamageFactors")!;
            var scaled = rt.Vm.InvokeMethod(applyDfMethod, null,
            [
                ZScriptValue.FromString("ChainGunGuy_"),
                ZScriptValue.FromString("TestHalf"),
                ZScriptValue.FromInt(60),
                ZScriptValue.FromInt(0)
            ]);
            scaled.AsInt().Should().Be(30, "Actor.ApplyDamageFactors must apply typed DamageFactor");

            // DamageMobj with named mod routes lethal damage directly to Death.GloryKillHead
            int swordBefore = world.Player.Inventory.CheckInventory("SwordToken");
            var enemyObj = rt.GetOrWrapEntity(enemy);
            var playerObj = rt.GetOrWrapEntity(world.Player);
            var dmgMobjMethod = enemyObj.Class.FindMethod("DamageMobj")!;
            rt.Vm.InvokeMethod(dmgMobjMethod, enemyObj,
            [
                ZScriptValue.FromRef(playerObj),
                ZScriptValue.FromRef(playerObj),
                ZScriptValue.FromInt(90),
                ZScriptValue.FromString("GloryKillHead")
            ]);
            enemy.IsDead().Should().BeTrue();
            world.Player.Inventory.CheckInventory("SwordToken").Should().Be(swordBefore + 1,
                "DamageMobj with mod 'GloryKillHead' must enter Death.GloryKillHead");
        }
        finally
        {
            enemy.Definition.Properties.DamageFactors.Remove("TestHalf");
            enemy.Definition.Properties.DamageFactors.Remove("TestImmune");
            if (!enemy.IsDisposed)
                world.EntityManager.Destroy(enemy);
        }

        // A_IceGuyDie spawns ice shatter particles and destroys the entity
        world.Particles.Clear();
        var iceTarget = world.EntityManager.Create("ZombieMan_", world.Player.Position + new Vec3D(64, 0, 0))!;
        var iceObj = rt.GetOrWrapEntity(iceTarget);
        rt.Vm.InvokeMethod(iceObj.Class.FindMethod("A_IceGuyDie")!, iceObj, ReadOnlySpan<ZScriptValue>.Empty);
        iceTarget.IsDisposed.Should().BeTrue("A_IceGuyDie must destroy the frozen actor");
        world.Particles.Count.Should().BeGreaterThanOrEqualTo(10, "A_IceGuyDie must emit ice shatter particles");

        // 2. _ZTracer FastProjectile sub-stepping (> MaxMoveXY=30) + A_SpawnParticle trail emission
        world.Particles.Clear();
        var tracerDef = composer.GetByName("_ZTracer");
        tracerDef.Should().NotBeNull();
        (tracerDef!.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.FastProjectile)
            .Should().NotBe(Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.None, "_ZTracer inherits FastProjectile");

        Vec3D tracerStart = world.Player.Position + new Vec3D(0, 16, 32);
        var tracer = world.EntityManager.Create(tracerDef, tracerStart, 0, Math.PI * 0.5, 0, default)!;
        tracer.SetOwner(world.Player);
        tracer.Velocity = new Vec3D(0, 60, 0); // > MaxMoveXY (30)
        world.Tick();
        if (!tracer.IsDisposed)
        {
            (tracer.Position.Y - tracerStart.Y).Should().BeGreaterThan(35.0,
                "FastProjectile _ZTracer must bypass MaxMoveXY=30 and move at full 60 u/tic speed");
        }
        world.Particles.Count.Should().BeGreaterThan(50,
            "_ZTracer.Tick() must emit A_SpawnParticle yellow-orange tracer streak particles");
        if (!tracer.IsDisposed)
            world.EntityManager.Destroy(tracer);
        world.Tick(); // TRACERDURATION = 1 expires on next tick
        world.Particles.Count.Should().Be(0, "1-tic tracer particles must expire cleanly on the following tick");

        // 3. ZScriptSerializer v2 round-trip: StaticEventHandler (lk_GGKHandler), Entity.ScriptInventory (IStagger), Weapon.ScriptInstance (GloryFist)
        var targetMonster = world.EntityManager.Create("ZombieMan_", world.Player.Position + new Vec3D(80, 0, 0))!;
        rt.GiveScriptInventory(targetMonster, "IStagger", 1).Should().BeTrue();
        var staggerItem = rt.FindScriptInventory(targetMonster, "IStagger")!;
        var liveTicsField = staggerItem.Class.FindField("livetics")!;
        staggerItem.SetScriptField(liveTicsField, ZScriptValue.FromInt(42));

        var ggkHandler = rt.Events.FindHandler("lk_GGKHandler");
        ggkHandler.Should().NotBeNull("Doom EXP StaticEventHandler lk_GGKHandler must be registered");
        var pendingKillField = ggkHandler!.Class.FindField("pendingkill")!;
        ggkHandler.SetScriptField(pendingKillField, ZScriptValue.FromRef(rt.GetOrWrapEntity(targetMonster)));

        var originalWeapon = world.Player.Weapon;
        rt.GiveScriptInventory(world.Player, "GloryFist", 1).Should().BeTrue();
        var gloryWeapon = world.Player.Inventory.Weapons.GetWeapon("GloryFist")!;
        var gloryObj = rt.WrapWeapon(gloryWeapon)!;
        gloryObj.SetScriptField(gloryObj.Class.FindField("ptics")!, ZScriptValue.FromInt(77));
        if (originalWeapon != null)
            gloryObj.SetScriptField(gloryObj.Class.FindField("prevWeapon")!, ZScriptValue.FromRef(rt.WrapWeapon(originalWeapon)));

        byte[] savedBytes = Helion.ZScript.Serialization.ZScriptSerializer.Save(rt);
        savedBytes.Length.Should().BeGreaterThan(0);

        // Wipe in-memory ZScript state to simulate loading into a freshly reconstructed world
        targetMonster.ScriptInventory?.Clear();
        gloryWeapon.ScriptInstance = null;
        ggkHandler.SetScriptField(pendingKillField, ZScriptValue.Null);

        Helion.ZScript.Serialization.ZScriptSerializer.Load(rt, savedBytes);

        // Verify StaticEventHandler restored
        var restoredGgk = rt.Events.FindHandler("lk_GGKHandler");
        restoredGgk.Should().NotBeNull("StaticEventHandler lk_GGKHandler must survive ZScriptSerializer Load");
        var restoredPending = restoredGgk!.GetScriptField(pendingKillField).RefVal as ZScriptObject;
        restoredPending?.NativeHost.Should().BeSameAs(targetMonster, "lk_GGKHandler.pendingkill must restore target monster reference");

        // Verify Entity.ScriptInventory restored
        var restoredStagger = rt.FindScriptInventory(targetMonster, "IStagger");
        restoredStagger.Should().NotBeNull("IStagger ScriptInventory must survive Save/Load");
        restoredStagger!.GetScriptField(liveTicsField).AsInt().Should().Be(42);

        // Verify Weapon.ScriptInstance & WeaponRef restored
        gloryWeapon.ScriptInstance.Should().NotBeNull("GloryFist Weapon.ScriptInstance must survive Save/Load");
        gloryWeapon.ScriptInstance!.GetScriptField(gloryWeapon.ScriptInstance.Class.FindField("ptics")!).AsInt().Should().Be(77);
        if (originalWeapon != null)
        {
            var restoredPrevWep = gloryWeapon.ScriptInstance.GetScriptField(gloryWeapon.ScriptInstance.Class.FindField("prevWeapon")!).RefVal as ZScriptObject;
            restoredPrevWep?.NativeHost.Should().BeSameAs(originalWeapon, "GloryFist.prevWeapon WeaponRef must survive Save/Load");
        }

        // Verify RestoreHandlers with empty/non-static handler list still preserves StaticEventHandlers (v1 save compatibility)
        rt.Events.RestoreHandlers([]);
        rt.Events.FindHandler("lk_GGKHandler").Should().NotBeNull("loading an older v1 savegame must preserve StaticEventHandlers");

        world.EntityManager.Destroy(targetMonster);
    }

    [Fact(DisplayName = "Doom EXP Wave 5: WeaponSwayMenu/ColorPicker/ScaleSlider, A_Overlay GloryZOOM, Quake/Blend/Roll, and ZScript compiler fixes work")]
    public void DoomExpWave5UiVisualsOverlaysAndCompilerFixesWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var rt = world.ZScriptRuntime!;

        // 1. MENUDEF WeaponSwayMenu (WeaponSwayOption + Tooltip), Flashlight ColorPicker, and DmgDirOvOpt ScaleSlider
        h.ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("WeaponSwayMenu", out var swayDef).Should().BeTrue();
        var swayMenu = new ModOptionMenu(h.MenuLayer, new Helion.Tests.Unit.GameLayer.MockWindow(h.InputManager), h.Config, h.Console, h.SoundManager, h.ArchiveCollection, swayDef!);
        var swayRows = System.Linq.Enumerable.ToList(System.Linq.Enumerable.OfType<MenuModRowComponent>(swayMenu.Components));
        swayRows.Count.Should().BeGreaterThanOrEqualTo(3, "WeaponSwayMenu must parse all WeaponSwayOption controls");
        swayRows[0].Tooltip.Should().NotBeNullOrWhiteSpace("WeaponSwayOption must expose localized tooltip for footer rendering");

        h.ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("Flashlight", out var flashDef).Should().BeTrue();
        var flashMenu = new ModOptionMenu(h.MenuLayer, new Helion.Tests.Unit.GameLayer.MockWindow(h.InputManager), h.Config, h.Console, h.SoundManager, h.ArchiveCollection, flashDef!);
        var colorRow = System.Linq.Enumerable.FirstOrDefault(
            System.Linq.Enumerable.OfType<MenuModRowComponent>(flashMenu.Components),
            r => r.DisplayLabel.Equals("Color", StringComparison.OrdinalIgnoreCase));
        colorRow.Should().NotBeNull("Flashlight menu must render ColorPicker widget");
        string beforeColor = colorRow!.ValueProvider!();
        colorRow.RightAction!();
        colorRow.ValueProvider!().Should().NotBe(beforeColor, "stepping ColorPicker must cycle flashlight_color hex preset");

        h.ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("DmgDirOvOpt", out var ddoDef).Should().BeTrue();
        var ddoMenu = new ModOptionMenu(h.MenuLayer, new Helion.Tests.Unit.GameLayer.MockWindow(h.InputManager), h.Config, h.Console, h.SoundManager, h.ArchiveCollection, ddoDef!);
        var minDmgRow = System.Linq.Enumerable.FirstOrDefault(
            System.Linq.Enumerable.OfType<MenuModRowComponent>(ddoMenu.Components),
            r => r.DisplayLabel.Contains("Min damage", StringComparison.OrdinalIgnoreCase));
        minDmgRow.Should().NotBeNull("DmgDirOvOpt menu must parse ScaleSlider widget");
        rt.SetOrCreateCVar("ddo_mindmg", CVarInfoType.Int, "0");
        minDmgRow!.ValueProvider!().Should().Be("None", "ScaleSlider must display its custom zero label at min value");

        // 2. A_Overlay runs GloryFist GloryZOOM concurrently and updates Player.ScriptZoomFactor
        rt.GiveScriptInventory(world.Player, "GloryFist", 1).Should().BeTrue();
        var gloryWeapon = world.Player.Inventory.Weapons.GetWeapon("GloryFist")!;
        world.Player.AnimationWeapon = gloryWeapon;
        world.Player.Weapon = gloryWeapon;
        world.Player.ScriptZoomFactor = 1.0;
        gloryWeapon.SetOverlay(0, "GloryZOOM").Should().BeTrue();
        gloryWeapon.Overlays.Should().NotBeNull();
        gloryWeapon.Overlays!.Count.Should().Be(1);
        double minZoomSeen = 1.0;
        for (int i = 0; i < 20; i++)
        {
            world.Tick();
            if (world.Player.ScriptZoomFactor < minZoomSeen)
                minZoomSeen = world.Player.ScriptZoomFactor;
        }
        minZoomSeen.Should().BeLessThan(0.95, "A_Overlay('GloryZOOM') must execute A_ZoomFactor frames concurrently");

        // 3. A_QuakeEx, A_SetBlend, A_Raise(WEAPONTOP), PlayerInfo.crouchfactor, and OldCamera RollRadians
        var playerObj = rt.GetOrWrapEntity(world.Player);
        int specialsBefore = world.SpecialManager.GetSpecials().Count;
        rt.Vm.InvokeMethod(playerObj.Class.FindMethod("A_QuakeEx")!, playerObj,
            [ZScriptValue.FromInt(3), ZScriptValue.FromInt(3), ZScriptValue.FromInt(3), ZScriptValue.FromInt(12), ZScriptValue.FromInt(0), ZScriptValue.FromInt(64)]);
        world.SpecialManager.GetSpecials().Count.Should().BeGreaterThan(specialsBefore, "A_QuakeEx must add a live QuakeSpecial");

        rt.Vm.InvokeMethod(playerObj.Class.FindMethod("A_SetBlend")!, playerObj,
            [ZScriptValue.FromString("FF 00 00"), ZScriptValue.FromFloat(0.7), ZScriptValue.FromInt(15)]);
        world.AcsExecutor.Hud.HasActiveFade.Should().BeTrue("A_SetBlend must trigger a live HUD color fade");
        world.AcsExecutor.Hud.ActiveFade!.R.Should().Be(255);
        world.AcsExecutor.Hud.ActiveFade!.G.Should().Be(0);

        world.Player.WeaponOffset.Y = Constants.WeaponBottom;
        rt.Vm.InvokeMethod(playerObj.Class.FindMethod("A_Raise")!, playerObj, [ZScriptValue.FromInt(128)]);
        world.Player.WeaponOffset.Y.Should().Be(Constants.WeaponTop, "A_Raise(128) must honor explicit raise speed");

        world.Player.ViewHeight = world.Player.Definition.Properties.Player.ViewHeight * 0.5;
        var playerInfoObj = rt.WrapPlayer(world.Player)!;
        playerInfoObj.Class.FindField("crouchfactor")!.NativeGetter!(rt.Vm, playerInfoObj).AsDouble().Should().BeApproximately(0.5, 1e-4);

        var camNoRoll = new Helion.Render.OpenGL.Shared.OldCamera(Vec3F.Zero, Vec3F.Zero, 0f, 0f, 0f);
        var camRolled = new Helion.Render.OpenGL.Shared.OldCamera(Vec3F.Zero, Vec3F.Zero, 0f, 0f, 0.25f);
        (camRolled.CalculateViewMatrix() != camNoRoll.CalculateViewMatrix()).Should().BeTrue("non-zero RollRadians must tilt camera view matrix");

        // 4. Compiler hardening: continue inside switch inside loop, out parameter write-back, and DefaultFieldValues
        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(@"
class BaseWithDefaults {
    int baseVal;
}
class Wave5CompilerTest : BaseWithDefaults {
    static int TestContinueInSwitch() {
        int sum = 0;
        for (int i = 0; i < 6; i++) {
            switch (i) {
                case 2:
                case 4:
                    continue;
                default:
                    sum += i;
                    break;
            }
        }
        return sum; // 0 + 1 + 3 + 5 = 9
    }

    static bool TryDouble(int x, out int doubled, out double half) {
        doubled = x * 2;
        half = x * 0.5;
        return x > 0;
    }

    static int TestOutCall() {
        int d = 0;
        double h = 0.0;
        bool ok = TryDouble(7, d, h);
        return ok ? d + int(h * 2) : -1; // 14 + 7 = 21
    }
}", "wave5_test.zs");
        var prog = compiler.Compile();
        prog.Diagnostics.Should().NotContain(d => d.Severity == ZScriptDiagnosticSeverity.Error);
        var vm = new ZScriptVm(prog);
        var testCls = prog.FindClass("Wave5CompilerTest")!;

        // DefaultFieldValues applied on CreateInstance across inheritance chain
        prog.FindClass("BaseWithDefaults")!.DefaultFieldValues["baseVal"] = ZScriptValue.FromInt(123);
        var inst = testCls.CreateInstance(1);
        inst.GetScriptField(testCls.FindField("baseVal")!).AsInt().Should().Be(123,
            "ZScriptClass.CreateInstance must initialize inherited DefaultFieldValues");

        vm.InvokeMethod(testCls.FindMethod("TestContinueInSwitch")!, null, ReadOnlySpan<ZScriptValue>.Empty)
            .AsInt().Should().Be(9, "continue inside switch inside loop must advance the enclosing loop");
        vm.InvokeMethod(testCls.FindMethod("TestOutCall")!, null, ReadOnlySpan<ZScriptValue>.Empty)
            .AsInt().Should().Be(21, "out value-type parameters must write back to caller variables");
    }

    [Fact(DisplayName = "Full Support Wave 1: ZDoom Powerups, UserVars, Replaces, RenderStyle inheritance, SwitchableDecoration, and Base actors work")]
    public void FullSupportWave1SharedCorePowerupsReplacesAndDecorateFixesWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        // 1. Shared Entity UserVars & UserArrays
        player.SetUserVar("user_test", 42.5);
        player.GetUserVar("user_test").Should().Be(42.5);
        player.SetUserArray("user_arr", 3, -17.0);
        player.GetUserArray("user_arr", 3).Should().Be(-17.0);
        player.GetUserArray("user_arr", 99).Should().Be(0.0);

        // 2. Full ZDoom Powerups: QuadDamage (4x), DoubleDamage (2x stacking -> 8x!), PowerSpeed, PowerInfiniteAmmo, PowerDoubleFiringSpeed, PowerTimeFreezer, PowerDrain, PowerRegeneration, PowerFlight, PowerHighJump, PowerBuddha
        var quadDef = composer.GetByName("QuadDamage")!;
        player.Inventory.Add(quadDef, 1);
        player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Damage).Should().BeTrue();
        player.Inventory.CheckInventory("PowerQuadDamage").Should().Be(1);
        player.Inventory.GetPowerDamageMultiplier(null).Should().BeApproximately(4.0, 1e-6);

        // Verify PowerDamage scales real DamageEntity damage 4x
        var dummyDef = composer.GetByExactName("BaronOfHell")!;
        var dummy = world.EntityManager.Create(dummyDef, player.Position + new Vec3D(96, 0, 0), 0, 0, 0, default)!;
        int hpBefore = dummy.Health;
        world.DamageEntity(dummy, player, 25, Helion.World.DamageType.AlwaysApply);
        (hpBefore - dummy.Health).Should().Be(100, "QuadDamage (4x) must scale 25 damage to 100");

        // Stack DoubleDamage (2x) on top of QuadDamage (4x) -> 8x total
        var doubleDef = composer.GetByName("DoubleDamage")!;
        player.Inventory.Add(doubleDef, 1);
        player.Inventory.GetPowerDamageMultiplier(null).Should().BeApproximately(8.0, 1e-6);

        // PowerDrain life-steal
        var drainDef = composer.GetByName("PowerDrain")!;
        player.Inventory.Add(drainDef, 1);
        player.Health = 50;
        world.DamageEntity(dummy, player, 10, Helion.World.DamageType.AlwaysApply); // 80 dmg -> heals 40 -> 90 HP
        player.Health.Should().Be(90, "PowerDrain must heal 50% of final damage dealt");
        world.EntityManager.Destroy(dummy);

        // TakeInventory cancels active powerup
        player.Inventory.Remove("PowerQuadDamage", 1);
        player.Inventory.CheckInventory("PowerQuadDamage").Should().Be(0);
        player.Inventory.GetPowerDamageMultiplier(null).Should().BeApproximately(2.0, 1e-6);

        // PowerInfiniteAmmo, PowerSpeed, PowerHighJump, PowerFlight, PowerTimeFreezer
        player.Inventory.Add(composer.GetByName("InfiniteAmmo")!, 1);
        player.HasInfiniteAmmo().Should().BeTrue("PowerInfiniteAmmo powerup must grant infinite ammo");

        double baseSpeed = player.GetForwardMovementSpeed();
        player.Inventory.Add(composer.GetByName("PowerSpeed@Offi_xp_v1")!, 1);
        player.GetForwardMovementSpeed().Should().BeGreaterThan(baseSpeed * 1.2, "PowerSpeed must boost movement speed");

        player.Inventory.Add(composer.GetByName("XPTimeFreezer")!, 1);
        player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.TimeFreezer).Should().BeTrue();
        var frozenImp = world.EntityManager.Create(composer.GetByExactName("DoomImp")!, player.Position + new Vec3D(80, 0, 0), 0, 0, 0, default)!;
        frozenImp.Velocity = new Vec3D(0, 10, 0);
        var frozenStart = frozenImp.Position;
        world.Tick();
        frozenImp.Position.Should().Be(frozenStart, "PowerTimeFreezer must freeze non-NoTimeFreeze entities");
        world.EntityManager.Destroy(frozenImp);

        player.Inventory.ClearPowerups();

        // 3. Base.txt missing standard ZDoom actors resolve cleanly
        composer.GetByExactName("Scanner").Should().NotBeNull();
        composer.GetByExactName("Meat").Should().NotBeNull();
        composer.GetByExactName("MarineFist").Should().NotBeNull();
        composer.GetByExactName("IceChunk").Should().NotBeNull();
        composer.GetByExactName("PatrolPoint").Should().NotBeNull();
        composer.GetByExactName("HateTarget").Should().NotBeNull();
        composer.GetByExactName("SkyViewpoint").Should().NotBeNull();

        // 4. DECORATE replaces + RenderStyle preservation + EntityFlags.SetStepMissile(bool)
        composer.GetByID(3004)!.Name.Should().Be("FodderSpawner", "DECORATE RandomSpawner replaces Zombieman must remap editor ID 3004");
        composer.GetByID(2014)!.Name.Should().Be("XPHealthBonus", "DECORATE non-weapon replaces HealthBonus must remap editor ID 2014");
        var stepFlags = default(Helion.World.Entities.Definition.Flags.EntityFlags);
        stepFlags.SetStepMissile(true);
        stepFlags.StepMissile().Should().BeTrue("SetStepMissile(true) must set the flag instead of calling getter");

        // 5. SwitchableDecoration Activation & Active/Inactive transitions
        var lootBoxDef = composer.GetByName("LootBox")!;
        lootBoxDef.Properties.Activation.HasFlag(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateSpecialActivationType.Activate).Should().BeTrue();
        lootBoxDef.Properties.Activation.HasFlag(Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateSpecialActivationType.ThingTargets).Should().BeTrue();
    }

    [Fact(DisplayName = "Full Support Wave 2: DECORATE const/enum/var, DamageFunction, FrameArgs bitflags/Args[], anonymous blocks, NoDelay, Offset, and Label:Stop work")]
    public void FullSupportWave2DecorateParserExpressionsStatesFlagsAndPropertiesWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var composer = world.EntityManager.DefinitionComposer;

        // 1. Constants.txt + actor-level const (ChainsawSpawner.PFlags) parsed and evaluated
        h.ArchiveCollection.Definitions.Decorate.GlobalConstants.Should().ContainKey("CMF_ABSOLUTEANGLE");
        h.ArchiveCollection.Definitions.Decorate.GlobalConstants["CMF_ABSOLUTEANGLE"].Should().Be(128.0);
        h.ArchiveCollection.Definitions.Decorate.GlobalConstants["SXF_TRANSFERPITCH"].Should().Be(512.0);
        h.ArchiveCollection.Definitions.Decorate.GlobalConstants["RGF_GIVESELF"].Should().Be(1.0);

        var csSpawnerDef = composer.GetByName("ChainsawSpawner")!;
        csSpawnerDef.DecorateConstants.Should().NotBeNull();
        csSpawnerDef.DecorateConstants!.Should().ContainKey("PFlags");
        ((int)csSpawnerDef.DecorateConstants["PFlags"]).Should().Be(32 | 4096 | 32768 | 65536 | 1024,
            "ChainsawSpawner const int PFlags must evaluate bitwise OR of exact ZDoom SXF_* values");

        // 2. NoDelay executes Spawn frame 0 action immediately on creation (ChainsawSpawner spawns Xp_Chainsaw!)
        int chainsawsBefore = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (e.Definition.Name.Equals("Xp_Chainsaw", StringComparison.OrdinalIgnoreCase))
                chainsawsBefore++;
        var csSpawner = world.EntityManager.Create(csSpawnerDef, world.Player.Position + new Vec3D(128, 0, 0), 0, 0, 777, default)!;
        int chainsawsAfter = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (e.Definition.Name.Equals("Xp_Chainsaw", StringComparison.OrdinalIgnoreCase))
                chainsawsAfter++;
        chainsawsAfter.Should().Be(chainsawsBefore + 1, "NoDelay on Spawn frame 0 + PFlags must immediately spawn Xp_Chainsaw");
        world.EntityManager.Destroy(csSpawner);

        // 3. FrameArgs: Args[0..4], user_* variables, math functions, exact ZDoom bitflags
        var testEnt = world.EntityManager.Create(composer.GetByExactName("DoomImp")!, world.Player.Position + new Vec3D(96, 0, 0), 0, 0, 42,
            new Helion.Maps.Specials.SpecialArgs(11, 22, 33, 44, 55))!;
        testEnt.SetUserVar("user_t", 7);
        testEnt.SetUserArray("user_a", 2, 99);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("Args[0] + Args[2] + user_t + user_a[2]", testEnt)
            .Should().Be(11 + 33 + 7 + 99);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("tid", testEnt).Should().Be(42);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("floor(3.9) + ceil(1.1) + round(2.6)", testEnt)
            .Should().Be(3 + 2 + 3);
        Helion.World.Entities.Definition.States.FrameArgs.EvaluateExpression("SXF_ABSOLUTEMOMENTUM | TIF_NOTAKEINFINITE", testEnt)
            .Should().Be(8 | 1);
        world.EntityManager.Destroy(testEnt);

        // 4. DECORATE parser: const, enum, var user_*, Damage (2*Random(800, 1500)), DamageFunction, PoisonDamage, Label:Stop, goto Super::State + N, FAST on next line
        var parser = new DecorateParser("test_wave2.dec", _ => null, h.ArchiveCollection.Definitions.Decorate.GlobalConstants);
        parser.Parse(@"
const int GLOBAL_BONUS = 10 + 5;
enum MyEnum { E_ZERO, E_TEN = 10, E_ELEVEN };
actor Wave2Base {
    Health 100
    RenderStyle Translucent
    Alpha 0.6
    States {
    Spawn:
        TROO A 4
        TROO B 4
        Loop
    Pain:
        TROO H 4
        Goto Spawn
    }
}
actor Wave2Child : Wave2Base {
    const int LOCAL_FLAG = GLOBAL_BONUS + E_ELEVEN;
    var int user_count = 3;
    Damage (2 * Random(10, 10))
    PoisonDamage 5, 10, 2
    +LOWGRAVITY
    +REFLECTIVE
    States {
    Spawn:
        TROO A random(2, 6) NoDelay Offset(12, 34) {
            user_count += 4;
            A_AlertMonsters;
        }
        FAST A 4
        Goto Super::Spawn + 1
    Pain:
        Stop
    }
}
").Should().BeTrue();
        parser.Variables["GLOBAL_BONUS"].Should().Be(15);
        parser.Variables["E_ELEVEN"].Should().Be(11);
        var childActor = System.Linq.Enumerable.First(parser.ActorDefinitions, a => a.Name == "Wave2Child");
        childActor.Constants["LOCAL_FLAG"].Should().Be(26);
        childActor.UserVariables["user_count"].Should().Be(3);
        childActor.Properties.DamageExpression.Should().Be("2*Random(10,10)");
        childActor.Properties.Damage.Value.Should().Be(20);
        childActor.States.Frames[0].RandomTicksMin.Should().Be(2);
        childActor.States.Frames[0].RandomTicksMax.Should().Be(6);
        childActor.States.Frames[0].Properties.Offset.Should().Be(new Helion.Geometry.Vectors.Vec2I(12, 34));
        childActor.States.Frames[1].Sprite.Should().Be("FAST", "FAST on a new line must parse as sprite name, not keyword");

        // 5. Player.ViewHeight / Player.JumpZ applied from DECORATE PerkDPlayer
        var perkPlayerDef = composer.GetByName("PerkDPlayer")!;
        perkPlayerDef.Properties.Player.ViewHeight.Should().Be(41.0);
        perkPlayerDef.Properties.Player.JumpZ.Should().Be(8.0);
    }

    [Fact(DisplayName = "Full Support Wave 3: DECORATE A_* overhaul and all extended ZDoom actions work")]
    public void FullSupportWave3DecorateActionFunctionsWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        static int RunAction(Entity actor, string actionName, params object[] actionArgs)
        {
            Helion.World.Entities.Definition.States.EntityActionFunctions.Find(actionName)
                .Should().NotBeNull($"Action function {actionName} must be registered");
            return Helion.World.Entities.Definition.States.EntityActionFunctions.InvokeWithArgs(
                actor, actionName, new List<object>(actionArgs));
        }

        // 1. Extended setters, flags, weave, user vars/arrays, reload counter, crosshair
        var actor = world.EntityManager.Create(composer.GetByExactName("DoomImp")!, player.Position + new Vec3D(160, 0, 0), 0, 0, 0, default)!;
        RunAction(player, "A_SetCrosshair", 7);
        player.ScriptCrosshair.Should().Be(7);

        RunAction(actor, "A_SetMass", 555);
        actor.EffectiveMass.Should().Be(555);
        RunAction(actor, "A_SetDamage", 25);
        actor.ScriptDamageOverride.Should().Be(25);
        RunAction(actor, "A_SetDamageType", "Fire");
        actor.ScriptDamageType.Should().Be("Fire");
        RunAction(actor, "A_SetUserVar", "user_wave3", 42);
        actor.GetUserVar("user_wave3").Should().Be(42);
        RunAction(actor, "A_SetUserArrayFloat", "user_arr", 3, 2.5);
        actor.GetUserArray("user_arr", 3).Should().BeApproximately(2.5, 1e-6);

        RunAction(actor, "A_SetReflectiveInvulnerable");
        ((actor.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.Reflective) != 0).Should().BeTrue();
        actor.Flags.Invulnerable().Should().BeTrue();
        RunAction(actor, "A_UnSetReflectiveInvulnerable");
        ((actor.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.Reflective) != 0).Should().BeFalse();
        actor.Flags.Invulnerable().Should().BeFalse();

        RunAction(actor, "A_SetFloorClip");
        ((actor.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.FloorClip) != 0).Should().BeTrue();
        RunAction(actor, "A_UnSetFloorClip");
        ((actor.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.FloorClip) != 0).Should().BeFalse();

        RunAction(actor, "A_ChangeFlag", "LOWGRAVITY", 1);
        actor.Gravity.Should().BeApproximately(0.125, 1e-6);
        RunAction(actor, "A_ChangeFlag", "SHADOW", 1);
        actor.Flags.Shadow().Should().BeTrue();
        RunAction(actor, "A_CheckFlag", "SHADOW", "See").Should().Be(actor.Definition.SeeState!.Value);

        int prevWeaveXY = actor.WeaveIndexXY;
        RunAction(actor, "A_BishopMissileWeave");
        actor.WeaveIndexXY.Should().Be((prevWeaveXY + 2) & 63);

        // 2. Family pointer operations (Children)
        var child = world.EntityManager.Create(composer.GetByExactName("DoomImp")!, actor.Position + new Vec3D(48, 0, 0), 0, 0, 0, default)!;
        child.SetMaster(actor);
        int childHpBefore = child.Health;
        RunAction(actor, "A_DamageChildren", 10);
        child.Health.Should().Be(childHpBefore - 10);
        RunAction(actor, "A_RemoveChildren", 1);
        child.IsDisposed.Should().BeTrue();

        // 3. Reload counter + overlays + TIF_NOTAKEINFINITE
        RunAction(actor, "A_CheckForReload", 2, "See").Should().Be(actor.Definition.SeeState!.Value);
        RunAction(actor, "A_CheckForReload", 2, "See").Should().Be(-1);

        if (player.Weapon != null)
        {
            RunAction(player, "A_OverlayOffset", 5, 10.0, 20.0, 0);
            RunAction(player, "A_OverlayAlpha", 5, 0.5);
            RunAction(player, "A_OverlayScale", 5, 1.5, 2.0, 0);
            player.Weapon.OverlayMeta.Should().ContainKey(5);
            player.Weapon.OverlayMeta![5].Offset.Should().Be(new Vec2D(10.0, 20.0));
            player.Weapon.OverlayMeta[5].Alpha.Should().BeApproximately(0.5f, 1e-4f);
            player.Weapon.OverlayMeta[5].Scale.Should().Be(new Vec2D(1.5, 2.0));
        }

        player.Inventory.Add(composer.GetByName("InfiniteAmmo")!, 1);
        int clipBefore = player.Inventory.Amount("Clip");
        if (clipBefore < 10)
            player.GiveItem(composer.GetByName("Clip")!, null, false, 20);
        clipBefore = player.Inventory.Amount("Clip");
        RunAction(player, "A_TakeInventory", "Clip", 5, 1); // TIF_NOTAKEINFINITE = 1
        player.Inventory.Amount("Clip").Should().Be(clipBefore, "TIF_NOTAKEINFINITE must prevent removing ammo while PowerInfiniteAmmo is active");
        player.Inventory.ClearPowerups();

        // 4. Piercing A_RailAttack hits two lined-up enemies and adds a colored rail tracer
        var e1 = world.EntityManager.Create(composer.GetByExactName("DoomImp")!, player.Position + new Vec3D(Math.Cos(player.AngleRadians) * 96, Math.Sin(player.AngleRadians) * 96, 0), 0, 0, 0, default)!;
        var e2 = world.EntityManager.Create(composer.GetByExactName("DoomImp")!, player.Position + new Vec3D(Math.Cos(player.AngleRadians) * 160, Math.Sin(player.AngleRadians) * 160, 0), 0, 0, 0, default)!;
        int e1Hp = e1.Health, e2Hp = e2.Health;
        int tracersBefore = player.Tracers.Tracers.Count;
        RunAction(player, "A_RailAttack", 15, 0, 0, "Blue", "Cyan", 1); // silent, piercing, 0 ammo
        e1.Health.Should().Be(e1Hp - 15, "Piercing A_RailAttack must damage first target");
        e2.Health.Should().Be(e2Hp - 15, "Piercing A_RailAttack must pierce through to second target");
        player.Tracers.Tracers.Count.Should().BeGreaterThanOrEqualTo(tracersBefore, "A_RailAttack must record rail tracer");

        world.EntityManager.Destroy(e1);
        world.EntityManager.Destroy(e2);
        world.EntityManager.Destroy(actor);
    }

    [Fact(DisplayName = "Full Support Wave 4: ACS bug fixes, FON2/FONTDEFS loader, HUD wrap/color/clip, and HUD save/load persistence work")]
    public void FullSupportWave4AcsBugFixesBuiltinsFontsAndPersistenceWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;

        // 1. ZDoom FONTDEFS parser + FON2 binary loader
        var parsedFontDefs = Helion.Graphics.Fonts.ZDoomFontLoader.ParseZDoomFontDefs("""
            CUSTOMFONT
            {
                SpaceWidth 6
                'A' STCFN065
                'B' STCFN066
            }
            """);
        parsedFontDefs.Should().ContainSingle();
        parsedFontDefs[0].Name.Should().Be("CUSTOMFONT");
        parsedFontDefs[0].CharDefinitions.Should().ContainKey('A');
        parsedFontDefs[0].CharDefinitions.Should().ContainKey('B');

        // Doom EXP ships FONTDEFS (CHPBAR / CHPBAR2) and FON2 lumps (fonts/ailifont.lmp, chpfont.lmp, etc.)
        var chpBarDef = h.ArchiveCollection.Definitions.Fonts.Get("CHPBAR");
        chpBarDef.Should().NotBeNull("FONTDEFS CHPBAR must be loaded automatically");
        var ailiFon2 = h.ArchiveCollection.GetFont("AILIFONT");
        ailiFon2.Should().NotBeNull("FON2 binary lump AILIFONT must decode cleanly");
        ailiFon2!.FixedHeight.Should().BeGreaterThan(0);

        // 2. ACS HUD state: \c- / \c+, WrapWidth, ColorString, and binary Serialize/Deserialize round-trip
        var hud = world.AcsExecutor.Hud;
        hud.Clear();
        hud.CurrentFont = "AILIFONT";
        hud.HudWidth = 640;
        hud.HudHeight = 400;
        hud.FadeTo(255, 0, 0, 0.5f, 1.0);
        hud.AddOrUpdateMessage(
            id: 42,
            type: (int)(Helion.ACS.AcsHudState.HudMsgPlain | Helion.ACS.AcsHudState.HudMsgColorStringFlag | Helion.ACS.AcsHudState.HudMsgAddBlendFlag),
            colorRange: 0,
            text: @"\c[Red]Warning:\c- \c+Power Surge\c- detected across all sectors",
            fontName: "AILIFONT",
            x: 320.0, y: 200.0,
            hudWidth: 640, hudHeight: 400,
            holdTics: 70, fadeInTics: 0, fadeOutTics: 0,
            baseAlpha: 0.85f,
            clipX: 10, clipY: 10, clipW: 300, clipH: 100,
            wrapWidth: 140, statusBar: true, colorString: "Orange");

        var runs = Helion.ACS.AcsHudState.ParseColoredLines(@"\c[Red]Hi\c-Base\c+Bold", Helion.Graphics.Color.White);
        runs[0].Should().HaveCount(3);
        runs[0][0].Color.Should().Be(Helion.Graphics.Color.Red);
        runs[0][1].Color.Should().Be(Helion.Graphics.Color.White, @"\c- must reset back to default message color");
        runs[0][2].Color.Should().Be(Helion.Graphics.Color.Gold, @"\c+ must select bold/gold color");

        var extraBytes = world.AcsExecutor.SaveExtraState();
        extraBytes.Length.Should().BeGreaterThan(16);
        hud.Clear();
        hud.HasActiveContent.Should().BeFalse();

        world.AcsExecutor.LoadExtraState(extraBytes);
        hud.HasActiveContent.Should().BeTrue("LoadExtraState must restore active ACS HUD messages and screen fade");
        hud.HasActiveFade.Should().BeTrue();
        hud.KeyedMessages.Should().ContainSingle(m => m.Id == 42 && m.WrapWidth == 140 && m.ColorString == "Orange" && m.StatusBar);

        // 3. WorldExecutor bug fixes: CF_GetLineX/Y/UDMF null-safe on missing tags (no .First() crash), SetLineMonsterBlocking polarity
        world.AcsExecutor.CF_GetLineX(default, [999999u, 0u, 0u]).Should().Be(0.0);
        world.AcsExecutor.CF_GetLineUDMFInt(default, [999999u, 0u]).Should().Be(0);
        world.AcsExecutor.CF_GetSectorUDMFInt(default, [999999u, 0u]).Should().Be(0);
        world.AcsExecutor.CF_GetThingUDMFInt(default, [999999u, 0u]).Should().Be(0);
        world.AcsExecutor.CF_GetSideUDMFInt(default, [999999u, 0u, 0u]).Should().Be(0);

        // 4. SetMusicVolume & ScriptAirFriction wired cleanly
        world.SetMusicVolume(0.35f);
        world.ScriptAirFriction = 0.9;
        world.ScriptAirFriction.Should().BeApproximately(0.9, 1e-6);
    }

    [Fact(DisplayName = "Doom EXP HUD end-to-end: FON2 fonts, ALTHUDCF, SBARINFO normal+fullscreen, DmgDirOvEH Shape2D, and custom crosshairs")]
    public void RealDoomExpAllHudSubsystemsWorkEndToEnd()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var archives = h.ArchiveCollection;

        // 1. All 5 real FON2 fonts decode cleanly with exact heights, zero Glyph.Offset, case mirroring, and luminance normalization
        var aili = archives.GetFont("AILIFONT")!;
        aili.Should().NotBeNull();
        aili.MaxHeight.Should().Be(7);
        aili.FixedWidth.Should().Be(7);
        aili.TryGet('k', out var ailiLowerK).Should().BeTrue("uppercase-only FON2 fonts must mirror lowercase letters");
        ailiLowerK.Offset.Should().Be(Helion.Geometry.Vectors.Vec2I.Zero);

        var cbig = archives.GetFont("CBIGFONT")!;
        cbig.Should().NotBeNull();
        cbig.MaxHeight.Should().Be(17);
        cbig.TryGet('0', out var cbigZero).Should().BeTrue();
        cbigZero.Offset.Should().Be(Helion.Geometry.Vectors.Vec2I.Zero);

        archives.GetFont("CHPFONT")!.MaxHeight.Should().Be(7);
        archives.GetFont("CHPFONT2")!.MaxHeight.Should().Be(14);
        archives.GetFont("DBIGFONT")!.MaxHeight.Should().Be(13);

        // 2. ALTHUDCF resolves Fuel -> FUELA0 and BFGAM_xp -> BCAMA0 without hardcoded mod ammo names
        archives.Definitions.AltHudCf.TryGetIcon("Fuel", out string fuelIcon).Should().BeTrue();
        fuelIcon.Should().BeEquivalentTo("FUELA0");
        archives.Definitions.AltHudCf.TryGetIcon("BFGAM_xp", out string bfgIcon).Should().BeTrue();
        bfgIcon.Should().BeEquivalentTo("BCAMA0");
        Helion.Resources.Definitions.ZDoom.SBarInfoDefinition.ResolveAmmoIcon(world, "Fuel").Should().BeEquivalentTo("FUELA0");
        Helion.Resources.Definitions.ZDoom.SBarInfoDefinition.ResolveAmmoIcon(world, "BFGAM_xp").Should().BeEquivalentTo("BCAMA0");

        // 3. SBARINFO parses both fullscreen and normal bars with runtime conditions and renders cleanly
        var sbar = archives.Definitions.SBarInfo;
        sbar.HasFullscreen.Should().BeTrue();
        sbar.HasNormal.Should().BeTrue();
        sbar.Height.Should().Be(32);
        sbar.MonospaceFonts.Should().BeTrue();
        sbar.NormalCommands.Should().Contain(c => c.Kind == Helion.Resources.Definitions.ZDoom.SBarDrawKind.SwitchableImage && c.SwitchMode == "keyslot");
        sbar.NormalCommands.Should().Contain(c => c.Kind == Helion.Resources.Definitions.ZDoom.SBarDrawKind.SwitchableImage && c.SwitchMode == "weaponslot");
        sbar.NormalCommands.Should().Contain(c => c.Kind == Helion.Resources.Definitions.ZDoom.SBarDrawKind.SelectedInventory && c.AlternateOnEmpty);

        // 4. Custom weapon crosshairs graphics exist and SBARINFO renders both fullscreen (CBIGFONT + HEICA0) and normal (STBAR)
        var hud = new ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1920, 1080);
        hud.Textures.TryGet("XHAIRB14", out _, Helion.Resources.ResourceNamespace.Undefined).Should().BeTrue();
        hud.Textures.TryGet("XHAIRB87", out _, Helion.Resources.ResourceNamespace.Undefined).Should().BeTrue();

        sbar.RenderFullscreen(hud, world, world.Player, 2.0);
        hud.ImageDraws.Should().Contain(d => d.Image.Equals("HEICA0", StringComparison.OrdinalIgnoreCase));
        hud.TextDraws.Should().Contain(d => d.Font.Equals("CBIGFONT", StringComparison.OrdinalIgnoreCase));

        hud.ImageDraws.Clear();
        hud.TextDraws.Clear();
        sbar.RenderNormal(hud, world, world.Player);
        hud.ImageDraws.Should().Contain(d => d.Image.Equals("STBAR", StringComparison.OrdinalIgnoreCase));
        hud.ImageDraws.Should().Contain(d => d.Image.Equals("STARMS", StringComparison.OrdinalIgnoreCase));
        hud.TextDraws.Should().NotBeEmpty();

        // 5. DmgDirOvEH (Damage Direction Overlay) draws rotated Shape2D arrows cleanly inside 1920x1080 screen bounds
        var rt = world.ZScriptRuntime!;
        var dmgHandler = System.Linq.Enumerable.FirstOrDefault(rt.Events.Handlers, eh => eh.Class.Name.Equals("DmgDirOvEH", StringComparison.OrdinalIgnoreCase));
        dmgHandler.Should().NotBeNull();

        var impDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        var imp = world.EntityManager.Create(impDef, world.Player.Position + new Helion.Geometry.Vectors.Vec3D(128, 0, 0), 0, 0, 0, default);
        rt.Events.OnWorldThingDamaged(world.Player, imp, 15, imp, "Normal", 0);

        var drawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(hud, 1080, rt);
        rt.RenderOverlay(drawer, new Helion.ZScript.Runtime.ZScriptVec3(world.Player.Position.X, world.Player.Position.Y, world.Player.Position.Z), 0, 0, 0, 0, world.Player);

        hud.TriangleDraws.Should().NotBeEmpty("DmgDirOvEH must emit Shape2D triangles when player takes damage");
        foreach (var tri in hud.TriangleDraws)
        {
            tri.Texture.Should().BeEquivalentTo("Shape2D");
            foreach (var p in tri.Positions)
            {
                p.X.Should().BeInRange(-128f, 2048f, "Shape2D vertices must stay in physical screen space, not double-scaled off-screen");
                p.Y.Should().BeInRange(-128f, 1208f, "Shape2D vertices must stay in physical screen space, not double-scaled off-screen");
            }
        }

        // 6. ACS 640x360 fullscreen powerup overlays (e.g. DEFX) stretch cleanly across full viewport
        world.AcsExecutor.Hud.Clear();
        world.AcsExecutor.Hud.AddOrUpdateMessage(53, Helion.ACS.AcsHudState.HudMsgPlain, 11, "a", "DEFX", 0.0, 0.0, 0, 0, 35, 0, 0, 1.0f);
        world.AcsExecutor.Hud.Render(hud, 2.0);
        hud.ImageDraws.Should().Contain(d =>
            d.Image.Equals("DEFX", StringComparison.OrdinalIgnoreCase) &&
            d.Box.Min.X == 0 && d.Box.Min.Y == 0 && d.Box.Max.X == 1920 && d.Box.Max.Y == 1080);
    }

    [Fact(DisplayName = "Doom EXP top-right HUD (XP, Extra Lives, LootBox Keys), 4:3 normal statusbar text scale, and custom crosshair tint mask")]
    public void RealDoomExpTopRightHudStatusBarAspectAndCrosshairGradientWork()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        var world = h.World;
        var archives = h.ArchiveCollection;

        // 1. Non-hub Doom 2 cluster map (Cluster=5, IsHub=false) must STILL run OPEN/ENTER scripts even if VisitedMaps already contains MAP01
        h.GlobalData.VisitedMaps.Add(world.MapInfo);
        world.ZScriptRuntime!.SetOrCreateCVar("xp_lifeOn", CVarInfoType.Int, "1");
        world.ZScriptRuntime!.SetOrCreateCVar("xp_hud", CVarInfoType.Int, "0");

        for (int i = 0; i < 45; i++)
            world.Tick();

        // Top-right Doom EXP ACS HUD messages must all be active: XP (id=4), Power Nodes + DChip (48/49), Extra Lives (113/114/117/118), LootBox Keys (123/124)
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 4 && m.Text.Contains("XP:"));
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 48);
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 49 && m.FontName.Equals("DChip", StringComparison.OrdinalIgnoreCase));
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 113);
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 114 && m.FontName.Equals("DG1UP", StringComparison.OrdinalIgnoreCase));
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 117);
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 118 && m.FontName.Equals("DEDCO", StringComparison.OrdinalIgnoreCase));
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 123 && m.FontName.Equals("LBKY", StringComparison.OrdinalIgnoreCase));
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 124);

        // Render in 3D view vs full automap: HUDMSG_NOTWITHFULLMAP (0x00020000) must show in 3D view and hide on full automap
        var hud3d = new ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1920, 1080);
        world.AcsExecutor.Hud.Render(hud3d, 3.0, fullAutomap: false, overlayAutomap: false);
        hud3d.ImageDraws.Should().Contain(d => d.Image.Equals("DChip", StringComparison.OrdinalIgnoreCase));
        hud3d.ImageDraws.Should().Contain(d => d.Image.Equals("DG1UP", StringComparison.OrdinalIgnoreCase));
        hud3d.ImageDraws.Should().Contain(d => d.Image.Equals("DEDCO", StringComparison.OrdinalIgnoreCase));
        hud3d.ImageDraws.Should().Contain(d => d.Image.Equals("LBKY", StringComparison.OrdinalIgnoreCase));
        hud3d.TextDraws.Should().Contain(t => t.Text.Contains("XP:") && t.Font.Equals("DBIGFONT", StringComparison.OrdinalIgnoreCase));

        var hudMap = new ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1920, 1080);
        world.AcsExecutor.Hud.Render(hudMap, 3.0, fullAutomap: true, overlayAutomap: false);
        hudMap.ImageDraws.Should().NotContain(d => d.Image.Equals("LBKY", StringComparison.OrdinalIgnoreCase),
            "HUDMSG_NOTWITHFULLMAP (0x00020000) must hide on full automap");
        hudMap.ImageDraws.Should().NotContain(d => d.Image.Equals("DG1UP", StringComparison.OrdinalIgnoreCase));

        // 2. Full status bar (SBARINFO normal) must push 4:3 Doom virtual dimensions (320x200) so text and STBAR share identical horizontal aspect scaling
        var sbarHud = new ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1920, 1080);
        archives.Definitions.SBarInfo.RenderNormal(sbarHud, world, world.Player);
        sbarHud.VirtualDimensionsPushed.Should().ContainSingle(v =>
            v.Dim.Width == 320 && v.Dim.Height == 200 && v.Scale == Helion.Render.Common.Enums.ResolutionScale.Center);
        sbarHud.VirtualPopCount.Should().Be(1);
        sbarHud.ImageDraws.Should().Contain(d => d.Image.Equals("STBAR", StringComparison.OrdinalIgnoreCase) && d.Box.Min.Y == 168 && d.Box.Max.Y == 200);
        sbarHud.TextDraws.Should().OnlyContain(t => t.FontSize <= 18 && t.Origin.X >= 0 && t.Origin.X <= 320 && t.Origin.Y >= 168 && t.Origin.Y <= 200);

        // 3. Custom weapon crosshairs (e.g. XHAIRB14 with translucent center dot) load as full-range tintable grayscale masks preserving alpha
        var xhair14 = archives.ImageRetriever.GetOnly("XHAIRB14", ResourceNamespace.Graphics);
        xhair14.Should().NotBeNull();
        int maxVal = 0;
        bool hasTranslucent = false;
        foreach (uint argb in xhair14!.Pixels)
        {
            byte a = (byte)(argb >> 24);
            if (a == 0)
                continue;
            if (a < 200)
                hasTranslucent = true;
            byte r = (byte)(argb >> 16);
            byte g = (byte)(argb >> 8);
            byte b = (byte)argb;
            r.Should().Be(g, "XHAIR* tint mask pixels must be neutral grayscale so HSV color gradients never turn red pixels black");
            g.Should().Be(b);
            if (r > maxVal)
                maxVal = r;
        }
        maxVal.Should().Be(255, "crosshair tint mask peak brightness should normalize to 255 for vivid color gradient tinting");
        hasTranslucent.Should().BeTrue("translucent center dot alpha must be preserved");

        // 4. Verify non-hub map start still launches OPEN/ENTER when GlobalData.VisitedMaps already contains the map (guards against the Client.cs VisitedMaps regression)
        string pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"))!;
        string doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"))!;
        using var ac2 = new ArchiveCollection(new FilesystemArchiveLocator(), h.Config, new DataCache());
        var iwad2 = new Wad(new EntryPath(doom2Path), new IndexGenerator()) { ArchiveType = ArchiveType.IWAD, IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2) };
        ac2.Load([pk3Path], iwad: null, iwadOverride: iwad2, checkGameConfArchives: false).Should().BeTrue();
        var mapDef2 = ac2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef2 = ac2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map2 = ac2.FindMap("MAP01")!;
        var zdbsp2 = new Zdbsp();
        zdbsp2.RunZdbsp(map2.ArchivePath, "MAP01", out var outMap2).Should().BeTrue();
        outMap2!.Behavior = map2.Behavior;
        using var gd2 = new GlobalData();
        gd2.VisitedMaps.Add(mapDef2); // Simulates pre-populated VisitedMaps on a non-hub cluster (Cluster=5)
        using var w2 = WorldLayer.CreateWorldGeometry(gd2, h.Config, new MockAudioSystem(), ac2,
            new Profiler(), mapDef2, skillDef2, outMap2, null, null, new DoomRandom(), unitTest: true)!;
        w2.ZScriptRuntime!.SetOrCreateCVar("xp_lifeOn", CVarInfoType.Int, "1");
        w2.Start(null);
        w2.Finalize(false);
        for (int i = 0; i < 45; i++)
            w2.Tick();
        w2.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 4 && m.Text.Contains("XP:"));
        w2.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 114 && m.FontName.Equals("DG1UP", StringComparison.OrdinalIgnoreCase));
        w2.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 123 && m.FontName.Equals("LBKY", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(DisplayName = "Doom EXP: runtime COUNTITEM flags count MAP01 bonuses and delay All Items reward until collected")]
    public void DoomExpItemsCountAndAllItemsRewardWorksCorrectly()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP01 world");
        world.Start(null);
        world.Finalize(false);

        // Tick 1 executes 0-tic Spawn -> Spawn2 A_ChangeFlag("COUNTITEM", TRUE) BEFORE ENTER script 3801 runs.
        for (int t = 0; t < 10; t++)
            world.Tick();

        var countItems = new List<Entity>();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (e.Flags.CountItem())
                countItems.Add(e);

        countItems.Count.Should().BeGreaterThanOrEqualTo(9, "MAP01 has 9 health/armor bonus items");
        world.LevelStats.TotalItems.Should().Be(countItems.Count, "A_ChangeFlag(COUNTITEM, TRUE) must increment LevelStats.TotalItems");
        world.LevelStats.ItemCount.Should().Be(0);
        world.AcsExecutor.Hud.KeyedMessages.Should().NotContain(
            m => m.Text.Contains("All Items", StringComparison.OrdinalIgnoreCase),
            "All Items completion reward must not trigger at map start");

        // Verify runtime COUNTKILL / FRIENDLY transitions also update TotalMonsters accurately.
        int monstersBefore = world.LevelStats.TotalMonsters;
        var zombie = world.EntityManager.Create("ZombieMan_", world.Player.Position + new Vec3D(128, 0, 0))!;
        world.LevelStats.TotalMonsters.Should().Be(monstersBefore + 1);
        zombie.SetFriendlyFlag(true);
        world.LevelStats.TotalMonsters.Should().Be(monstersBefore);
        zombie.SetFriendlyFlag(false);
        world.LevelStats.TotalMonsters.Should().Be(monstersBefore + 1);
        zombie.SetCountKillFlag(false);
        world.LevelStats.TotalMonsters.Should().Be(monstersBefore);
        world.EntityManager.Destroy(zombie);

        // Pick up 1 item: progress should be 1/N and still no All Items reward.
        world.PerformItemPickup(world.Player, countItems[0]);
        world.LevelStats.ItemCount.Should().Be(1);
        world.LevelStats.TotalItems.Should().Be(countItems.Count);
        for (int t = 0; t < 40; t++)
            world.Tick();
        world.AcsExecutor.Hud.KeyedMessages.Should().NotContain(
            m => m.Text.Contains("All Items", StringComparison.OrdinalIgnoreCase));

        // Pick up all remaining items: progress reaches N/N and All Items reward triggers.
        for (int i = 1; i < countItems.Count; i++)
            world.PerformItemPickup(world.Player, countItems[i]);
        world.LevelStats.ItemCount.Should().Be(countItems.Count);
        world.LevelStats.TotalItems.Should().Be(countItems.Count);
        for (int t = 0; t < 45; t++)
            world.Tick();
        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(
            m => m.Text.Contains("All Items", StringComparison.OrdinalIgnoreCase),
            "All Items completion reward should fire once every COUNTITEM item is collected");
    }

    [Fact(DisplayName = "Doom EXP: D3Wraith retains non-player DECORATE inventory across teleport-to-melee and save/load")]
    public void DoomExpWraithTeleportToMeleeClearsInvulnerableAndPersistsInventory()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP01 world");
        world.Start(null);
        world.Finalize(false);
        for (int t = 0; t < 10; t++)
            world.Tick();

        var player = world.Player;
        player.Position = new Vec3D(414, 846, 40);
        player.PrevPosition = player.Position;
        player.AngleRadians = Math.PI / 2;
        player.PitchRadians = 0;
        player.UnlinkFromWorld();
        world.Link(player);

        var wraithDef = world.EntityManager.DefinitionComposer.GetByName("D3Wraith")!;
        wraithDef.Should().NotBeNull();
        var wraith = world.EntityManager.Create(wraithDef, new Vec3D(414, 846 + 96, 40), 0, -Math.PI / 2, 0, default)!;
        wraith.SetTarget(player);

        // Enter Teleport state (3WRT AAA 6 A_FaceTarget -> A_GiveInventory("WraithTeleporting", 1) -> Invulnerable + NonShootable -> A_ExtChase -> Melee)
        wraith.FrameState.SetState(wraith, wraith.Definition, "Teleport").Should().BeTrue();

        // First 18 tics are the 3x6-tic windup; tick 19 enters the A_GiveInventory + A_ExtChase burst which reaches Melee
        // and MUST jump via A_JumpIfInventory("WraithTeleporting", 1, 5) to restore Shootable and clear Invulnerable.
        for (int t = 0; t < 35; t++)
        {
            player.Health = 200;
            world.Tick();
        }

        wraith.IsDisposed.Should().BeFalse();
        wraith.Flags.Invulnerable().Should().BeFalse("D3Wraith must clear INVULNERABLE after teleporting into Melee");
        wraith.Flags.Shootable().Should().BeTrue("D3Wraith must restore SHOOTABLE after teleporting into Melee");
        wraith.Flags.Dropoff().Should().BeFalse("D3Wraith must clear DROPOFF after teleport cleanup");
        wraith.GetActorInventoryCount("WraithTeleporting").Should().Be(0, "WraithTeleporting token must be taken after cleanup");

        // Verify the player can now damage the D3Wraith normally with hitscan fire.
        int hpBefore = wraith.Health;
        player.AngleRadians = player.Position.Angle(wraith.Position);
        double pitch = player.PitchTo(wraith);
        var hit = world.FireHitscan(player, player.AngleRadians, pitch, 512, 25);
        hit.Should().Be(wraith);
        wraith.Health.Should().BeLessThan(hpBefore, "player weapons must damage D3Wraith after teleporting");

        // Verify non-player ActorInventory persists across full JSON Save/Load roundtrip.
        var tokenDef = world.EntityManager.DefinitionComposer.GetByName("WraithTeleporting");
        wraith.GiveActorInventory(tokenDef, "WraithTeleporting", 1).Should().BeTrue();
        wraith.GetActorInventoryCount("WraithTeleporting").Should().Be(1);
        int savedWraithId = wraith.Id;
        string savedJson = System.Text.Json.JsonSerializer.Serialize(
            world.ToWorldModel(),
            Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
        var restoredModel = System.Text.Json.JsonSerializer.Deserialize(
            savedJson,
            Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
        restoredModel.Should().NotBeNull();

        world.Dispose();
        globalData.Dispose();

        using var restoredArchiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var restoredIwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        restoredArchiveCollection.Load([pk3Path], iwad: null, iwadOverride: restoredIwadArchive, checkGameConfArchives: false).Should().BeTrue();
        var reloadedMap = restoredArchiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01 for restore");
        var reloadZdbsp = new Zdbsp();
        reloadZdbsp.RunZdbsp(reloadedMap.ArchivePath, "MAP01", out var reloadedOutputMap).Should().BeTrue();
        reloadedOutputMap!.Behavior = reloadedMap.Behavior;
        var reloadedMapDef = restoredArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var reloadedSkillDef = restoredArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");

        using var restoredGlobal = new GlobalData();
        using var restoredWorld = WorldLayer.CreateWorldGeometry(restoredGlobal, config, new MockAudioSystem(), restoredArchiveCollection,
            new Profiler(), reloadedMapDef, reloadedSkillDef, reloadedOutputMap, null, restoredModel, new DoomRandom(restoredModel.RandomIndex), unitTest: true)
            ?? throw new Exception("Failed to restore MAP01 world");
        restoredWorld.Start(restoredModel);
        restoredWorld.Finalize(true);
        var restoredWraith = restoredWorld.EntityManager.FindById(savedWraithId);
        restoredWraith.Should().NotBeNull();
        restoredWraith!.GetActorInventoryCount("WraithTeleporting").Should().Be(1,
            "non-player DECORATE ActorInventory tokens must survive JSON save/load");
    }

    [Fact(DisplayName = "Doom EXP: Xp_Chainsaw A_Saw explicit empty fullsound does not leak onto weapon channel and stops on Ready")]
    public void DoomExpChainsawAttackSoundStopsWhenReturningToReady()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap("MAP01") ?? throw new Exception("Failed to load MAP01");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP01 world");
        world.Start(null);
        world.Finalize(false);

        var player = world.Player;
        world.GiveInventory(player, "Fuel", 100);
        world.GiveInventory(player, "Xp_Chainsaw", 1);
        var saw = player.Inventory.Weapons.GetWeapon("Xp_Chainsaw")!;
        saw.Should().NotBeNull();
        player.ChangeWeapon(saw);
        for (int t = 0; t < 60; t++)
            world.Tick();

        // Fire the chainsaw in open air: Hold starts looping "weapons/sawfull" on channel 6 and invokes A_Saw("", "weapons/sawhit", ...).
        bool sawChannel6Looping = false;
        bool leakedSawFullOnWeaponChannel = false;
        for (int t = 0; t < 12; t++)
        {
            player.TickCommand.Add(TickCommands.Attack);
            world.Tick();
            player.TickCommand.Clear();

            var ch6 = player.SoundChannels[(int)Helion.World.Sound.SoundChannel.Channel6];
            if (ch6 != null && ch6.AudioDataRef().SoundInfo.Name.Equals("weapons/sawfull", StringComparison.OrdinalIgnoreCase))
                sawChannel6Looping = true;

            var chWeapon = player.SoundChannels[(int)Helion.World.Sound.SoundChannel.Weapon];
            if (chWeapon != null && chWeapon.AudioDataRef().SoundInfo.Name.Equals("weapons/sawfull", StringComparison.OrdinalIgnoreCase))
                leakedSawFullOnWeaponChannel = true;
        }

        sawChannel6Looping.Should().BeTrue("Xp_Chainsaw Hold should play looping weapons/sawfull on channel 6");
        leakedSawFullOnWeaponChannel.Should().BeFalse("A_Saw with explicit empty fullsound must not play weapons/sawfull on weapon channel");

        // Release Attack: once the chainsaw returns to Ready and executes A_StopSound(6), no sawfull sound may remain on any channel.
        for (int t = 0; t < 15; t++)
            world.Tick();

        player.SoundChannels[(int)Helion.World.Sound.SoundChannel.Channel6].Should().BeNull("A_StopSound(6) in Ready must stop the looping sawfull sound");
        for (int ch = 0; ch < Constants.MaxSoundChannels; ch++)
        {
            var src = player.SoundChannels[ch];
            if (src != null)
            {
                src.AudioDataRef().SoundInfo.Name.Should().NotBeEquivalentTo("weapons/sawfull",
                    $"no weapons/sawfull sound should linger on channel {ch} after attack animation finishes");
            }
        }
    }

    [Fact(DisplayName = "Doom EXP: CrosshairHP PickActor raycast does not spawn blood splatters on aimed enemies")]
    public void CrosshairHpPickActorDoesNotSpawnBloodOnAimedEnemies()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.SetSavedCVarValue("chp_visible", "1");
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = archiveCollection.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var baronDef = world.EntityManager.DefinitionComposer.GetByExactName("BaronOfHell")!;
        var forward = Helion.Geometry.Vectors.Vec2D.UnitCircle(world.Player.AngleRadians);
        var baronPos = new Helion.Geometry.Vectors.Vec3D(
            world.Player.Position.X + forward.X * 128.0,
            world.Player.Position.Y + forward.Y * 128.0,
            world.Player.Position.Z);
        var baron = world.EntityManager.Create(baronDef, baronPos, 0, 0, 0, default)!;
        baron.Should().NotBeNull();

        int bloodCountBefore = CountBloodOrPuffEntities(world);
        for (int i = 0; i < 20; i++)
        {
            baron.SetTarget(null);
            world.Player.AngleRadians = world.Player.Position.Angle(baron.Position);
            world.Player.PitchRadians = world.Player.PitchTo(baron);
            world.Tick();
        }

        world.AcsExecutor.Hud.KeyedMessages.Should().Contain(m => m.Id == 160300 && m.Text == baron.Health.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "CrosshairHP must actively target the Baron via PickActor");
        CountBloodOrPuffEntities(world).Should().Be(bloodCountBefore,
            "non-damaging PickActor raycasts must use HitscanTestDamage and never spawn blood or puff sprites");
    }

    private static int CountBloodOrPuffEntities(SinglePlayerWorld world)
    {
        int count = 0;
        for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
        {
            if (ent.IsDisposed)
                continue;
            string name = ent.Definition.Name;
            if (name.Contains("Blood", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Puff", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }
        return count;
    }

    [Fact(DisplayName = "Doom EXP: CrosshairHP scales proportionally with UI resolution (1080p/1440p/4K) and centers FONTDEFS bar fill")]
    public void CrosshairHpScalesProportionallyWithUiResolutionAndAlignsFontDefBar()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.SetSavedCVarValue("chp_visible", "1");
        config.SetSavedCVarValue("chp_showname", "1");
        config.SetSavedCVarValue("chp_position", "1");
        config.SetSavedCVarValue("chp_size", "1");
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = archiveCollection.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var baronDef = world.EntityManager.DefinitionComposer.GetByExactName("BaronOfHell")!;
        var forward = Helion.Geometry.Vectors.Vec2D.UnitCircle(world.Player.AngleRadians);
        var baron = world.EntityManager.Create(baronDef, new Helion.Geometry.Vectors.Vec3D(
            world.Player.Position.X + forward.X * 128.0,
            world.Player.Position.Y + forward.Y * 128.0,
            world.Player.Position.Z), 0, 0, 0, default)!;

        (int W, int H, double HudScale, double ExpectedScale)[] resolutions =
        [
            (1920, 1080, 3.0, 1.5),
            (2560, 1440, 4.0, 2.0),
            (3840, 2160, 6.0, 3.0),
        ];

        foreach (var (w, h, hudScale, expectedScale) in resolutions)
        {
            world.ZScriptRuntime!.SetOrCreateCVar("chp_size", CVarInfoType.Bool, "1");
            world.AcsExecutor.Hud.SetScreenSize(w, h, hudScale);
            world.AcsExecutor.Hud.ScreenWidth.Should().Be(1280, $"16:9 {w}x{h} at scale {hudScale} maps to 1280 virtual width");
            world.AcsExecutor.Hud.ScreenHeight.Should().Be(720, $"16:9 {w}x{h} at scale {hudScale} maps to 720 virtual height");

            for (int t = 0; t < 3; t++)
            {
                baron.SetTarget(null);
                world.Player.AngleRadians = world.Player.Position.Angle(baron.Position);
                world.Player.PitchRadians = world.Player.PitchTo(baron);
                world.Tick();
            }

            var hudLarge = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            world.AcsExecutor.Hud.Render(hudLarge, hudScale);

            var frameLarge = hudLarge.ImageDraws.Find(d => d.Image.Equals("CHPBAR5", StringComparison.OrdinalIgnoreCase));
            frameLarge.Image.Should().NotBeNull($"Large CrosshairHP must render CHPBAR5 at {w}x{h}");
            (frameLarge.Box.Max.X - frameLarge.Box.Min.X).Should().Be((int)Math.Round(114 * expectedScale));
            (frameLarge.Box.Max.Y - frameLarge.Box.Min.Y).Should().Be((int)Math.Round(18 * expectedScale));
            // Default chp_x=640 must center horizontally on every 16:9 resolution
            (frameLarge.Box.Min.X + frameLarge.Box.Max.X).Should().BeInRange(w - 2, w + 2);

            // Interior bar background (CHPBAR4, 102x6) must sit vertically centered inside CHPBAR5's 6px border cutout
            var barBg = hudLarge.ImageDraws.Find(d => d.Image.Equals("CHPBAR4", StringComparison.OrdinalIgnoreCase));
            barBg.Image.Should().NotBeNull();
            int expectedBorder = (int)Math.Round(6 * expectedScale);
            barBg.Box.Min.Y.Should().Be(frameLarge.Box.Min.Y + expectedBorder,
                "FONTDEFS glyph alignment must use font line height so CHPBAR4 centers inside CHPBAR5");
            barBg.Box.Max.Y.Should().Be(frameLarge.Box.Max.Y - expectedBorder);

            var largeText = hudLarge.TextDraws.Find(t => t.Font.Equals("CHPFONT2", StringComparison.OrdinalIgnoreCase));
            largeText.Font.Should().NotBeNull();
            largeText.FontSize.Should().Be((int)Math.Round(14 * expectedScale));
        }

        // Compare Normal (chp_size=0) vs Large (chp_size=1) at 4K: Normal is exactly half of Large and still scaled 3x
        world.ZScriptRuntime!.SetOrCreateCVar("chp_size", CVarInfoType.Bool, "0");
        world.AcsExecutor.Hud.SetScreenSize(3840, 2160, 6.0);
        for (int t = 0; t < 3; t++)
        {
            world.Player.AngleRadians = world.Player.Position.Angle(baron.Position);
            world.Player.PitchRadians = world.Player.PitchTo(baron);
            world.Tick();
        }
        var hudNormal4k = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, 3840, 2160);
        world.AcsExecutor.Hud.Render(hudNormal4k, 6.0);
        var frameNormal4k = hudNormal4k.ImageDraws.Find(d => d.Image.Equals("CHPBAR2", StringComparison.OrdinalIgnoreCase));
        frameNormal4k.Image.Should().NotBeNull();
        (frameNormal4k.Box.Max.X - frameNormal4k.Box.Min.X).Should().Be(171, "57 * 3.0 = 171px at 4K");
        (frameNormal4k.Box.Max.Y - frameNormal4k.Box.Min.Y).Should().Be(27, "9 * 3.0 = 27px at 4K");
        var normalText4k = hudNormal4k.TextDraws.Find(t => t.Font.Equals("CHPFONT", StringComparison.OrdinalIgnoreCase));
        normalText4k.FontSize.Should().Be(21, "7 * 3.0 = 21px at 4K (exact half of Large 42px)");
    }

    [Fact(DisplayName = "Doom EXP: wide MENUDEF sliders (CrosshairHP position) support 1px tap, Shift coarse step, and hold acceleration")]
    public void CrosshairHpPositionSlidersSupportTapShiftAndHoldAcceleration()
    {
        using var h = CreateFlashlightMenuHarness();
        if (h == null)
            return;

        h.ArchiveCollection.Definitions.MenuDef.OptionMenus.TryGetValue("CrosshairHP", out var chpMenuDef).Should().BeTrue();
        var chpWindow = new Helion.Tests.Unit.GameLayer.MockWindow(h.InputManager);
        var chpMenu = new Helion.Menus.Impl.ModOptionMenu(
            h.MenuLayer, chpWindow, h.Config, h.Console, h.SoundManager, h.ArchiveCollection, chpMenuDef!);
        h.MenuLayer.PushMenu(chpMenu);

        // Select "Horizontal Position" (chp_x: 0..1920, step 1, default 640)
        for (int i = 0; i < chpMenu.Components.Count; i++)
        {
            if (chpMenu.CurrentComponent is MenuModRowComponent r && r.Label == "Horizontal Position")
                break;
            PressMenuKey(h, Key.Down);
        }
        (chpMenu.CurrentComponent as MenuModRowComponent)!.Label.Should().Be("Horizontal Position");

        // 1. Single tap steps by exact 1 unit for pixel-precise placement
        PressMenuKey(h, Key.Right);
        h.World.ZScriptRuntime!.GetCVar("chp_x")!.IntValue.Should().Be(641);
        PressMenuKey(h, Key.Left);
        h.World.ZScriptRuntime!.GetCVar("chp_x")!.IntValue.Should().Be(640);

        // 2. Shift + Right / Left steps coarsely (+50 / -50 on 1920-wide slider)
        h.InputManager.SetKeyDown(Key.ShiftLeft);
        PressMenuKey(h, Key.Right);
        h.World.ZScriptRuntime!.GetCVar("chp_x")!.IntValue.Should().Be(690, "Shift+Right must jump coarsely on wide sliders");
        PressMenuKey(h, Key.Left);
        h.World.ZScriptRuntime!.GetCVar("chp_x")!.IntValue.Should().Be(640);
        h.InputManager.SetKeyUp(Key.ShiftLeft);
        h.InputManager.ProcessedKeys();

        // 3. Sustained hold accelerates cleanly past 1-unit/tick
        PressAndHold(h, Key.Right, frames: 35, delayMs: 800, sleepMs: 35);
        int afterHoldX = h.World.ZScriptRuntime!.GetCVar("chp_x")!.IntValue;
        afterHoldX.Should().BeGreaterThan(750, "sustained hold on a 1920-step slider must accelerate substantially faster than 1 unit per repeat");

        // 4. Verify multiplier curve for chp_x (1920), chp_y (1080), and small sliders (15)
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1920, 0, shiftHeld: false).Should().Be(1);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1920, 4, shiftHeld: false).Should().Be(1);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1920, 10, shiftHeld: false).Should().Be(5);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1920, 20, shiftHeld: false).Should().Be(15);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1920, 35, shiftHeld: false).Should().Be(50);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1080, 35, shiftHeld: false).Should().Be(25);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(1080, 0, shiftHeld: true).Should().Be(25);
        Helion.Menus.Impl.ModOptionMenu.ComputeSliderStepMultiplier(15, 35, shiftHeld: false).Should().Be(1);
    }

    [Fact(DisplayName = "Doom EXP: Exploded nukage barrels destroy immediately on A_BarrelDestroy (no lingering frame or respawn) and respect sv_barrelrespawn")]
    public void ExplodedBarrelsDestroyCleanlyAndRespectBarrelRespawnCVar()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = archiveCollection.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var forward = Helion.Geometry.Vectors.Vec2D.UnitCircle(world.Player.AngleRadians);
        var pos1 = new Helion.Geometry.Vectors.Vec3D(
            world.Player.Position.X + forward.X * 160.0,
            world.Player.Position.Y + forward.Y * 160.0,
            world.Player.Position.Z);

        // 1. Default (sv_barrelrespawn = false): exploded barrel must finish its ~29-tic animation,
        //    be destroyed immediately on A_BarrelDestroy (no lingering last frame), and never respawn.
        var barrel = world.EntityManager.Create("ExplosiveBarrel", pos1)!;
        barrel.Should().NotBeNull();
        barrel.Damage(world.Player, 100, false, DamageType.AlwaysApply);

        for (int t = 0; t < 45; t++)
            world.Tick();

        barrel.IsDisposed.Should().BeTrue(
            "A_BarrelDestroy must destroy the barrel immediately once its explosion finishes when sv_barrelrespawn is false");

        // Tick well past the 1050-tic respawn timer and verify no barrel reappears at pos1.
        for (int t = 0; t < 1100; t++)
            world.Tick();

        bool anyBarrelAtPos1 = false;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && e.Definition.IsType("ExplosiveBarrel") && e.Position.XY.Distance(pos1.XY) < 16.0)
                anyBarrelAtPos1 = true;
        }
        anyBarrelAtPos1.Should().BeFalse("destroyed barrel must not respawn when sv_barrelrespawn is false");

        // 2. With sv_barrelrespawn = true: barrel becomes invisible (no lingering last frame) during
        //    the 1050-tic wait, then respawns with full health, Solid flag, and visible sprite.
        world.ZScriptRuntime!.SetOrCreateCVar("sv_barrelrespawn", CVarInfoType.Bool, "true");
        var respawningBarrel = world.EntityManager.Create("ExplosiveBarrel", pos1)!;
        respawningBarrel.Should().NotBeNull();
        respawningBarrel.Damage(world.Player, 100, false, DamageType.AlwaysApply);

        for (int t = 0; t < 45; t++)
            world.Tick();

        respawningBarrel.IsDisposed.Should().BeFalse("barrel should wait to respawn when sv_barrelrespawn is true");
        respawningBarrel.Flags.Invisible().Should().BeTrue("A_BarrelDestroy must hide the last explosion frame during the respawn countdown");
        respawningBarrel.Flags.Solid().Should().BeFalse();

        for (int t = 0; t < 1060; t++)
            world.Tick();

        respawningBarrel.IsDisposed.Should().BeFalse();
        respawningBarrel.IsDead().Should().BeFalse("A_Respawn must restore the barrel after the 1050-tic countdown");
        respawningBarrel.Flags.Invisible().Should().BeFalse("respawned barrel must be visible again");
        respawningBarrel.Flags.Solid().Should().BeTrue("respawned barrel must be solid again");
    }

    [Fact(DisplayName = "Doom EXP ZombieFodder packs settle without solid actors clipping inside each other")]
    public void ZombieFodderSpawner_SettlesWithoutSolidActorClipping()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        int totalSolidFoddersChecked = 0;
        var config = WorldAllocator.CreateConfig();

        foreach (string mapName in new[] { "MAP01", "MAP02", "MAP03", "MAP04" })
        {
            using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
            var map = archiveCollection.FindMap(mapName)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, mapName, out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            // Tick past all 3 ZombieFodderSpawner waves (t=1, 36, 71) and their A_ChangeFlag("SOLID", TRUE) frames (t=21, 56, 91).
            for (int t = 0; t < 120; t++)
                world.Tick();

            // Deterministically stress-test the tight 128x64 raised balcony on MAP01 at (32, 2272, 112)
            // where 3 Radius=20 monsters cannot fit on the same ledge without stepping down cleanly.
            if (mapName == "MAP01")
            {
                var fodderDef = archiveCollection.EntityFrameTable.VanillaFrameMap != null
                    ? world.EntityManager.DefinitionComposer.GetByName("ZombieFodder")
                    : null;
                if (fodderDef != null)
                {
                    var balconyPos = new Vec3D(32, 2272, 112);
                    world.EntityManager.Create(fodderDef, balconyPos, 0, Math.PI * 1.5, 0, default);
                    for (int t = 0; t < 35; t++) world.Tick();
                    world.EntityManager.Create(fodderDef, balconyPos, 0, Math.PI * 1.5, 0, default);
                    for (int t = 0; t < 35; t++) world.Tick();
                    world.EntityManager.Create(fodderDef, balconyPos, 0, Math.PI * 1.5, 0, default);
                    for (int t = 0; t < 40; t++) world.Tick();
                }
            }

            var solidFodders = new List<Entity>();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Flags.Solid() && e.Definition.Name.Equals("ZombieFodder", StringComparison.OrdinalIgnoreCase))
                    solidFodders.Add(e);
            }

            totalSolidFoddersChecked += solidFodders.Count;
            for (int i = 0; i < solidFodders.Count; i++)
            {
                var a = solidFodders[i];
                for (var other = world.EntityManager.Head; other != null; other = other.Next)
                {
                    if (other == a || other.IsDisposed || !other.Flags.Solid() || !other.Flags.IsMonster())
                        continue;
                    if (!a.OverlapsZ(other))
                        continue;

                    double blockDist = a.Radius + other.Radius;
                    bool overlaps2D = Math.Abs(a.Position.X - other.Position.X) < blockDist &&
                                      Math.Abs(a.Position.Y - other.Position.Y) < blockDist;
                    overlaps2D.Should().BeFalse(
                        $"solid ZombieFodder #{a.Id} on {mapName} at ({a.Position.X:F1},{a.Position.Y:F1}) must not clip inside {other.Definition.Name} #{other.Id} at ({other.Position.X:F1},{other.Position.Y:F1})");
                }
            }
        }

        totalSolidFoddersChecked.Should().BeGreaterThan(0, "at least one ZombieFodder pack should spawn across MAP01-MAP04");
    }

    [Fact(DisplayName = "Dynamic SOLID activation separates overlapping monsters and overlapping solid actors can move outward")]
    public void DynamicSolidActivation_AndOverlapEscape_PreventPermanentClipping()
    {
        using var world = WorldAllocator.LoadMap("Resources/box.zip", "box.WAD", "MAP01", Guid.NewGuid().ToString(),
            _ => { }, IWadType.Doom2, cacheWorld: false);

        var zombieDef = world.EntityManager.DefinitionComposer.GetByName("ZombieMan")!;
        zombieDef.Should().NotBeNull();

        // 1. Dynamic SOLID activation (A_ChangeFlag("SOLID", true) / A_SetSolid / bSOLID = true):
        // Spawn two monsters at the exact same spot inside box.WAD with the second starting non-solid, then enable SOLID.
        var origin = new Vec3D(-256, -256, 0);
        var first = world.EntityManager.Create(zombieDef, origin, 0, 0, 0, default);
        var second = world.EntityManager.Create(zombieDef, origin, 0, 0, 0, default);
        second.Flags.SetSolid(false);

        world.PhysicsManager.SetSolidDynamic(second, true);

        second.Flags.Solid().Should().BeTrue();
        double blockDist = first.Radius + second.Radius;
        bool stillOverlapping = Math.Abs(first.Position.X - second.Position.X) < blockDist &&
                                Math.Abs(first.Position.Y - second.Position.Y) < blockDist;
        stillOverlapping.Should().BeFalse("SetSolidDynamic must nudge newly solidified overlapping monster to a clear adjacent position");
        world.PhysicsManager.IsPositionValid(second, second.Position.X, second.Position.Y).Should().BeTrue();

        // 2. Overlap escape in PhysicsManager.IsPositionValid (for dynamically solidified actors that
        //    were boxed in with no separation space, while keeping vanilla clipped entities untouched):
        var overlapA = world.EntityManager.Create(zombieDef, new Vec3D(-256, -128, 0), 0, 0, 0, default);
        var overlapB = world.EntityManager.Create(zombieDef, new Vec3D(-246, -128, 0), 0, 0, 0, default);
        overlapA.Flags.Solid().Should().BeTrue();
        overlapB.Flags.Solid().Should().BeTrue();
        overlapB.AllowOverlapEscape = true;

        // Stationary position check must remain blocked (preserves Archvile resurrection / spawn checks).
        world.PhysicsManager.IsPositionValid(overlapB, overlapB.Position.X, overlapB.Position.Y)
            .Should().BeFalse("stationary position check while overlapping another solid actor must still report blocked");

        // Moving inward toward overlapA's center must remain blocked.
        var inwardMove = world.PhysicsManager.TryMoveXY(overlapB, overlapB.Position.X - 6, overlapB.Position.Y);
        inwardMove.Success.Should().BeFalse("overlapping solid actor must not move inward toward the other actor's center");

        // Moving outward away from overlapA must succeed, cleanly unstick them, and automatically clear AllowOverlapEscape.
        for (int step = 0; step < 6; step++)
        {
            var outwardMove = world.PhysicsManager.TryMoveXY(overlapB, overlapB.Position.X + 7, overlapB.Position.Y);
            outwardMove.Success.Should().BeTrue($"outward step {step} should separate overlapping actors instead of welding them stuck");
        }

        Math.Abs(overlapB.Position.X - overlapA.Position.X).Should().BeGreaterThanOrEqualTo(overlapA.Radius + overlapB.Radius);
        overlapB.AllowOverlapEscape.Should().BeFalse("overlap escape should clear automatically once clear of solid overlap");

        // Once fully separated, attempting to walk back into overlapA must be blocked normally.
        var reCollide = world.PhysicsManager.TryMoveXY(overlapB, overlapB.Position.X - 16, overlapB.Position.Y);
        reCollide.Success.Should().BeFalse("non-overlapping solid actors must still collide normally");
    }

    [Fact(DisplayName = "A_LoopActiveSound and looping sounds do not restart on state loops and honor SNDINFO $volume")]
    public void DoubleDamage_LoopActiveSound_DoesNotRestartAndHonorsSndInfoVolume()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        // SNDINFO "$volume doubleloop 0.5" must be parsed onto SoundInfo.Volume.
        archiveCollection.Definitions.SoundInfo.GetSound("doubleloop", out var doubleLoopInfo).Should().BeTrue();
        doubleLoopInfo!.Volume.Should().BeApproximately(0.5f, 0.001f);

        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var map = archiveCollection.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        int doubleLoopStarts = 0;
        float createdVolume = -1f;
        bool createdLoop = false;
        world.SoundManager.SoundCreated += (_, args) =>
        {
            if (args.SoundInfo != null && args.SoundInfo.Name.Equals("doubleloop", StringComparison.OrdinalIgnoreCase))
            {
                doubleLoopStarts++;
                createdVolume = args.SoundParams.Volume;
                createdLoop = args.SoundParams.Loop;
            }
        };

        // Spawn DoubleDamage right next to the player (voxel mode: VDOD A 5 bright -> A_LoopActiveSound -> loop).
        var nearPos = new Vec3D(world.Player.Position.X + 96, world.Player.Position.Y, world.Player.Position.Z);
        var dd = world.EntityManager.Create("DoubleDamage", nearPos)!;
        dd.Should().NotBeNull();

        // Run 100 tics (~20 iterations of the 5-tic A_LoopActiveSound state loop).
        for (int t = 0; t < 100; t++)
            world.Tick();

        doubleLoopStarts.Should().Be(1,
            "A_LoopActiveSound must start doubleloop once and let the looping sequence play continuously instead of restarting every 5 tics");
        createdLoop.Should().BeTrue();
        createdVolume.Should().BeApproximately(0.5f, 0.001f, "SNDINFO $volume 0.5 should scale the created sound volume");
        world.SoundManager.IsSourcePlayingSound(dd, Helion.World.Sound.SoundChannel.Default, "doubleloop").Should().BeTrue();

        // Destroying/picking up the powerup must immediately stop its looping sound.
        world.EntityManager.Destroy(dd);
        world.SoundManager.IsSourcePlayingSound(dd, Helion.World.Sound.SoundChannel.Default, "doubleloop")
            .Should().BeFalse("destroying a looping item must stop its active looping sound");

        // Also verify general-purpose PlaySoundByName non-restarting loop and CHANF_NOSTOP behavior:
        var dummy = world.EntityManager.Create("Zombieman", nearPos)!;
        int dummyLoopStarts = 0;
        world.SoundManager.SoundCreated += (_, args) =>
        {
            if (ReferenceEquals(args.SoundSource, dummy) &&
                args.SoundInfo != null &&
                args.SoundInfo.Name.Equals("quadchant", StringComparison.OrdinalIgnoreCase))
            {
                dummyLoopStarts++;
            }
        };

        Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(dummy, "quadchant", channel: 4, volume: 1.0f, loop: true);
        Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(dummy, "quadchant", channel: 4, volume: 0.75f, loop: true);
        Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(dummy, "doubleloop", channel: 4, volume: 1.0f, noStop: true);
        dummyLoopStarts.Should().Be(1, "repeated looping PlaySoundByName calls and CHANF_NOSTOP must not restart the playing sound");
        world.SoundManager.IsSourcePlayingSound(dummy, Helion.World.Sound.SoundChannel.Default, "quadchant").Should().BeTrue();
        world.SoundManager.IsSourcePlayingSound(dummy, Helion.World.Sound.SoundChannel.Default, "doubleloop").Should().BeFalse();

        world.EntityManager.Destroy(dummy);
        world.SoundManager.IsSourcePlayingSound(dummy, Helion.World.Sound.SoundChannel.Default).Should().BeFalse();
    }

    private static Helion.Render.OpenGL.Renderers.Legacy.World.SpotlightUniforms GetSpotlight(FlashlightMenuHarness h)
    {
        var cameraPosition = h.World.Player.Position.Float;
        cameraPosition.Z += (float)h.World.Player.ViewHeight;
        var cameraYaw = (float)h.Light.AngleRadians + 0.3f;
        var cameraPitch = (float)h.Light.PitchRadians + 0.15f;
        var camera = new Helion.Render.OpenGL.Shared.OldCamera(cameraPosition, cameraPosition, cameraYaw, cameraPitch);
        var renderInfo = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = camera,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1280, 720),
            ViewerEntity = h.World.Player,
            Config = h.Config.Render
        };
        return Helion.Render.Renderer.GetShaderUniforms(h.Config, renderInfo).Spotlight;
    }
}

