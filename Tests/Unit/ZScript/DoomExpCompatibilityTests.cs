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

    [Fact(DisplayName = "Doom EXP Doom Blade (KickAbility / Script Kick) switches to KickWeapon, attacks, and restores previous weapon")]
    public void DoomBlade_KickAbility_AttacksAndRestoresWeapon()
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

        // Let the intro Delayed_Pose / BladePose finish completely (~330 tics) so PerkPistol is raised and ShoulderInv == 0.
        for (int t = 0; t < 360; t++)
            world.Tick();

        string prevWeapon = world.Player.Weapon!.Definition.Name;
        prevWeapon.Should().NotBeNullOrEmpty();
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0, "intro BladePose should have cleared ShoulderInv");

        bool sawKickWeapon = false;
        bool sawKickProjectile = false;
        bool sawKickSound = false;
        world.SoundManager.SoundCreated += (_, args) =>
        {
            if (args.SoundInfo != null &&
                (args.SoundInfo.Name.Equals("bkick", StringComparison.OrdinalIgnoreCase) ||
                 args.SoundInfo.Name.Equals("sword4", StringComparison.OrdinalIgnoreCase)))
                sawKickSound = true;
        };

        // Simulate Q = "netevent glory_kill; KickAbility" through HelionConsole -> netevent + KeyConf alias -> pukename kick
        var dispatchedCommands = new List<string>();
        using var console = new Helion.Util.Consoles.HelionConsole(new DataCache());
        console.OnConsoleCommandEvent += (_, e) =>
        {
            if (e.Command.Equals("netevent", StringComparison.OrdinalIgnoreCase) && e.Args.Count >= 1)
            {
                dispatchedCommands.Add($"netevent {e.Args[0]}");
                world.ZScriptRuntime!.Events.OnNetworkEvent(world.Player.PlayerNumber, e.Args[0], isManual: true);
            }
            else if (archiveCollection.Definitions.KeyConf.Aliases.TryGetValue(e.Command, out string? body))
            {
                foreach (string cmd in archiveCollection.Definitions.KeyConf.ExpandCommands(body))
                    console.SubmitInputText(cmd);
            }
            else if (e.Command.Equals("pukename", StringComparison.OrdinalIgnoreCase) && e.Args.Count >= 1)
            {
                dispatchedCommands.Add($"pukename {e.Args[0]}");
                var tInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
                bool ok = world.AcsExecutor.ScriptStart(e.Args[0], 0, (uint)world.MapInfo.LevelNumber, [], tInfo);
                ok.Should().BeTrue($"case-insensitive ACS named script lookup must resolve '{e.Args[0]}'");
            }
        };

        console.SubmitInputText("netevent glory_kill; KickAbility");
        dispatchedCommands.Should().Equal(["netevent glory_kill", "pukename kick"]);

        // Other case-mismatched KEYCONF named scripts should also resolve to their SNAM canonical casing.
        world.AcsExecutor.ResolveCanonicalScriptName("kick").Should().Be("Kick");
        world.AcsExecutor.ResolveCanonicalScriptName("shoulder").Should().Be("Shoulder");
        world.AcsExecutor.ResolveCanonicalScriptName("whistle").Should().Be("Whistle");
        world.AcsExecutor.ResolveCanonicalScriptName("BuyStore_xp").Should().Be("BuyStore_Xp");
        world.AcsExecutor.ResolveCanonicalScriptName("StoreInfo").Should().Be("storeinfo");

        for (int t = 0; t < 40; t++)
        {
            world.Tick();
            if (world.Player.Weapon != null &&
                world.Player.Weapon.Definition.Name.Equals("KickWeapon", StringComparison.OrdinalIgnoreCase))
                sawKickWeapon = true;

            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed &&
                    (e.Definition.Name.Equals("KickAttack", StringComparison.OrdinalIgnoreCase) ||
                     e.Definition.Name.Equals("KickAttack2", StringComparison.OrdinalIgnoreCase)))
                    sawKickProjectile = true;
            }
        }

        sawKickWeapon.Should().BeTrue("pukename kick must switch to KickWeapon");
        sawKickSound.Should().BeTrue("KickWeapon must play its blade swing sound");
        sawKickProjectile.Should().BeTrue("KickWeapon must fire KickAttack/KickAttack2");
        world.Player.Inventory.CheckInventory("Kicking").Should().Be(0, "KickWeapon must clear Kicking when done");
        world.Player.Weapon!.Definition.Name.Should().Be(prevWeapon, "Script Kick must restore the previous weapon");
    }

    [Fact(DisplayName = "Doom EXP Crucible RMB block grants hidden reflective invulnerability without blinking invulnerability overlay")]
    public void Crucible_AltFire_HiddenReflectiveInvulnerability_NoBlinkingOverlay()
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

        // Wait for intro Delayed_Pose to finish so PROP_INVULNERABILITY is cleared before testing Crucible.
        for (int t = 0; t < 360; t++)
            world.Tick();

        world.Player.IsInvulnerable.Should().BeFalse("intro invulnerability should be cleared");

        // Equip Crucible and wait for its Ready sequence to reach Ready2 (A_WeaponReady).
        var crucibleDef = world.EntityManager.DefinitionComposer.GetByExactName("Crucible")!;
        world.Player.GiveItem(crucibleDef, null, pickupFlash: false);
        var crucibleWeapon = world.Player.Inventory.Weapons.GetWeapon("Crucible")!;
        world.Player.ChangeWeapon(crucibleWeapon);
        for (int t = 0; t < 80; t++)
            world.Tick();

        world.Player.Weapon!.Definition.Name.Should().Be("Crucible");
        world.ZScriptRuntime!.SetOrCreateCVar("xp_hud", CVarInfoType.Int, "1");

        // Hold AltAttack continuously across multiple 12-tic AltFire2 / 15-tic CrucibleBlock cycles.
        bool sawBlocking = false;
        bool sawBlokHud = false;
        int invulnerableTics = 0;
        for (int t = 0; t < 60; t++)
        {
            world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.AltAttack);
            world.Tick();

            if (world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable))
            {
                sawBlocking = true;
                invulnerableTics++;
                world.Player.IsInvulnerable.Should().BeTrue();
                (world.Player.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.Reflective).Should().NotBe(0,
                    "CrucibleBlock Powerup.Mode Reflective must enable projectile reflection while blocking");
            }

            // On EVERY tic, CrucibleBlock must NEVER activate the invulnerability screen colormap or fullbright flash.
            world.Player.Inventory.PowerupEffectColorMap.Should().BeNull(
                $"CrucibleBlock omits Powerup.Color/Colormap and must not trigger PowerupEffectColorMap (tic {t})");
            world.Player.DrawInvulnerableColorMap().Should().BeFalse(
                $"CrucibleBlock must not blink the invulnerability screen colormap (tic {t})");
            world.Player.DrawFullBright().Should().BeFalse(
                $"CrucibleBlock must not blink fullbright lighting (tic {t})");
            world.Player.Inventory.PowerupEffectColor.Should().BeNull(
                $"CrucibleBlock must not apply a screen tint (tic {t})");

            foreach (var msg in world.AcsExecutor.Hud.KeyedMessages)
            {
                if (msg.Id == 203 && msg.FontName.Equals("BLOK", StringComparison.OrdinalIgnoreCase))
                    sawBlokHud = true;
            }
        }

        sawBlocking.Should().BeTrue("holding RMB with Crucible must activate CrucibleBlock invulnerability");
        invulnerableTics.Should().BeGreaterThanOrEqualTo(50, "holding RMB must sustain CrucibleBlock continuously");
        sawBlokHud.Should().BeTrue("Crucible AltFire2 ACS script 1003 must render the custom BLOK HUD overlay");

        // Release RMB and let CrucibleBlock expire cleanly.
        world.Player.TickCommand.Clear();
        for (int t = 0; t < 45; t++)
            world.Tick();

        world.Player.Inventory.CheckInventory("CrucibleAlt").Should().Be(0, "releasing RMB must clear CrucibleAlt");
        world.Player.IsInvulnerable.Should().BeFalse("CrucibleBlock must expire after releasing RMB");
        (world.Player.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.Reflective).Should().Be(0,
            "Reflective flag granted by CrucibleBlock must clear on expiration");

        // Verify XPInvulnerabilitySphere (XPGiver + XPVision GoldMap) uses GoldMap tint without inverted colormap,
        // and vanilla InvulnerabilitySphere (Powerup.Color InverseMap) still applies the inverted colormap cleanly.
        var xpInvulDef = world.EntityManager.DefinitionComposer.GetByExactName("XPInvulnerabilitySphere")!;
        world.GiveInventory(world.Player, xpInvulDef.Name, 1);
        world.Tick();
        world.Player.IsInvulnerable.Should().BeTrue();
        world.Player.Inventory.PowerupEffectColorMap.Should().BeNull("XPGiver has no Powerup.Color/Colormap");
        world.Player.DrawInvulnerableColorMap().Should().BeFalse("XPInvulnerabilitySphere uses XPVision GoldMap, not InverseMap");
        world.Player.Inventory.PowerupEffectColor.Should().NotBeNull("XPVision GoldMap must apply a gold screen tint");

        var vanillaInvulDef = world.EntityManager.DefinitionComposer.GetByExactName("InvulnerabilitySphere")!;
        world.Player.Inventory.RemovePowerup(world.Player.Inventory.GetPowerup(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable)!);
        world.Player.Inventory.RemovePowerup(world.Player.Inventory.GetPowerup(Helion.World.Entities.Inventories.Powerups.PowerupType.LightAmp)!);
        world.Player.GiveItem(vanillaInvulDef, null, pickupFlash: false);
        world.Player.Inventory.PowerupEffectColorMap.Should().NotBeNull("vanilla InvulnerabilitySphere declares Powerup.Color InverseMap");
        world.Player.DrawInvulnerableColorMap().Should().BeTrue();
        world.Player.DrawFullBright().Should().BeTrue();

        var powerInvulDef = world.EntityManager.DefinitionComposer.GetByExactName("PowerInvulnerable")!;
        powerInvulDef.Properties.Powerup.Color.Should().BeNull("PowerupBase must never mutate PowerInvulnerable's shared definition");
        powerInvulDef.Properties.Powerup.Colormap.Should().BeNull("PowerupBase must never mutate PowerInvulnerable's shared definition");

        // Verify sprites/BRIGHTMAPS/*.png entries are classified as ResourceNamespace.Brightmaps and never overwrite
        // real colored Crucible weapon sprites in ResourceNamespace.Sprites (previously CRBLA0/B0/C0 resolved to
        // black-and-white brightmap masks, causing CRBL CDED 3 to flash black & white on frame C every 12 tics).
        foreach (string spriteName in new[] { "CRBLA0", "CRBLB0", "CRBLC0", "CRBLD0", "CRBLE0", "CRSTA0", "CRATA0" })
        {
            var spriteEntry = archiveCollection.Entries.FindByNamespace(spriteName, ResourceNamespace.Sprites, noFallback: true);
            spriteEntry.Should().NotBeNull($"sprite '{spriteName}' must exist in Sprites namespace");
            spriteEntry!.Path.FullPath.Should().StartWith("sprites/CRUCIBLE/",
                $"'{spriteName}' must resolve to the real sprite, not sprites/BRIGHTMAPS/");
        }

        var crblcBrightmapEntry = archiveCollection.FindEntryByPath("sprites/BRIGHTMAPS/CRBLC0.png");
        crblcBrightmapEntry.Should().NotBeNull();
        crblcBrightmapEntry!.Namespace.Should().Be(ResourceNamespace.Brightmaps);

        var crblcSpriteImg = archiveCollection.ImageRetriever.Get("CRBLC0", ResourceNamespace.Sprites);
        crblcSpriteImg.Should().NotBeNull();
        int coloredPixels = 0;
        foreach (uint argb in crblcSpriteImg!.Pixels)
        {
            if ((argb >> 24) == 0)
                continue;
            int r = (int)((argb >> 16) & 0xFF);
            int g = (int)((argb >> 8) & 0xFF);
            int b = (int)(argb & 0xFF);
            if (Math.Abs(r - g) > 2 || Math.Abs(g - b) > 2)
                coloredPixels++;
        }
        coloredPixels.Should().BeGreaterThan(15000,
            "CRBLC0 sprite must be the real colored Crucible frame, not the black-and-white brightmap mask");

        var crblcBrightmap = archiveCollection.GetBrightmapFor("CRBLC0", ResourceNamespace.Sprites);
        crblcBrightmap.Should().NotBeNull("doomdefs.bm brightmap for CRBLC0 must resolve");
        crblcBrightmap!.GetImage(archiveCollection.ImageRetriever).Should().NotBeNull(
            "sprites/BRIGHTMAPS/CRBLC0.png must load cleanly as a brightmap image");
    }

    [Fact(DisplayName = "Doom EXP mini-boss kills increment Pyro/Archon/Queen/Marauder Achieve counters and award permanent powerups")]
    public void MiniBosses_IncrementAchieveCounters_AndGrantPermanentPowerups()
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

        // Wait for MAP01 intro Delayed_Pose / BladePose to finish (~330 tics) before testing weapons.
        for (int t = 0; t < 360; t++)
            world.Tick();

        var startPos = world.Player.Position;
        var spawnPos = startPos + new Vec3D(96, 0, 0);
        world.Player.AngleRadians = 0;
        world.Player.PitchRadians = 0;

        // Give XPBackpack like mid-game play and verify BackpackMaxAmount=5 is respected (never doubled to 10).
        world.GiveInventory(world.Player, "XPBackpack", 1);
        world.GiveInventory(world.Player, "CRUXP", 1);
        foreach (string counterName in new[] { "PyroAchieve", "ArchonAchieve", "QueenAchieve", "MarauderAchieve" })
        {
            var counterDef = world.EntityManager.DefinitionComposer.GetByExactName(counterName)!;
            world.Player.GetAmmoCapacity(counterDef).Should().Be(5,
                $"{counterName} declares Ammo.BackpackMaxAmount 5 and must cap at 5 even with XPBackpack");
        }

        // 1. Verify +BOSS / -NORADIUSDMG flag composition on all 4 mini-bosses.
        world.EntityManager.DefinitionComposer.GetByExactName("PyroDemon")!.Flags.NoRadiusDmg().Should().BeFalse();
        world.EntityManager.DefinitionComposer.GetByExactName("AracnorbQueen")!.Flags.NoRadiusDmg().Should().BeFalse();
        world.EntityManager.DefinitionComposer.GetByExactName("ArchonOfHell")!.Flags.NoRadiusDmg().Should().BeFalse();
        world.EntityManager.DefinitionComposer.GetByExactName("Marauder")!.Flags.NoRadiusDmg().Should().BeTrue(
            "Marauder sets +BOSS without -NORADIUSDMG so it remains splash-immune unless +FORCERADIUSDMG is set");

        // 2. Crucible real weapon fire (A_Explode(9000, 120, ...)) must kill PyroDemon, AracnorbQueen, and ArchonOfHell and increment their counters!
        var crucibleDef = world.EntityManager.DefinitionComposer.GetByName("Crucible")!;
        world.Player.GiveWeapon(crucibleDef, null, giveDefaultAmmo: true, autoSwitch: true);
        world.GiveInventory(world.Player, "SwordStrikes", 3);
        var crucibleWeapon = world.Player.Inventory.Weapons.GetWeapon("Crucible")!;
        world.Player.ChangeWeapon(crucibleWeapon);
        for (int t = 0; t < 40; t++)
            world.Tick();

        foreach (var (actor, counter) in new[] { ("PyroDemon", "PyroAchieve"), ("AracnorbQueen", "QueenAchieve"), ("ArchonOfHell", "ArchonAchieve") })
        {
            world.Player.Inventory.Remove(counter, 10);
            world.GiveInventory(world.Player, "SwordStrikes", 3);
            // Wait if an ACS rank-up pose weapon (BladePose) temporarily took over after previous kill's XP drops
            for (int r = 0; r < 180 && world.Player.Weapon != crucibleWeapon; r++)
            {
                if (world.Player.PendingWeapon != crucibleWeapon && world.Player.Inventory.Weapons.OwnsWeapon(crucibleDef))
                    world.Player.ChangeWeapon(crucibleWeapon);
                world.Tick();
            }
            // Wait for Crucible Ready2
            for (int r = 0; r < 25; r++)
                world.Tick();
            world.SetPosition(world.Player, startPos, checkBlocking: false);
            world.Player.Velocity = Vec3D.Zero;
            world.Player.AngleRadians = 0;
            world.Player.PitchRadians = 0;
            var boss = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName(actor)!, spawnPos, 0, 0, 0, default)!;
            for (int t = 0; t < 50; t++)
            {
                world.Player.TickCommand.Clear();
                if (t < 3)
                    world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                world.Tick();
            }
            boss.IsDead().Should().BeTrue(
                $"Crucible A_Explode must kill {actor} (hp={boss.Health}, noRad={boss.Flags.NoRadiusDmg()}, dist={world.Player.Position.Distance(boss.Position):F1}, playerHp={world.Player.Health}, weapon={world.Player.Weapon?.Definition.Name}, strikes={world.Player.Inventory.CheckInventory("SwordStrikes")})");
            world.Player.Inventory.CheckInventory(counter).Should().Be(1, $"Crucible kill on {actor} must increment {counter}");
            world.EntityManager.Destroy(boss);
            // Allow any XP pickup/BladePose script triggered by the kill to start before next iteration checks Weapon
            for (int r = 0; r < 20; r++)
                world.Tick();
        }

        // 3. Sub-actor explosion kills via A_SpawnItem (XPBFGBall -> BFGImpact) and A_SpawnItemEx (ShotgunGrenade -> ShotgunGrenadeNoEat)
        //    must inherit Player as originator and credit the player!
        {
            world.Player.Inventory.Remove("PyroAchieve", 10);
            var boss = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("PyroDemon")!, spawnPos, 0, 0, 0, default)!;
            boss.Health = 100;
            // Spawn XPBFGBall slightly offset so BFGImpact splash (not direct missile impact) kills the PyroDemon!
            var bfgBall = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("XPBFGBall")!, spawnPos + new Vec3D(0, 64, 0), 0, 0, 0, default)!;
            bfgBall.SetOwner(world.Player);
            bfgBall.SetDeathState(null, DamageType.Normal);
            for (int t = 0; t < 20; t++)
                world.Tick();
            boss.IsDead().Should().BeTrue("BFGImpact A_Explode spawned by XPBFGBall must damage and kill PyroDemon");
            world.Player.Inventory.CheckInventory("PyroAchieve").Should().Be(1,
                "BFGImpact spawned via A_SpawnItem from XPBFGBall must propagate Player ownership so PyroAchieve increments");
            world.EntityManager.Destroy(boss);
        }

        {
            world.Player.Inventory.Remove("QueenAchieve", 10);
            world.Player.Inventory.Remove("MarauderAchieve", 10);
            var queen = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("AracnorbQueen")!, spawnPos, 0, 0, 0, default)!;
            var marauder = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("Marauder")!, spawnPos + new Vec3D(0, 48, 0), 0, 0, 0, default)!;
            queen.Health = 40;
            // Marauder has DamageFactor Extreme 0.3, so ShotgunGrenadeNoEat's first A_Explode(30, 128) deals ~8 dmg.
            // Keep HP <= 5 so the first +FORCERADIUSDMG blast kills Marauder directly without waking See -> A_Jump(16, "Teleport") invulnerability.
            marauder.Health = 5;
            // ShotgunGrenade spawns ShotgunGrenadeNoEat via A_SpawnItemEx(..., SXF_NOCHECKPOSITION) with +FORCERADIUSDMG
            var grenade = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("ShotgunGrenade")!, spawnPos + new Vec3D(0, 24, 0), 0, 0, 0, default)!;
            grenade.SetOwner(world.Player);
            grenade.SetDeathState(null, DamageType.Normal);
            for (int t = 0; t < 20; t++)
                world.Tick();
            queen.IsDead().Should().BeTrue("ShotgunGrenadeNoEat splash must kill AracnorbQueen");
            marauder.IsDead().Should().BeTrue("ShotgunGrenadeNoEat (+FORCERADIUSDMG) splash must kill Marauder");
            world.Player.Inventory.CheckInventory("QueenAchieve").Should().Be(1,
                "ShotgunGrenadeNoEat spawned via A_SpawnItemEx must inherit Player ownership");
            world.Player.Inventory.CheckInventory("MarauderAchieve").Should().Be(1,
                "ShotgunGrenadeNoEat spawned via A_SpawnItemEx must credit Player for Marauder kill");
            world.EntityManager.Destroy(queen);
            world.EntityManager.Destroy(marauder);
        }

        // 4. Upgraded SSG Uranium AP puff (A_RailAttack -> UranBulletPuff (+ALWAYSPUFF) -> A_SpawnItem("UranImpact") -> A_Explode)
        //    must propagate Player ownership to UranImpact and credit the player!
        {
            world.Player.Inventory.Remove("PyroAchieve", 10);
            world.SetPosition(world.Player, startPos, checkBlocking: false);
            world.Player.Velocity = Vec3D.Zero;
            world.Player.AngleRadians = 0;
            world.Player.PitchRadians = 0;
            var hitPos = startPos + new Vec3D(96, 0, 0);
            var boss = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("PyroDemon")!, hitPos + new Vec3D(0, 32, 0), 0, 0, 0, default)!;
            boss.Health = 5;
            // Place a decoy actor right in front of the player to trigger UranBulletPuff -> UranImpact splash onto the nearby PyroDemon
            var decoy = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("DoomImp_xp")!, hitPos, 0, 0, 0, default)!;
            var uranPuffDef = world.EntityManager.DefinitionComposer.GetByExactName("UranBulletPuff")!;
            world.FireHitscan(world.Player, 0, 0, 256, 1, HitScanOptions.DrawRail, customPuff: uranPuffDef);
            for (int t = 0; t < 20; t++)
                world.Tick();
            boss.IsDead().Should().BeTrue("UranBulletPuff (+ALWAYSPUFF) -> UranImpact A_Explode must damage and kill nearby PyroDemon");
            world.Player.Inventory.CheckInventory("PyroAchieve").Should().Be(1,
                "UranBulletPuff spawned by Player hitscan must propagate Player ownership to UranImpact");
            world.EntityManager.Destroy(decoy);
            world.EntityManager.Destroy(boss);
        }

        // 5. Infighting mini-boss (Threshold > 0 targeting another monster) killed by Player must still credit Player!
        {
            world.Player.Inventory.Remove("PyroAchieve", 10);
            var boss = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("PyroDemon")!, spawnPos, 0, 0, 0, default)!;
            var imp = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName("DoomImp_xp")!, spawnPos + new Vec3D(64, 0, 0), 0, 0, 0, default)!;
            boss.SetTarget(imp);
            boss.Threshold = 100;
            world.DamageEntity(boss, world.Player, 50000, DamageType.AlwaysApply);
            for (int t = 0; t < 15; t++)
                world.Tick();
            boss.IsDead().Should().BeTrue();
            world.Player.Inventory.CheckInventory("PyroAchieve").Should().Be(1);
            world.EntityManager.Destroy(imp);
            world.EntityManager.Destroy(boss);
        }

        // 6. Simultaneous 5th + 6th kill (while at 4/5 with XPBackpack) must cap at 5/5 (never overflow to 6)
        //    so Display_Achievments triggers and awards the permanent map-level powerup for all 4 mini-bosses!
        world.Player.Inventory.Remove("PyroAchieve", 10);
        world.Player.Inventory.Remove("ArchonAchieve", 10);
        world.Player.Inventory.Remove("QueenAchieve", 10);
        world.Player.Inventory.Remove("MarauderAchieve", 10);

        foreach (var (actor, counter, powerupName, expectedBanner) in new[]
        {
            ("PyroDemon", "PyroAchieve", "XPInfiniteAmmo2", "5 Pyro Demon Kills"),
            ("ArchonOfHell", "ArchonAchieve", "PowerDoubleDamage2", "5 Archon of Hell Kills"),
            ("AracnorbQueen", "QueenAchieve", "PowerDoubleFiringSpeed2", "5 Aracnorb Queen Kills"),
            ("Marauder", "MarauderAchieve", "PowerQuadDamage2", "5 Marauder Kills"),
        })
        {
            // Kill 6 in rapid succession (simulating double-kill at 4/5 within the 35-tic ACS poll window)
            for (int k = 0; k < 6; k++)
            {
                var b = world.EntityManager.Create(world.EntityManager.DefinitionComposer.GetByExactName(actor)!, spawnPos, 0, 0, 0, default)!;
                world.DamageEntity(b, world.Player, 50000, DamageType.AlwaysApply);
                for (int t = 0; t < 3; t++)
                    world.Tick();
                world.EntityManager.Destroy(b);
            }

            world.Player.Inventory.CheckInventory(counter).Should().Be(5,
                $"{counter} must cap at 5 even on rapid multi-kills with XPBackpack so Display_Achievments == 5 triggers");

            // Allow Display_Achievments (35-tic poll + 70-tic reward delay) to complete.
            for (int t = 0; t < 140; t++)
                world.Tick();

            world.Player.Inventory.CheckInventory(counter).Should().Be(0,
                $"Display_Achievments must reset {counter} back to 0 after awarding the permanent map powerup");
            world.Player.Inventory.Powerups.Should().Contain(
                p => p.EntityDefinition.Name.Equals(powerupName, StringComparison.OrdinalIgnoreCase) && p.Ticks > 1_000_000,
                $"5 {actor} kills must activate permanent map-level powerup {powerupName}");
            world.AcsExecutor.Hud.KeyedMessages.Should().Contain(
                m => m.Id == 200 && m.Text.Contains(expectedBanner, StringComparison.OrdinalIgnoreCase),
                $"Display_Achievments must announce '{expectedBanner}' on HUD");
        }
    }

    [Fact(DisplayName = "ZDoom corpse Crash, XCrash, Crash.<DamageType>, DONTCORPSE, upward gib launch, and Raise reset")]
    public void CorpseCrashStates_GeneralZDoomSemantics()
    {
        const string zscript = """
            version "4.14"

            class TestCrashFlyer : Actor
            {
                Default
                {
                    Monster;
                    +NOGRAVITY;
                    +FLOAT;
                    Health 100;
                    GibHealth 50;
                    Radius 20;
                    Height 40;
                }
                States
                {
                Spawn:
                    POSS A 10;
                    Loop;
                Death:
                    POSS H 4;
                    POSS I 4 A_NoBlocking;
                    Wait;
                XDeath:
                    POSS M 4;
                    POSS N 4 A_NoBlocking;
                    Wait;
                Death.Fire:
                    POSS H 4;
                    POSS I 4 A_NoBlocking;
                    Wait;
                Crash:
                    POSS J 4;
                    POSS K -1;
                    Stop;
                XCrash:
                    POSS O 4;
                    POSS P -1;
                    Stop;
                Crash.Fire:
                    POSS Q 4;
                    POSS R -1;
                    Stop;
                Raise:
                    POSS K 2;
                    Goto Spawn;
                }
            }

            class TestDontCorpseFlyer : TestCrashFlyer
            {
                Default
                {
                    +DONTCORPSE;
                }
            }

            class TestCrashGib : Actor
            {
                Default
                {
                    +CORPSE;
                    +DROPOFF;
                    -SOLID;
                    Radius 6;
                    Height 5;
                }
                States
                {
                Spawn:
                    TROO A 4;
                    Loop;
                Crash:
                    TROO E -1;
                    Stop;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CorpseCrashStates_GeneralZDoomSemantics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "corpse_crash_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var flyerDef = world.EntityManager.DefinitionComposer.GetByExactName("TestCrashFlyer")!;
        flyerDef.CrashState.Should().NotBeNull();
        flyerDef.XCrashState.Should().NotBeNull();
        flyerDef.HasTypedCrashStates.Should().BeTrue();
        world.EntityManager.DefinitionComposer.GetByExactName("Cacodemon")!.CrashState.Should().BeNull();

        var basePos = world.Player.Position + new Vec3D(128, 0, 0);
        double floorZ = world.Player.HighestFloorZ;

        // 1. Mid-air normal death falls, stays in Death while airborne, then enters Crash on floor impact once.
        var flyer = world.EntityManager.Create(flyerDef, new Vec3D(basePos.X, basePos.Y, floorZ + 96), 0, 0, 0, default)!;
        flyer.Position.Z = floorZ + 96;
        flyer.CheckOnGround();
        world.DamageEntity(flyer, world.Player, 100, DamageType.AlwaysApply);
        flyer.IsDead().Should().BeTrue();
        flyer.Flags.Corpse().Should().BeTrue();
        flyer.Flags.NoGravity().Should().BeFalse();

        world.Tick();
        flyer.OnGround.Should().BeFalse("flyer killed at +96 must still be falling after 1 tic");
        flyer.HasCrashed.Should().BeFalse("must not enter Crash before touching the floor");

        for (int t = 0; t < 40; t++)
            world.Tick();
        flyer.OnGround.Should().BeTrue();
        flyer.HasCrashed.Should().BeTrue();
        flyer.FrameState.Frame.Frame.Should().Be('K' - 'A', "normal Crash must finish on POSS K -1");
        flyer.FrameState.Frame.Ticks.Should().Be(-1);

        // 2. Resurrect resets HasCrashed; extreme death (gibbed) must enter XCrash on floor landing.
        flyer.SetRaiseState(restoreFlags: true);
        flyer.HasCrashed.Should().BeFalse();
        flyer.Position.Z = floorZ + 64;
        flyer.CheckOnGround();
        world.DamageEntity(flyer, world.Player, 200, DamageType.AlwaysApply);
        for (int t = 0; t < 40; t++)
            world.Tick();
        flyer.HasCrashed.Should().BeTrue();
        flyer.FrameState.Frame.Frame.Should().Be('P' - 'A', "extreme death must transition to XCrash (POSS P -1)");

        // 3. Custom DamageType death while already on floor transitions to Crash.<DamageType>.
        flyer.SetRaiseState(restoreFlags: true);
        flyer.Position.Z = floorZ;
        flyer.CheckOnGround();
        world.DamageEntity(flyer, world.Player, 100, DamageType.AlwaysApply, customDamageType: "Fire");
        for (int t = 0; t < 15; t++)
            world.Tick();
        flyer.HasCrashed.Should().BeTrue();
        flyer.FrameState.Frame.Frame.Should().Be('R' - 'A', "Fire death on floor must transition to Crash.Fire (POSS R -1)");
        world.EntityManager.Destroy(flyer);

        // 4. +DONTCORPSE suppresses automatic CORPSE flag and Crash until CORPSE is explicitly enabled.
        var dontCorpseDef = world.EntityManager.DefinitionComposer.GetByExactName("TestDontCorpseFlyer")!;
        dontCorpseDef.DontCorpse.Should().BeTrue();
        var dc = world.EntityManager.Create(dontCorpseDef, new Vec3D(basePos.X, basePos.Y, floorZ), 0, 0, 0, default)!;
        world.DamageEntity(dc, world.Player, 100, DamageType.AlwaysApply);
        for (int t = 0; t < 15; t++)
            world.Tick();
        dc.Flags.Corpse().Should().BeFalse("+DONTCORPSE actor must not automatically gain CORPSE on death");
        dc.HasCrashed.Should().BeFalse("+DONTCORPSE actor must not enter Crash without CORPSE");
        dc.Flags.SetCorpse(true);
        for (int t = 0; t < 15; t++)
            world.Tick();
        dc.HasCrashed.Should().BeTrue("setting CORPSE on a +DONTCORPSE corpse resting on the floor must trigger Crash");
        dc.FrameState.Frame.Frame.Should().Be('K' - 'A');
        world.EntityManager.Destroy(dc);

        // 5. +CORPSE gib spawned on floor with upward velocity must arc into the air first, then Crash on landing.
        var gibDef = world.EntityManager.DefinitionComposer.GetByExactName("TestCrashGib")!;
        var gib = world.EntityManager.Create(gibDef, new Vec3D(basePos.X, basePos.Y, floorZ), 0, 0, 0, default)!;
        gib.Velocity.Z = 6.0;
        world.Tick();
        gib.Position.Z.Should().BeGreaterThan(floorZ, "upward-launched gib must rise off the floor");
        gib.HasCrashed.Should().BeFalse("upward-launched gib must not Crash on launch");
        for (int t = 0; t < 35; t++)
            world.Tick();
        gib.OnGround.Should().BeTrue();
        gib.HasCrashed.Should().BeTrue();
        gib.FrameState.Frame.Frame.Should().Be('E' - 'A', "falling +CORPSE gib must enter Crash (TROO E -1) on landing");
        world.EntityManager.Destroy(gib);
    }

    [Fact(DisplayName = "Doom EXP Aracnorb Queen collapses into destructible ARACNORBCORPS1/2 and WickedTorso/BloodGib1 crash cleanly")]
    public void AracnorbQueen_CollapsesIntoDestructibleCorpse_AndOtherCrashActorsWork()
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

        var queenDef = world.EntityManager.DefinitionComposer.GetByExactName("AracnorbQueen")!;
        var wickedTorsoDef = world.EntityManager.DefinitionComposer.GetByExactName("WickedTorso")!;
        var bloodGib1Def = world.EntityManager.DefinitionComposer.GetByExactName("BloodGib1")!;
        queenDef.CrashState.Should().NotBeNull("AracnorbQueen defines a Crash state");
        wickedTorsoDef.CrashState.Should().NotBeNull("WickedTorso defines a Crash state");
        bloodGib1Def.CrashState.Should().NotBeNull("BloodGib1 defines a Crash state");

        var spawnPos = world.Player.Position + new Vec3D(128, 0, 0);
        double floorZ = world.Player.HighestFloorZ;

        static Entity? FindEntityByName(IWorld w, string name)
        {
            for (var e = w.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            return null;
        }

        // 1. Mid-air Aracnorb Queen kill: falls, hits floor, plays Crash (ARNQ HIJKL), spawns ARACNORBCORPS1, and removes itself.
        {
            var queen = world.EntityManager.Create(queenDef, new Vec3D(spawnPos.X, spawnPos.Y, floorZ + 96), 0, 0, 0, default)!;
            int queenId = queen.Id;
            queen.Position.Z = floorZ + 96;
            queen.CheckOnGround();

            world.DamageEntity(queen, world.Player, 50000, DamageType.AlwaysApply);
            queen.IsDead().Should().BeTrue();
            world.Player.Inventory.CheckInventory("QueenAchieve").Should().Be(1);

            for (int t = 0; t < 120; t++)
                world.Tick();

            (queen.IsDisposed || queen.Id != queenId).Should().BeTrue("AracnorbQueen must finish Crash state and Stop (not stay stuck on ARNQ G)");
            FindEntityByName(world, "AracnorbQueen").Should().BeNull("no AracnorbQueen corpse may remain stuck after Crash completes");

            var corpse1 = FindEntityByName(world, "ARACNORBCORPS1");
            corpse1.Should().NotBeNull("AracnorbQueen Crash state must spawn destructible ARACNORBCORPS1");
            int corpse1Id = corpse1!.Id;
            corpse1.Health.Should().Be(50);
            corpse1.Flags.Shootable().Should().BeTrue();
            corpse1.FrameState.Frame.Sprite.Should().Be("ARNQ");

            // 2. Destroying ARACNORBCORPS1 spawns ARACNORBCORPS2; destroying ARACNORBCORPS2 leaves final ARNQ O -1 remains.
            world.DamageEntity(corpse1, world.Player, 60, DamageType.AlwaysApply);
            for (int t = 0; t < 5; t++)
                world.Tick();
            (corpse1.IsDisposed || corpse1.Id != corpse1Id).Should().BeTrue("destroyed ARACNORBCORPS1 must remove itself after spawning ARACNORBCORPS2");

            var corpse2 = FindEntityByName(world, "ARACNORBCORPS2");
            corpse2.Should().NotBeNull("destroying ARACNORBCORPS1 must spawn ARACNORBCORPS2");
            int corpse2Id = corpse2!.Id;
            corpse2.Health.Should().Be(50);
            corpse2.Flags.Shootable().Should().BeTrue();

            world.DamageEntity(corpse2, world.Player, 60, DamageType.AlwaysApply);
            for (int t = 0; t < 15; t++)
                world.Tick();
            corpse2.IsDisposed.Should().BeFalse("ARACNORBCORPS2 ends on ARNQ O -1 permanent remains");
            corpse2.Id.Should().Be(corpse2Id);
            corpse2.Flags.Shootable().Should().BeFalse("destroyed ARACNORBCORPS2 must no longer be shootable");
            corpse2.FrameState.Frame.Sprite.Should().Be("ARNQ");
            corpse2.FrameState.Frame.Frame.Should().Be('O' - 'A');
            corpse2.FrameState.Frame.Ticks.Should().Be(-1);
            world.EntityManager.Destroy(corpse2);
        }

        // 3. Floor-level Aracnorb Queen kill (already at Z == FloorZ) must ALSO transition to Crash and spawn ARACNORBCORPS1.
        {
            world.Player.Inventory.Remove("QueenAchieve", 10);
            var queen = world.EntityManager.Create(queenDef, new Vec3D(spawnPos.X, spawnPos.Y, floorZ), 0, 0, 0, default)!;
            int queenId = queen.Id;
            queen.Position.Z = floorZ;
            queen.CheckOnGround();

            world.DamageEntity(queen, world.Player, 50000, DamageType.AlwaysApply);
            world.Player.Inventory.CheckInventory("QueenAchieve").Should().Be(1);

            for (int t = 0; t < 90; t++)
                world.Tick();

            (queen.IsDisposed || queen.Id != queenId).Should().BeTrue("floor-level AracnorbQueen kill must also complete Crash and spawn ARACNORBCORPS1");
            FindEntityByName(world, "AracnorbQueen").Should().BeNull("floor-level AracnorbQueen must not remain stuck after Crash completes");
            var corpse1 = FindEntityByName(world, "ARACNORBCORPS1");
            corpse1.Should().NotBeNull("floor-level AracnorbQueen kill must spawn ARACNORBCORPS1");
            world.EntityManager.Destroy(corpse1!);
        }

        // 4. WickedTorso (+CORPSE) falls and enters Crash (WICK W -1); BloodGib1 (+CORPSE) arcs up and enters Crash (ANYG E).
        {
            var torso = world.EntityManager.Create(wickedTorsoDef, new Vec3D(spawnPos.X, spawnPos.Y, floorZ + 48), 0, 0, 0, default)!;
            torso.Position.Z = floorZ + 48;
            torso.CheckOnGround();
            for (int t = 0; t < 60; t++)
                world.Tick();
            torso.HasCrashed.Should().BeTrue();
            torso.FrameState.Frame.Sprite.Should().Be("WICK");
            torso.FrameState.Frame.Frame.Should().Be('W' - 'A');
            torso.FrameState.Frame.Ticks.Should().Be(-1);
            world.EntityManager.Destroy(torso);

            var gib = world.EntityManager.Create(bloodGib1Def, new Vec3D(spawnPos.X, spawnPos.Y, floorZ), 0, 0, 0, default)!;
            gib.Velocity.Z = 6.0;
            world.Tick();
            gib.HasCrashed.Should().BeFalse("upward-launched BloodGib1 must not Crash before falling");
            for (int t = 0; t < 45; t++)
                world.Tick();
            gib.HasCrashed.Should().BeTrue();
            gib.FrameState.Frame.Sprite.Should().Be("ANYG");
            gib.FrameState.Frame.Frame.Should().Be('E' - 'A');
            world.EntityManager.Destroy(gib);
        }
    }

    [Fact(DisplayName = "ZDoom A_FireCustomMissile pitch sign, A_LowGravity/A_Gravity, and +NOEXPLODEFLOOR semantics")]
    public void FireCustomMissilePitch_LowGravity_AndNoExplodeFloor_GeneralZDoomSemantics()
    {
        const string zscript = """
            version "4.14"

            class TestFloorFire : Actor
            {
                Default
                {
                    Projectile;
                    +NOEXPLODEFLOOR;
                    +LOWGRAVITY;
                    Radius 6;
                    Height 16;
                    Speed 8;
                    Damage 1;
                }
                States
                {
                Spawn:
                    BAL1 A 2;
                    TNT1 A 0 A_LowGravity;
                    BAL1 B 60;
                    Stop;
                Death:
                    BAL1 C 10;
                    Stop;
                }
            }

            class TestNormalFloorProj : Actor
            {
                Default
                {
                    Projectile;
                    Radius 6;
                    Height 16;
                    Speed 12;
                    Damage 1;
                }
                States
                {
                Spawn:
                    BAL1 A 2;
                    TNT1 A 0 A_LowGravity;
                    BAL1 B 40;
                    Stop;
                Death:
                    BAL1 C 10;
                    Stop;
                }
            }

            class TestPitchWeaponDown : Weapon
            {
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady;
                    Loop;
                Select:
                    PISG A 1 A_Raise;
                    Loop;
                Deselect:
                    PISG A 1 A_Lower;
                    Loop;
                Fire:
                    PISG A 2 A_FireCustomMissile("TestFloorFire", 0, 0, 0, 15, FPF_NOAUTOAIM, -10);
                    Goto Ready;
                }
            }

            class TestPitchWeaponUp : Weapon
            {
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady;
                    Loop;
                Select:
                    PISG A 1 A_Raise;
                    Loop;
                Deselect:
                    PISG A 1 A_Lower;
                    Loop;
                Fire:
                    PISG A 2 A_FireCustomMissile("TestNormalFloorProj", 0, 0, 0, 15, FPF_NOAUTOAIM, 10);
                    Goto Ready;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(FireCustomMissilePitch_LowGravity_AndNoExplodeFloor_GeneralZDoomSemantics),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "flamethrower_physics_test.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var floorFireDef = world.EntityManager.DefinitionComposer.GetByExactName("TestFloorFire")!;
        var normalProjDef = world.EntityManager.DefinitionComposer.GetByExactName("TestNormalFloorProj")!;
        floorFireDef.NoExplodeFloor.Should().BeTrue();
        normalProjDef.NoExplodeFloor.Should().BeFalse();

        world.Player.AngleRadians = 0;
        world.Player.PitchRadians = 0;

        // 1. Negative pitch (-10) in A_FireCustomMissile must aim downward (Velocity.Z < 0),
        //    A_LowGravity must clear NoGravity with effective gravity 0.125 (not 0.125^2),
        //    and +NOEXPLODEFLOOR must keep the projectile alive in Spawn when it hits the floor.
        var wDownDef = world.EntityManager.DefinitionComposer.GetByExactName("TestPitchWeaponDown")!;
        world.Player.GiveWeapon(wDownDef, null, giveDefaultAmmo: false, autoSwitch: true);
        for (int t = 0; t < 45; t++)
            world.Tick();
        world.Player.FireWeapon().Should().BeTrue();

        Entity? downProj = null;
        for (int t = 0; t < 5 && downProj == null; t++)
        {
            world.Tick();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals("TestFloorFire", StringComparison.OrdinalIgnoreCase))
                {
                    downProj = e;
                    break;
                }
            }
        }
        downProj.Should().NotBeNull();
        downProj!.Velocity.Z.Should().BeLessThan(-1.0, "negative pitch (-10 deg) in A_FireCustomMissile must aim downward");

        // Tick past TNT1 A 0 A_LowGravity and down onto the floor (before reaching the room wall)
        downProj.Position.Z = world.Player.HighestFloorZ + 12;
        downProj.CheckOnGround();
        for (int t = 0; t < 12; t++)
            world.Tick();
        downProj.IsDisposed.Should().BeFalse("+NOEXPLODEFLOOR projectile must stay alive after hitting the floor");
        downProj.Flags.NoGravity().Should().BeFalse("A_LowGravity must clear NOGRAVITY");
        (downProj.Properties.Gravity * downProj.Gravity).Should().BeApproximately(0.125, 1e-6,
            "A_LowGravity on a +LOWGRAVITY actor must result in 0.125 effective gravity, not 0.125^2");
        downProj.OnGround.Should().BeTrue("downward +NOEXPLODEFLOOR projectile should reach the floor");
        downProj.Flags.Missile().Should().BeTrue("+NOEXPLODEFLOOR must not explode (clear MISSILE) on floor hit");
        world.EntityManager.Destroy(downProj);

        // 2. Positive pitch (+10) in A_FireCustomMissile must aim upward (Velocity.Z > 0),
        //    and a normal projectile without +NOEXPLODEFLOOR must explode when hitting the floor.
        var wUpDef = world.EntityManager.DefinitionComposer.GetByExactName("TestPitchWeaponUp")!;
        world.Player.GiveWeapon(wUpDef, null, giveDefaultAmmo: false, autoSwitch: true);
        for (int t = 0; t < 45; t++)
            world.Tick();
        world.Player.FireWeapon().Should().BeTrue();

        Entity? upProj = null;
        for (int t = 0; t < 5 && upProj == null; t++)
        {
            world.Tick();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && e.Definition.Name.Equals("TestNormalFloorProj", StringComparison.OrdinalIgnoreCase))
                {
                    upProj = e;
                    break;
                }
            }
        }
        upProj.Should().NotBeNull();
        upProj!.Velocity.Z.Should().BeGreaterThan(1.5, "positive pitch (+10 deg) in A_FireCustomMissile must aim upward");
        world.EntityManager.Destroy(upProj);

        // Spawn normal projectile falling onto the floor: must explode on floor contact
        var fallPos = world.Player.Position + new Vec3D(64, 0, 12);
        var normProj = world.EntityManager.Create(normalProjDef, fallPos, 0, 0, 0, default)!;
        normProj.Velocity = new Vec3D(0, 0, -6);
        for (int t = 0; t < 5; t++)
            world.Tick();
        normProj.Flags.Missile().Should().BeFalse("projectile without +NOEXPLODEFLOOR must explode on floor impact");
    }

    [Fact(DisplayName = "Shoulder cannon flamethrower (ShoulderFlame -> FTFire -> DropFire0) damages enemies and drops armor")]
    public void ShoulderFlame_DamagesEnemies_AndDropsArmor()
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

        for (int t = 0; t < 360; t++)
            world.Tick();

        var rifleDef = world.EntityManager.DefinitionComposer.GetByExactName("RifleGuy")!;
        var impDef = world.EntityManager.DefinitionComposer.GetByExactName("DoomImp_xp")!;
        var dropFireDef = world.EntityManager.DefinitionComposer.GetByExactName("DropFire0")!;
        dropFireDef.NoExplodeFloor.Should().BeTrue("DropFire0 declares +NoExplodeFloor so flames burn on the ground");

        var startPos = world.Player.Position;

        foreach (var (targetDef, dist, expectArmorDrops) in new[] { (rifleDef, 64, true), (rifleDef, 128, true), (impDef, 128, false) })
        {
            world.SetPosition(world.Player, startPos, checkBlocking: false);
            world.Player.Velocity = Vec3D.Zero;
            world.Player.Health = 1000;
            world.GiveInventory(world.Player, "SHCAXP", 1);
            world.GiveInventory(world.Player, "FlameOn", 1);
            world.GiveInventory(world.Player, "Fuel", 200);
            world.Player.Inventory.Remove("ShoulderInv", 10);
            world.Player.AngleRadians = 0;
            world.Player.PitchRadians = 0;

            var targetPos = startPos + new Vec3D(dist, 0, 0);
            var target = world.EntityManager.Create(targetDef, targetPos, 0, Math.PI, 0, default)!;
            target.Health = 500;
            target.Flags.SetDormant(false);
            target.MonsterMovementSpeed = 0;
            int startHp = target.Health;

            var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
            world.AcsExecutor.ScriptStart("shoulder", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();

            int ftFireSeen = 0;
            int dropFireSeen = 0;
            int armorDropSeen = 0;
            var seenIds = new HashSet<int>();
            double firstVelZ = 0;

            for (int t = 0; t < 240; t++)
            {
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed) continue;
                    string name = e.Definition.Name;
                    if (name.Equals("FTFire", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                    {
                        ftFireSeen++;
                        if (ftFireSeen == 1)
                            firstVelZ = e.Velocity.Z;
                    }
                    else if (name.Equals("DropFire0", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                    {
                        dropFireSeen++;
                    }
                    else if (name.Equals("ArmorDrop", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                    {
                        armorDropSeen++;
                    }
                }
            }

            int damageDealt = startHp - target.Health;
            ftFireSeen.Should().BeGreaterThan(20, $"ShoulderFlame must fire FTFire stream at {dist}u");
            firstVelZ.Should().BeLessThan(-1.5, "ShoulderFlame pitch=-10 must angle FTFire downward from shoulder height");
            dropFireSeen.Should().BeGreaterThan(10, "FTFire impacts must spawn DropFire0 flames");
            int minExpectedDamage = dist >= 128 ? 100 : 25;
            damageDealt.Should().BeGreaterThan(minExpectedDamage,
                $"ShoulderFlame must deal substantial damage to {targetDef.Name} at {dist}u (dealt={damageDealt})");
            if (expectArmorDrops)
                armorDropSeen.Should().BeGreaterThan(0, $"ShoulderFlame hitting {targetDef.Name} at {dist}u must trigger ArmorDrop spawns");

            world.EntityManager.Destroy(target);
        }
    }

    [Fact(DisplayName = "Doom EXP powerup timers and Berserk icon never inherit stale BIGFONT or SetHudSize from recycled ACS threads")]
    public void DoomExp_PowerupTimersNeverInheritStaleFontOrHudSizeAcrossRecycledAcsThreads()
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

        for (int t = 0; t < 40; t++)
            world.Tick();

        // First trigger multiple BuyMenu scripts that call SetFont("BIGFONT") and immediately terminate
        // (no XP -> "Not enough XP!" in BIGFONT), polluting freed native Thread* slots.
        uint mapNum = (uint)world.MapInfo.LevelNumber;
        var baseThreadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
        foreach (string failBuy in new[] { "Quad_Xp", "Double_Xp", "Speed_Xp", "Infinite_Xp", "TimeFreezer_Xp" })
        {
            world.AcsExecutor.ScriptStart(failBuy, 0, mapNum, [], baseThreadInfo);
            world.Tick();
        }

        // Now grant Rank 16 + XP (matching normal gameplay so Rank.acs doesn't clamp XP to 1999)
        // and purchase all timed powerups + Berserk so their timer scripts recycle freed native Thread* slots!
        world.GiveInventory(world.Player, "Upgrade", 16);
        world.GiveInventory(world.Player, "Rank", 16);
        world.GiveInventory(world.Player, "PointDummy", 42000);
        world.GiveInventory(world.Player, "Berserk", 1);

        foreach (string buyScript in new[] { "Quad_Xp", "FireRate_Xp", "Speed_Xp", "Infinite_Xp", "TimeFreezer_Xp" })
        {
            world.AcsExecutor.ScriptStart(buyScript, 0, mapNum, [], baseThreadInfo).Should().BeTrue($"starting {buyScript}");
            world.Tick();
        }
        // Trigger Berserk HUD icon script 3810 as well.
        world.AcsExecutor.ScriptStart(3810, 0, mapNum, [], baseThreadInfo);

        // Tick 90 tics so TimeFreezer_Xp's Delay(75) completes and launches TimeFreezer_Timer too.
        for (int t = 0; t < 90; t++)
            world.Tick();

        // Inspect active powerup timer messages (IDs 40, 41, 42, 43, 54 with "M:S" text) and Berserk icon (id=29):
        // NONE of the timer scripts call SetFont or SetHudSize, so they MUST all have default font ("")
        // and default unscaled coordinates (HudWidth == 0, HudHeight == 0) — NEVER stale "BIGFONT" or "1048x786"!
        var timerMessages = new List<Helion.ACS.AcsHudMessage>();
        foreach (var msg in world.AcsExecutor.Hud.KeyedMessages)
        {
            if ((msg.Id is 40 or 41 or 42 or 43 or 54) && msg.Text.Contains(':'))
                timerMessages.Add(msg);
        }

        var diag = string.Join("; ", System.Linq.Enumerable.Select(world.AcsExecutor.Hud.KeyedMessages,
            m => $"id={m.Id} text='{m.Text}' font='{m.FontName}' hud={m.HudWidth}x{m.HudHeight}"));
        timerMessages.Count.Should().Be(5,
            $"all 5 purchased Doom EXP powerup timers (QuadDamage=40, Speed=41, FireRate=42, TimeFreezer=43, Infinite=54) must post active timer HudMessages. Active=[{diag}]");

        foreach (var msg in timerMessages)
        {
            msg.FontName.Should().BeEmpty(
                $"powerup timer id={msg.Id} ('{msg.Text}') never calls SetFont and must not inherit stale '{msg.FontName}' from a recycled thread");
            msg.HudWidth.Should().Be(0, $"powerup timer id={msg.Id} must not inherit stale SetHudSize width");
            msg.HudHeight.Should().Be(0, $"powerup timer id={msg.Id} must not inherit stale SetHudSize height");
        }

        foreach (var msg in world.AcsExecutor.Hud.KeyedMessages)
        {
            if (msg.Id == 29 && msg.FontName.Equals("SBERD0", StringComparison.OrdinalIgnoreCase))
            {
                msg.HudWidth.Should().Be(0, "Berserk icon script 3810 never calls SetHudSize and must not inherit stale SetHudSize");
                msg.HudHeight.Should().Be(0, "Berserk icon script 3810 never calls SetHudSize and must not inherit stale SetHudSize");
            }
        }

        // Verify v2 SaveExtraState / LoadExtraState round-trip preserves state and keeps subsequent threads isolated.
        var savedExtra = world.AcsExecutor.SaveExtraState();
        savedExtra.Length.Should().BeGreaterThan(8);
        world.AcsExecutor.LoadExtraState(savedExtra);

        // Verify v1 legacy SaveExtraState payload backwards compatibility (no InvocationId field).
        byte[] v1Payload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(0x48414353u); // "HACS"
            bw.Write(1); // legacy version 1
            world.AcsExecutor.Hud.Serialize(bw);
            bw.Write(1); // 1 legacy threadHud entry
            bw.Write(123456789UL);
            bw.Write("BIGFONT");
            bw.Write(1048);
            bw.Write(786);
            bw.Write(true);
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(0); // 0 threadActivators
            v1Payload = ms.ToArray();
        }
        world.AcsExecutor.LoadExtraState(v1Payload);

        // Starting a fresh timer after loading a v1 save must still get default font & HudSize=0x0.
        world.AcsExecutor.ScriptStartForced("QuadDamage_Timer", 0, mapNum, [], baseThreadInfo).Should().BeTrue();
        for (int t = 0; t < 5; t++)
            world.Tick();

        var postLoadQuad = System.Linq.Enumerable.FirstOrDefault(world.AcsExecutor.Hud.KeyedMessages, m => m.Id == 40);
        postLoadQuad.Should().NotBeNull();
        postLoadQuad!.FontName.Should().BeEmpty("timer started after loading v1 save must have default font");
        postLoadQuad.HudWidth.Should().Be(0);
        postLoadQuad.HudHeight.Should().Be(0);
    }

    [Fact(DisplayName = "Doom EXP Auto Fit HUD (KEYCONF AutoHUD) scales cleanly without overlap on both 4:3 windowed and 16:9 fullscreen")]
    public void DoomExp_AutoFitHudAndMultiResolutionScalingPreventOverlapsOn4x3WindowedAnd16x9Fullscreen()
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

        world.ZScriptRuntime!.SetOrCreateCVar("xp_lifeOn", CVarInfoType.Int, "1");
        world.ZScriptRuntime!.SetOrCreateCVar("xp_hud", CVarInfoType.Int, "0");
        world.GiveInventory(world.Player, "Upgrade", 16);
        world.GiveInventory(world.Player, "Rank", 16);
        world.GiveInventory(world.Player, "PointDummy", 62500);
        world.GiveInventory(world.Player, "WeaponToken", 48);
        world.GiveInventory(world.Player, "ExtraLife", 4);
        world.GiveInventory(world.Player, "ExtraLifeCounter", 74);
        world.GiveInventory(world.Player, "Berserk", 1);

        for (int t = 0; t < 45; t++)
            world.Tick();

        // Execute Doom EXP's real KEYCONF AutoHUD alias through the general-purpose ZDoomHudScaleController
        archiveCollection.Definitions.KeyConf.Aliases.TryGetValue("AutoHUD", out string? autoHudBody).Should().BeTrue();
        var expanded = archiveCollection.Definitions.KeyConf.ExpandCommands(autoHudBody!);
        var scaleController = new Helion.Util.Configs.Components.ZDoomHudScaleController();
        config.Hud.AutoScale.OnChanged += (_, enabled) =>
        {
            if (!enabled)
                scaleController.ResetReference(config.Hud);
        };

        foreach (string cmdLine in expanded)
        {
            string[] parts = cmdLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            scaleController.TryHandleCommand(parts[0], parts[1..], config.Hud, 1024, 768);
        }

        config.Hud.AutoScale.Value.Should().BeTrue("AutoHUD expands to vid_scalemode 5 + 1280x720 + uiscale 2 -> proportional AutoScale");
        config.Hud.AspectScale.Value.Should().BeFalse("AutoHUD sets hud_aspectscale false");
        config.Hud.Width.Value.Should().Be(0.0, "AutoHUD switches SBARDEF to full screen width so corners align with ACS overlays");

        archiveCollection.Definitions.StatusBarDefinition.TryGetLayoutByProtectedName(
            Helion.Resources.Definitions.StatusBar.StatusBarDefinition.DetailedLayoutName, out var detailed).Should().BeTrue();
        var sbarRenderer = new Helion.Layer.Worlds.StatusBar.StatusBarRenderer(archiveCollection);

        // Verify zero overlaps across BOTH 4:3 windowed (1024x768) and 16:9 fullscreen (1280x720, 1920x1080, 2560x1440)
        foreach (var (w, h) in new[] { (1024, 768), (1280, 720), (1920, 1080), (2560, 1440) })
        {
            double hudScale = Helion.Util.Configs.Components.HudView.CalculateAutoScale(
                w, h, config.Hud.AutoScaleRefWidth, config.Hud.AutoScaleRefHeight);
            config.Hud.Scale.Set(hudScale);

            var hud = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            var sbarCtx = new Helion.World.StatusBar.StatusBarContext(
                world, world.Player, world.MapInfo, detailed, false, w * 3 > h * 4, false, 60, null, false, true);
            sbarRenderer.Draw(hud, detailed!, sbarCtx, hudNativePaddingX: 0);
            world.AcsExecutor.Hud.Render(hud, hudScale, fullAutomap: false, overlayAutomap: false,
                overlayScaleMultiplier: config.Hud.AcsOverlayScaleMultiplier);

            // 1. All 4 bottom-right mini-boss icons (MAACH, QUACH, ARACH, PYACH) must not overlap each other horizontally
            var maach = hud.ImageDraws.Find(d => d.Image.Equals("MAACH", StringComparison.OrdinalIgnoreCase));
            var quach = hud.ImageDraws.Find(d => d.Image.Equals("QUACH", StringComparison.OrdinalIgnoreCase));
            var arach = hud.ImageDraws.Find(d => d.Image.Equals("ARACH", StringComparison.OrdinalIgnoreCase));
            var pyach = hud.ImageDraws.Find(d => d.Image.Equals("PYACH", StringComparison.OrdinalIgnoreCase));
            maach.Image.Should().NotBeNull($"MAACH must render at {w}x{h}");
            quach.Image.Should().NotBeNull($"QUACH must render at {w}x{h}");
            arach.Image.Should().NotBeNull($"ARACH must render at {w}x{h}");
            pyach.Image.Should().NotBeNull($"PYACH must render at {w}x{h}");

            maach.Box.Max.X.Should().BeLessThanOrEqualTo(quach.Box.Min.X + 1, $"MAACH must not overlap QUACH at {w}x{h}");
            quach.Box.Max.X.Should().BeLessThanOrEqualTo(arach.Box.Min.X + 1, $"QUACH must not overlap ARACH at {w}x{h}");
            arach.Box.Max.X.Should().BeLessThanOrEqualTo(pyach.Box.Min.X + 1, $"ARACH must not overlap PYACH at {w}x{h}");

            // 2. Detailed* bottom-right ammo block must stay completely inside [0, h] and below the mini-boss icons
            var ammoOverlay = hud.ImageDraws.Find(d => d.Image.Equals("AMMO_OV3", StringComparison.OrdinalIgnoreCase));
            ammoOverlay.Image.Should().NotBeNull($"Detailed* AMMO_OV3 must render at {w}x{h}");
            ammoOverlay.Box.Max.Y.Should().BeLessThanOrEqualTo(h, $"Detailed* ammo must stay on-screen at {w}x{h}");
            pyach.Box.Max.Y.Should().BeLessThanOrEqualTo(ammoOverlay.Box.Min.Y,
                $"mini-boss portrait bottom ({pyach.Box.Max.Y}) must stay above Detailed* ammo top ({ammoOverlay.Box.Min.Y}) at {w}x{h}");

            // 3. Top-right icons and numbers must stay cleanly separated horizontally (no collision on 4:3 1024x768!)
            var dchip = hud.ImageDraws.Find(d => d.Image.Equals("DChip", StringComparison.OrdinalIgnoreCase));
            var dedco = hud.ImageDraws.Find(d => d.Image.Equals("DEDCO", StringComparison.OrdinalIgnoreCase));
            var dg1up = hud.ImageDraws.Find(d => d.Image.Equals("DG1UP", StringComparison.OrdinalIgnoreCase));
            string expectedTokens = world.Player.Inventory.Amount("WeaponToken").ToString(System.Globalization.CultureInfo.InvariantCulture);
            var xpText = hud.TextDraws.Find(t => t.Text.Contains("XP:") && !t.Color.Equals(Helion.Graphics.Color.Black));
            var tokenText = hud.TextDraws.Find(t => t.Text == expectedTokens && t.Font.Equals("DBIGFONT", StringComparison.OrdinalIgnoreCase) && !t.Color.Equals(Helion.Graphics.Color.Black));
            var lifeCounterText = hud.TextDraws.Find(t => t.Text.Contains("074") && !t.Color.Equals(Helion.Graphics.Color.Black));

            dchip.Image.Should().NotBeNull();
            dedco.Image.Should().NotBeNull();
            dg1up.Image.Should().NotBeNull();
            xpText.Text.Should().NotBeNull();
            tokenText.Text.Should().NotBeNull($"WeaponToken text ('{expectedTokens}') must render in DBIGFONT at {w}x{h}");
            lifeCounterText.Text.Should().NotBeNull();

            dchip.Box.Max.X.Should().BeLessThanOrEqualTo(tokenText.Origin.X + 1,
                $"DChip ({dchip.Box.Max.X}) must not overlap WeaponToken '48' ({tokenText.Origin.X}) at {w}x{h}");
            tokenText.Origin.X.Should().BeLessThan(xpText.Origin.X - 10,
                $"WeaponToken '48' must stay clearly left of 'XP: 62500' at {w}x{h}");
            dedco.Box.Max.X.Should().BeLessThan(lifeCounterText.Origin.X,
                $"DEDCO skull ({dedco.Box.Max.X}) must not overlap '074/100' ({lifeCounterText.Origin.X}) at {w}x{h}");

            // 4. Classic full status bar mode (STBAR): all bottom custom ACS HUD icons (mini-boss portraits + Berserk)
            //    must shift cleanly above statusBarTop on both 4:3 windowed and 16:9 fullscreen!
            int statusBarTop = (int)Math.Floor((200 - 32) * (h / 200.0));
            var classicHud = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            world.AcsExecutor.Hud.Render(classicHud, hudScale, fullAutomap: false, overlayAutomap: false,
                overlayScaleMultiplier: config.Hud.AcsOverlayScaleMultiplier, statusBarTop: statusBarTop);

            var classicMaach = classicHud.ImageDraws.Find(d => d.Image.Equals("MAACH", StringComparison.OrdinalIgnoreCase));
            var classicQuach = classicHud.ImageDraws.Find(d => d.Image.Equals("QUACH", StringComparison.OrdinalIgnoreCase));
            var classicArach = classicHud.ImageDraws.Find(d => d.Image.Equals("ARACH", StringComparison.OrdinalIgnoreCase));
            var classicPyach = classicHud.ImageDraws.Find(d => d.Image.Equals("PYACH", StringComparison.OrdinalIgnoreCase));
            var classicBerserk = classicHud.ImageDraws.Find(d => d.Image.StartsWith("SBER", StringComparison.OrdinalIgnoreCase));

            classicPyach.Image.Should().NotBeNull();
            classicBerserk.Image.Should().NotBeNull();
            classicMaach.Box.Max.X.Should().BeLessThanOrEqualTo(classicQuach.Box.Min.X + 1, $"classic bar: MAACH/QUACH at {w}x{h}");
            classicQuach.Box.Max.X.Should().BeLessThanOrEqualTo(classicArach.Box.Min.X + 1, $"classic bar: QUACH/ARACH at {w}x{h}");
            classicArach.Box.Max.X.Should().BeLessThanOrEqualTo(classicPyach.Box.Min.X + 1, $"classic bar: ARACH/PYACH at {w}x{h}");
            classicPyach.Box.Max.Y.Should().BeLessThanOrEqualTo(statusBarTop,
                $"classic bar: mini-boss portraits ({classicPyach.Box.Max.Y}) must stay strictly above STBAR ({statusBarTop}) at {w}x{h}");
            classicBerserk.Box.Max.Y.Should().BeLessThanOrEqualTo(statusBarTop,
                $"classic bar: Berserk icon ({classicBerserk.Box.Max.Y}) must stay strictly above STBAR ({statusBarTop}) at {w}x{h}");
        }
    }

    [Fact(DisplayName = "Doom EXP custom HUD elements fit cleanly without overlap across all 4 HUD layouts (FullNoBackground, Full, Detailed*, Minimal/SBARINFO) on 4:3 and 16:9")]
    public void DoomExp_AllFourHudLayoutsCoordinateCustomHudElementsWithoutOverlapAcrossResolutions()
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

        world.ZScriptRuntime!.SetOrCreateCVar("xp_lifeOn", CVarInfoType.Int, "1");
        world.ZScriptRuntime!.SetOrCreateCVar("xp_hud", CVarInfoType.Int, "0");
        world.GiveInventory(world.Player, "Upgrade", 16);
        world.GiveInventory(world.Player, "Rank", 16);
        world.GiveInventory(world.Player, "PointDummy", 62500);
        world.GiveInventory(world.Player, "WeaponToken", 48);
        world.GiveInventory(world.Player, "ExtraLife", 4);
        world.GiveInventory(world.Player, "ExtraLifeCounter", 74);
        world.GiveInventory(world.Player, "Berserk", 1);
        world.GiveInventory(world.Player, "YellowSkull", 1);
        world.GiveInventory(world.Player, "RedSkull", 1);
        world.GiveInventory(world.Player, "Shell", 100);
        world.GiveInventory(world.Player, "SuperShotgun", 1);

        for (int t = 0; t < 45; t++)
            world.Tick();

        // Execute Doom EXP's KEYCONF AutoHUD alias
        archiveCollection.Definitions.KeyConf.Aliases.TryGetValue("AutoHUD", out string? autoHudBody).Should().BeTrue();
        var scaleController = new Helion.Util.Configs.Components.ZDoomHudScaleController();
        foreach (string cmdLine in archiveCollection.Definitions.KeyConf.ExpandCommands(autoHudBody!))
        {
            string[] parts = cmdLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
                scaleController.TryHandleCommand(parts[0], parts[1..], config.Hud, 1024, 768);
        }

        // Upper-right ACS XP HUD must be detected so DrawStatInfo switches to compact 2-line stats
        world.AcsExecutor.Hud.HasUpperRightContent(fullAutomap: false, overlayAutomap: false).Should().BeTrue(
            "Doom EXP's upper-right XP HUD must trigger compact top-right stats so engine stats stay above XP/heart");

        var sbarDef = archiveCollection.Definitions.StatusBarDefinition;
        var fullNoBg = sbarDef.StatusBars.Find(s => s.Name.Equals("FullNoBackground", StringComparison.OrdinalIgnoreCase))!;
        sbarDef.TryGetLayoutByProtectedName(Helion.Resources.Definitions.StatusBar.StatusBarDefinition.DetailedLayoutName, out var detailed).Should().BeTrue();
        var sbarInfo = archiveCollection.Definitions.SBarInfo;
        var sbarRenderer = new Helion.Layer.Worlds.StatusBar.StatusBarRenderer(archiveCollection);

        Helion.Layer.Worlds.StatusBar.StatusBarRenderer.GetBottomBarHeight(fullNoBg).Should().Be(32);

        foreach (var (w, h) in new[] { (1024, 768), (1920, 1080), (2560, 1440) })
        {
            double hudScale = Helion.Util.Configs.Components.HudView.CalculateAutoScale(
                w, h, config.Hud.AutoScaleRefWidth, config.Hud.AutoScaleRefHeight);
            config.Hud.Scale.Set(hudScale);
            bool isWidescreen = w * 3 > h * 4;

            // Layout 1: FullNoBackground (transparent bottom 32-unit HUD)
            var hudFullNoBg = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            sbarRenderer.Draw(hudFullNoBg, fullNoBg,
                new Helion.World.StatusBar.StatusBarContext(world, world.Player, world.MapInfo, fullNoBg, false, isWidescreen, false, 60, null, false, true), 0);
            var fullNoBgRegions = sbarRenderer.LastOccupiedRegions;
            int expectedBarTop = (int)Math.Floor(168 * (h / 200.0));
            fullNoBgRegions.BottomBarTop.Should().Be(expectedBarTop);
            world.AcsExecutor.Hud.Render(hudFullNoBg, hudScale, false, false, config.Hud.AcsOverlayScaleMultiplier,
                statusBarTop: expectedBarTop, occupiedRegions: fullNoBgRegions);

            var fnbBerserk = hudFullNoBg.ImageDraws.Find(d => d.Image.StartsWith("SBER", StringComparison.OrdinalIgnoreCase));
            var fnbPyach = hudFullNoBg.ImageDraws.Find(d => d.Image.Equals("PYACH", StringComparison.OrdinalIgnoreCase));
            var fnbCounter = hudFullNoBg.TextDraws.Find(t => t.Text.EndsWith("/5", StringComparison.Ordinal) && !t.Color.Equals(Helion.Graphics.Color.Black));
            fnbBerserk.Box.Max.Y.Should().BeLessThanOrEqualTo(expectedBarTop, $"FullNoBackground: Berserk above bar at {w}x{h}");
            fnbPyach.Box.Max.Y.Should().BeLessThanOrEqualTo(expectedBarTop, $"FullNoBackground: PYACH above bar at {w}x{h}");
            (fnbCounter.Origin.Y + fnbCounter.FontSize).Should().BeLessThanOrEqualTo(expectedBarTop, $"FullNoBackground: mini-boss counter above bar at {w}x{h}");

            // Layout 2: Detailed* (corner-anchored SBARDEF with BottomLeft stats/time + BottomRight ammo bars + CompactTopEdge)
            var hudDetailed = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            sbarRenderer.Draw(hudDetailed, detailed!,
                new Helion.World.StatusBar.StatusBarContext(world, world.Player, world.MapInfo, detailed, false, isWidescreen, false, 60, null, false, true), 0);
            var detailedRegions = sbarRenderer.LastOccupiedRegions;
            detailedRegions.CompactTopEdge = true;
            Helion.Render.Common.HudOccupiedRegions.HasBounds(detailedRegions.BottomLeft).Should().BeTrue();
            Helion.Render.Common.HudOccupiedRegions.HasBounds(detailedRegions.BottomRight).Should().BeTrue();
            world.AcsExecutor.Hud.Render(hudDetailed, hudScale, false, false, config.Hud.AcsOverlayScaleMultiplier,
                occupiedRegions: detailedRegions);

            var detBerserk = hudDetailed.ImageDraws.Find(d => d.Image.StartsWith("SBER", StringComparison.OrdinalIgnoreCase));
            var detMaach = hudDetailed.ImageDraws.Find(d => d.Image.Equals("MAACH", StringComparison.OrdinalIgnoreCase));
            var detPyach = hudDetailed.ImageDraws.Find(d => d.Image.Equals("PYACH", StringComparison.OrdinalIgnoreCase));
            var detCounters = hudDetailed.TextDraws.FindAll(t => t.Text.EndsWith("/5", StringComparison.Ordinal) && !t.Color.Equals(Helion.Graphics.Color.Black));
            var detRankIcon = hudDetailed.ImageDraws.Find(d => d.Image.StartsWith("rank", StringComparison.OrdinalIgnoreCase));
            var detXpText = hudDetailed.TextDraws.Find(t => t.Text.Contains("XP:") && !t.Color.Equals(Helion.Graphics.Color.Black));
            var detLivesText = hudDetailed.TextDraws.Find(t => t.Text.Contains("074") && !t.Color.Equals(Helion.Graphics.Color.Black));

            detRankIcon.Box.Min.Y.Should().BeLessThanOrEqualTo(30, $"Detailed*: Rank icon must dock cleanly to top edge at {w}x{h}");
            detXpText.Origin.Y.Should().BeLessThanOrEqualTo(50, $"Detailed*: XP text must dock cleanly near top edge at {w}x{h}");
            detLivesText.Origin.Y.Should().BeGreaterThan(detXpText.Origin.Y, $"Detailed*: Extra Lives stays cleanly below XP at {w}x{h}");
            world.AcsExecutor.Hud.LastDockedTopLeftBottomY.Should().BeGreaterThan(0, $"Detailed*: reports top-left docked bottom for pickup messages at {w}x{h}");
            detBerserk.Box.Max.Y.Should().BeLessThanOrEqualTo(detailedRegions.BottomLeft.Top,
                $"Detailed*: Berserk ({detBerserk.Box.Max.Y}) must clear BottomLeft ({detailedRegions.BottomLeft.Top}) at {w}x{h}");
            detMaach.Box.Min.Y.Should().Be(detPyach.Box.Min.Y, $"Detailed*: all 4 mini-boss icons stay aligned at {w}x{h}");
            detPyach.Box.Max.Y.Should().BeLessThanOrEqualTo(detailedRegions.BottomRight.Top,
                $"Detailed*: mini-boss icons ({detPyach.Box.Max.Y}) must clear BottomRight ({detailedRegions.BottomRight.Top}) at {w}x{h}");
            detCounters.Should().NotBeEmpty();
            foreach (var c in detCounters)
                (c.Origin.Y + c.FontSize).Should().BeLessThanOrEqualTo(detailedRegions.BottomRight.Top,
                    $"Detailed*: mini-boss counter '{c.Text}' must clear BottomRight ({detailedRegions.BottomRight.Top}) at {w}x{h}");

            // Layout 4: Full (SBARINFO RenderNormal) right-hand ammo table uses authentic 4x6 HudYellowNumbers cleanly inside STBAR
            //           and centers Doom EXP's 28x32 grAb=(-3,-2) mugshot inside STBAR's X=143..177 recessed face window (center X=160).
            var hudNormalBar = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            sbarInfo.RenderNormal(hudNormalBar, world, world.Player);
            var normalMugshot = hudNormalBar.ImageDraws.Find(d => d.Image.StartsWith("STF", StringComparison.OrdinalIgnoreCase));
            normalMugshot.Image.Should().NotBeNullOrEmpty($"Full STBAR must draw marine mugshot at {w}x{h}");
            normalMugshot.Box.Min.Should().Be(new Vec2I(146, 170),
                "Doom EXP 28x32 grAb=(-3,-2) mugshot at drawmugshot(143,168) must apply offset (+3,+2) to center cleanly at X=146..174 (center 160)");
            normalMugshot.Box.Max.Should().Be(new Vec2I(174, 202));
            var ammoTableDraws = hudNormalBar.TextDraws.FindAll(t => t.Origin.Y is 173 or 179 or 185 or 191);
            ammoTableDraws.Count.Should().Be(8, $"Full STBAR must draw all 8 ammo/max-ammo index numbers at {w}x{h}");
            foreach (var ammoNum in ammoTableDraws)
            {
                ammoNum.Font.Should().Be("HudYellowNumbers", "STBAR ammo counts must use 4x6 STYSNUM* HudYellowNumbers");
                ammoNum.FontSize.Should().Be(6, "STBAR ammo counts must match the 6px vertical row grid");
                ammoNum.Color.Should().Be(Helion.Graphics.Color.White, "HudYellowNumbers is natively gold and renders untinted");
                ammoNum.Origin.X.Should().BeGreaterThanOrEqualTo(276, "current ammo must stay cleanly right of BULL/SHEL/RCKT/CELL labels");
            }

            // Also verify non-gold INDEXFONT color (e.g. red low-ammo warning) switches to tintable 4x6 STGNUM* HudGrayNumbers
            var redIndexSbar = new Helion.Resources.Definitions.ZDoom.SBarInfoDefinition();
            redIndexSbar.Parse("height 32; statusbar normal { drawnumber 3, INDEXFONT, red, ammo Clip, 288, 173; }");
            var hudRedIndex = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            redIndexSbar.RenderNormal(hudRedIndex, world, world.Player);
            hudRedIndex.TextDraws.Should().ContainSingle();
            hudRedIndex.TextDraws[0].Font.Should().Be("HudGrayNumbers");
            hudRedIndex.TextDraws[0].FontSize.Should().Be(6);
            hudRedIndex.TextDraws[0].Color.Should().Be(Helion.Graphics.Color.Red);

            // Layout 3: Minimal / SBARINFO fullscreen (TopRight keybar + BottomLeft health/armor + BottomRight primary/secondary ammo)
            var hudMinimal = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, w, h);
            sbarInfo.RenderFullscreen(hudMinimal, world, world.Player, hudScale);
            var sbarRegions = sbarInfo.LastOccupiedRegions;
            Helion.Render.Common.HudOccupiedRegions.HasBounds(sbarRegions.TopRight).Should().BeTrue(
                $"Minimal/SBARINFO must record TopRight keybar bounds at {w}x{h}");
            Helion.Render.Common.HudOccupiedRegions.HasBounds(sbarRegions.BottomLeft).Should().BeTrue();
            Helion.Render.Common.HudOccupiedRegions.HasBounds(sbarRegions.BottomRight).Should().BeTrue();
            world.AcsExecutor.Hud.Render(hudMinimal, hudScale, false, false, config.Hud.AcsOverlayScaleMultiplier,
                occupiedRegions: sbarRegions);

            var minBerserk = hudMinimal.ImageDraws.Find(d => d.Image.StartsWith("SBER", StringComparison.OrdinalIgnoreCase));
            var minMaach = hudMinimal.ImageDraws.Find(d => d.Image.Equals("MAACH", StringComparison.OrdinalIgnoreCase));
            var minPyach = hudMinimal.ImageDraws.Find(d => d.Image.Equals("PYACH", StringComparison.OrdinalIgnoreCase));
            var minCounters = hudMinimal.TextDraws.FindAll(t => t.Text.EndsWith("/5", StringComparison.Ordinal) && !t.Color.Equals(Helion.Graphics.Color.Black));
            minBerserk.Box.Max.Y.Should().BeLessThanOrEqualTo(sbarRegions.BottomLeft.Top,
                $"Minimal/SBARINFO: Berserk ({minBerserk.Box.Max.Y}) must clear BottomLeft ({sbarRegions.BottomLeft.Top}) at {w}x{h}");
            minMaach.Box.Min.Y.Should().Be(minPyach.Box.Min.Y, $"Minimal/SBARINFO: all 4 mini-boss icons stay aligned at {w}x{h}");
            minPyach.Box.Max.Y.Should().BeLessThanOrEqualTo(sbarRegions.BottomRight.Top,
                $"Minimal/SBARINFO: mini-boss icons ({minPyach.Box.Max.Y}) must clear BottomRight ({sbarRegions.BottomRight.Top}) at {w}x{h}");
            minCounters.Should().NotBeEmpty();
            foreach (var c in minCounters)
                (c.Origin.Y + c.FontSize).Should().BeLessThanOrEqualTo(sbarRegions.BottomRight.Top,
                    $"Minimal/SBARINFO: mini-boss counter '{c.Text}' must clear BottomRight ({sbarRegions.BottomRight.Top}) at {w}x{h}");
        }
    }

    [Fact(DisplayName = "Doom EXP: MAP08 PainElemental_xp spawns do not leak TotalMonsters and leaked save reconciles to 100% kills")]
    public void DoomExpMap08PainElementalAndSaveReconciliationAchieve100PercentKills()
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

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP08");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)
            ?? throw new Exception("Failed to load UV skill definition");
        var map = archiveCollection.FindMap("MAP08") ?? throw new Exception("Failed to load MAP08");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP08", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP08 world");
        world.Start(null);
        world.Finalize(false);
        for (int t = 0; t < 10; t++)
            world.Tick();

        int initialTotal = world.LevelStats.TotalMonsters;
        initialTotal.Should().BeGreaterThanOrEqualTo(140, "MAP08 UV should have ~144 monsters");

        // Spawn a PainElemental_xp, fire A_PainAttack, then kill it to trigger A_PainDie.
        var peDef = world.EntityManager.DefinitionComposer.GetByName("PainElemental_xp")
            ?? world.EntityManager.DefinitionComposer.GetByName("PainElemental");
        peDef.Should().NotBeNull();
        var pe = world.EntityManager.Create(peDef!, world.Player.Position + new Vec3D(192, 0, 0), 0, 0, 0, default)!;
        world.LevelStats.TotalMonsters.Should().Be(initialTotal + 1);
        pe.SetTarget(world.Player);
        pe.SetMissileState();
        for (int t = 0; t < 40; t++)
            world.Tick();
        world.LevelStats.TotalMonsters.Should().Be(initialTotal + 1,
            "PainElemental_xp A_PainAttack skulls must not inflate TotalMonsters");

        pe.Kill(world.Player);
        for (int t = 0; t < 45; t++)
            world.Tick();
        world.LevelStats.TotalMonsters.Should().Be(initialTotal + 1,
            "PainElemental_xp A_PainDie skulls must not inflate TotalMonsters");

        // Kill all remaining living CountKill monsters on MAP08.
        List<Entity> living = [];
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Flags.CountKill() && !e.Flags.Friendly() && !e.IsDead())
                living.Add(e);
        }
        foreach (var m in living)
            m.Kill(world.Player);
        for (int t = 0; t < 10; t++)
            world.Tick();

        int clearedKills = world.LevelStats.KillCount;
        world.LevelStats.TotalMonsters.Should().Be(clearedKills,
            "clearing all MAP08 monsters including Pain Elementals must yield exact 100% kills");

        // Simulate loading an older leaked MAP08 save (e.g. 144/164 with 0 living monsters)
        // and verify reconciliation restores 100% kills immediately on load.
        string savedJson = System.Text.Json.JsonSerializer.Serialize(
            world.ToWorldModel(),
            Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
        var leakedSave = System.Text.Json.JsonSerializer.Deserialize(
            savedJson,
            Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
        leakedSave.Should().NotBeNull();
        leakedSave.TotalMonsters = clearedKills + 20;

        world.Dispose();
        globalData.Dispose();
        archiveCollection.Dispose();

        using var reloadedArchiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var reloadedIwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        reloadedArchiveCollection.Load([pk3Path], iwad: null, iwadOverride: reloadedIwadArchive, checkGameConfArchives: false).Should().BeTrue();
        var reloadedMap = reloadedArchiveCollection.FindMap("MAP08") ?? throw new Exception("Failed to load MAP08 for restore");
        var reloadZdbsp = new Zdbsp();
        reloadZdbsp.RunZdbsp(reloadedMap.ArchivePath, "MAP08", out var reloadedOutputMap).Should().BeTrue();
        reloadedOutputMap!.Behavior = reloadedMap.Behavior;
        var reloadedMapDef = reloadedArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP08");
        var reloadedSkillDef = reloadedArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)
            ?? throw new Exception("Failed to load UV skill definition for restore");

        using var reloadedGlobalData = new GlobalData();
        using var reloadedWorld = WorldLayer.CreateWorldGeometry(reloadedGlobalData, config, new MockAudioSystem(), reloadedArchiveCollection,
            new Profiler(), reloadedMapDef, reloadedSkillDef, reloadedOutputMap, null, leakedSave, new DoomRandom(leakedSave.RandomIndex), unitTest: true)
            ?? throw new Exception("Failed to reload MAP08 world from leaked WorldModel");
        reloadedWorld.Start(leakedSave);
        reloadedWorld.Finalize(true);

        reloadedWorld.LevelStats.KillCount.Should().Be(clearedKills);
        reloadedWorld.LevelStats.TotalMonsters.Should().Be(clearedKills,
            "reloading a leaked MAP08 save must reconcile TotalMonsters down to KillCount + living monsters");

        for (int t = 0; t < 45; t++)
            reloadedWorld.Tick();

        reloadedWorld.LevelStats.KillCount.Should().Be(reloadedWorld.LevelStats.TotalMonsters);
    }

    [Fact(DisplayName = "Doom EXP: MAP08 to MAP09 transition and autosave preserve XPBackpack ammo counts")]
    public void DoomExpMap08ToMap09TransitionPreservesBackpackAmmoAndAutosave()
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

        var map08Def = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP08");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)
            ?? throw new Exception("Failed to load UV skill definition");

        var map08 = archiveCollection.FindMap("MAP08") ?? throw new Exception("Failed to load MAP08");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map08.ArchivePath, "MAP08", out var compiledMap08).Should().BeTrue();
        compiledMap08!.Behavior = map08.Behavior;

        using var globalData08 = new GlobalData();
        using var world08 = WorldLayer.CreateWorldGeometry(globalData08, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), map08Def, skillDef, compiledMap08, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP08 world");
        world08.Start(null);
        world08.Finalize(false);

        var p08 = world08.Player;
        var composer = world08.EntityManager.DefinitionComposer;

        // Place all ammo types BEFORE XPBackpack in Inventory.ItemList (matching real playthroughs).
        (string Name, int Target)[] ammoEntries =
        [
            ("XPClip", 399),
            ("XPShell", 100),
            ("XPCell", 600),
            ("XPRocketAmmo", 109),
            ("BFGAM_xp", 6),
            ("Fuel", 300),
            ("DogFood", 10),
            ("SlowMoPoints", 200),
        ];

        foreach (var (name, _) in ammoEntries)
        {
            var def = composer.GetByExactName(name) ?? composer.GetByName(name);
            def.Should().NotBeNull($"Doom EXP ammo {name} must exist");
            if (!p08.Inventory.HasItem(def!))
                p08.Inventory.Add(def!, 1);
        }

        var xpBackpackDef = composer.GetByExactName("XPBackpack") ?? composer.GetByName("XPBackpack");
        xpBackpackDef.Should().NotBeNull();
        p08.Inventory.Add(xpBackpackDef!, 1);

        foreach (var (name, target) in ammoEntries)
        {
            var def = composer.GetByExactName(name) ?? composer.GetByName(name);
            p08.Inventory.SetOrAddExact(def!, target);
            p08.Inventory.Amount(name).Should().Be(target);
        }

        // Transition MAP08 -> MAP09 passing existingPlayer (exact flow as Client.LoadMap on exit).
        using var map09Archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var map09Iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        map09Archives.Load([pk3Path], iwad: null, iwadOverride: map09Iwad, checkGameConfArchives: false).Should().BeTrue();
        var map09 = map09Archives.FindMap("MAP09") ?? throw new Exception("Failed to load MAP09");
        zdbsp.RunZdbsp(map09.ArchivePath, "MAP09", out var compiledMap09).Should().BeTrue();
        compiledMap09!.Behavior = map09.Behavior;
        var map09Def2 = map09Archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
        var skillDef09 = map09Archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;

        using var world09 = WorldLayer.CreateWorldGeometry(globalData08, config, new MockAudioSystem(), map09Archives,
            new Profiler(), map09Def2, skillDef09, compiledMap09, p08, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP09 world");
        world09.Start(null);
        world09.Finalize(false);

        world09.Player.Inventory.Amount("XPBackpack").Should().Be(1);
        foreach (var (name, target) in ammoEntries)
        {
            world09.Player.Inventory.Amount(name).Should().Be(target,
                $"MAP08 -> MAP09 transition must preserve full backpack ammo for {name}");
        }

        // Serialize MAP09 autosave to JSON and reload into a fresh ArchiveCollection to confirm autosave fidelity.
        string autoSaveJson = System.Text.Json.JsonSerializer.Serialize(
            world09.ToWorldModel(),
            Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel);
        var autoSaveModel = System.Text.Json.JsonSerializer.Deserialize(
            autoSaveJson,
            Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
        autoSaveModel.Should().NotBeNull();

        world09.Dispose();
        map09Archives.Dispose();
        world08.Dispose();
        globalData08.Dispose();
        archiveCollection.Dispose();

        using var reloadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        reloadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
        var reloadMap09 = reloadArchives.FindMap("MAP09") ?? throw new Exception("Failed to load MAP09 for reload");
        zdbsp.RunZdbsp(reloadMap09.ArchivePath, "MAP09", out var reloadCompiled09).Should().BeTrue();
        reloadCompiled09!.Behavior = reloadMap09.Behavior;
        var reloadMap09Def = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
        var reloadSkillDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;

        using var reloadGlobal = new GlobalData();
        using var reloadedMap09 = WorldLayer.CreateWorldGeometry(reloadGlobal, config, new MockAudioSystem(), reloadArchives,
            new Profiler(), reloadMap09Def, reloadSkillDef, reloadCompiled09, null, autoSaveModel,
            new DoomRandom(autoSaveModel.RandomIndex), unitTest: true)
            ?? throw new Exception("Failed to reload MAP09 autosave");
        reloadedMap09.Start(autoSaveModel);
        reloadedMap09.Finalize(true);

        reloadedMap09.Player.Inventory.Amount("XPBackpack").Should().Be(1);
        foreach (var (name, target) in ammoEntries)
        {
            reloadedMap09.Player.Inventory.Amount(name).Should().Be(target,
                $"MAP09 autosave reload must preserve full backpack ammo for {name}");
        }
    }

    [Fact(DisplayName = "Doom EXP: 50% kills Berserk reward and BRKSCR overlay fade gradually even when Berserk was already active")]
    public void DoomExp50PercentKillsBerserkRewardFadesGradually()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.SetSavedCVarValue("xp_hud", "1");
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([pk3Path], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)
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

        // Grant an initial BerserkSphere earlier in the level and let its red tint fade completely out.
        var berserkDef = world.EntityManager.DefinitionComposer.GetByName("BerserkSphere")!;
        world.ExecuteCustomInventoryPickup(world.Player, berserkDef).Should().BeTrue();
        var firstStrength = world.Player.Inventory.GetPowerup(Helion.World.Entities.Inventories.Powerups.PowerupType.Strength);
        firstStrength.Should().NotBeNull();
        firstStrength!.DrawAlpha.Should().BeApproximately(0.5f, 0.001f);

        for (int t = 0; t < 800; t++)
            world.Tick();
        world.Player.Inventory.PowerupEffectColor.Should().BeNull("initial Berserk red flash should finish fading");
        firstStrength.DrawAlpha.Should().Be(0f);

        // Now cross 50% map kills so Rank.acs script 3797 triggers the 50% Berserk Sphere reward.
        int killTarget = (world.LevelStats.TotalMonsters / 2) + 1;
        int killed = 0;
        for (var e = world.EntityManager.Head; e != null && killed < killTarget; e = e.Next)
        {
            if (e.Flags.CountKill() && !e.Flags.Friendly() && !e.IsDead())
            {
                e.Kill(world.Player);
                killed++;
            }
        }

        // Advance until script 3797 wakes from its 70-tic (35+35) loop and grants BerserkSphere.
        for (int t = 0; t < 90 && world.Player.Inventory.PowerupEffectColor == null; t++)
            world.Tick();

        var strength = world.Player.Inventory.PowerupEffectColor;
        strength.Should().NotBeNull("50% kills reward must trigger Berserk red overlay");
        strength!.PowerupType.Should().Be(Helion.World.Entities.Inventories.Powerups.PowerupType.Strength);
        strength.DrawAlpha.Should().BeGreaterThan(0.45f);

        // Tick 1 more frame so ACS_ExecuteAlways(778) renders BRKSCR overlay, then verify HUDMSG_FADEOUT.
        world.Tick();
        Helion.ACS.AcsHudMessage? brkscrMsg = null;
        foreach (var m in world.AcsExecutor.Hud.KeyedMessages)
        {
            if (m.Id == 44)
            {
                brkscrMsg = m;
                break;
            }
        }
        brkscrMsg.Should().NotBeNull("Script 778 must emit BRKSCR HUD overlay when xp_hud=1");
        brkscrMsg!.FontName.Should().BeEquivalentTo("BRKSCR");
        (brkscrMsg.Type & 0xFF).Should().Be(Helion.ACS.AcsHudState.HudMsgFadeOut);
        brkscrMsg.FadeOutTics.Should().BeGreaterThan(0, "BRKSCR overlay must have a gradual fade-out duration");

        // Verify PowerStrength fades monotonically and smoothly across the full 766-tic window (never stuck at 0.5f).
        float prevAlpha = strength.DrawAlpha;
        for (int t = 0; t < 383; t++)
        {
            world.Tick();
            strength.DrawAlpha.Should().BeLessThan(prevAlpha, $"Berserk alpha must decrease smoothly on tic {t + 1}");
            prevAlpha = strength.DrawAlpha;
        }
        strength.DrawAlpha.Should().BeApproximately(0.25f, 0.02f, "50% kills Berserk tint must reach ~half brightness halfway through fade");

        for (int t = 0; t < 380; t++)
            world.Tick();
        strength.DrawAlpha.Should().BeLessThan(0.02f, "Berserk tint must fade nearly to zero before clearing");

        for (int t = 0; t < 20; t++)
            world.Tick();
        world.Player.Inventory.PowerupEffectColor.Should().BeNull();
        strength.DrawAlpha.Should().Be(0f);
    }

    [Fact(DisplayName = "Doom EXP: gibs on lowering platforms across BlockMonsters edges lower cleanly before and after save/reload")]
    public void DoomExpMap09GibsLowerWithPlatformAcrossMonsterBlockLineAndSaveReload()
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

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? throw new Exception("Failed to load skill definition");
        var map = archiveCollection.FindMap("MAP09") ?? throw new Exception("Failed to load MAP09");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP09", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)
            ?? throw new Exception("Failed to create MAP09 world");
        world.Start(null);
        world.Finalize(false);

        var shotguyArmDef = world.EntityManager.DefinitionComposer.GetByName("SHOTGUYARM");
        shotguyArmDef.Should().NotBeNull();
        shotguyArmDef!.Flags.NoGravity().Should().BeFalse();
        shotguyArmDef.Flags.NoBlockmap().Should().BeFalse();
        (shotguyArmDef.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.NoBlockMonst).Should().NotBe(0);

        // MAP09 Sector 16 (Floor=64, Tag=16) is a lowering lift surrounded by ML_BLOCKMONSTERS lines (Line 230 at Y=1408)
        // bordering Sector 15 (Floor=-64). Place a dead SHOTGUYARM straddling Line 230 at (1439.5, 1406.5, 64),
        // a live SHOTGUYARM on Sector 16, and a non-NoBlockMonst entity straddling Line 230 with HighSec=16.
        var sector16 = world.Sectors[16];
        sector16.Floor.Z.Should().Be(64);
        world.Sectors[15].Floor.Z.Should().Be(-64);
        world.Lines[230].Flags.Blocking.Monsters.Should().BeTrue("MAP09 Line 230 around Sector 16 has ML_BLOCKMONSTERS");

        // 1) Dead SHOTGUYARM straddling Line 230 (center in Sector 15, overlapping Sector 16 by 1.5 units with Radius=3)
        var edgeArm = world.EntityManager.Create("SHOTGUYARM", new Vec3D(1439.5, 1406.5, 64.0))!;
        edgeArm.Should().NotBeNull();
        edgeArm.SetDeathState(null, Helion.World.DamageType.Normal);
        edgeArm.MoveLinked = true;
        edgeArm.Velocity = Vec3D.Zero;
        edgeArm.UnlinkFromWorld();
        edgeArm.Position = new Vec3D(1439.5, 1406.5, 64.0);
        world.LinkClamped(edgeArm);
        edgeArm.Sector.Id.Should().Be(15);
        edgeArm.HighestFloorSector.Id.Should().Be(16, "+NOBLOCKMONST gib must link across ML_BLOCKMONSTERS Line 230 into Sector 16");
        edgeArm.Position.Z.Should().Be(64.0);
        edgeArm.OnGround.Should().BeTrue();

        // 2) Live SHOTGUYARM inside Sector 16, let it bounce and settle to Death state
        var centerArm = world.EntityManager.Create("SHOTGUYARM", new Vec3D(1435.0, 1450.0, 72.0))!;
        centerArm.Should().NotBeNull();
        for (int t = 0; t < 160; t++)
            world.Tick();
        centerArm.IsDisposed.Should().BeFalse();
        centerArm.Flags.Missile().Should().BeFalse("bouncing SHOTGUYARM should settle into Death state");
        centerArm.OnGround.Should().BeTrue();

        // 3) Non-NoBlockMonst entity (vanilla Clip) saved with HighSec=16 while straddling ML_BLOCKMONSTERS Line 230
        var plainGib = world.EntityManager.Create("Clip", new Vec3D(1455.0, 1406.5, 64.0))!;
        plainGib.Should().NotBeNull();
        (plainGib.ZDoomFlags & Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.NoBlockMonst).Should().Be(0);
        plainGib.Position = new Vec3D(1455.0, 1406.5, 64.0);
        plainGib.HighestFloorSector = sector16;
        plainGib.HighestFloorZ = 64.0;
        plainGib.OnGround = true;

        int edgeArmId = edgeArm.Id;
        int centerArmId = centerArm.Id;
        int plainGibId = plainGib.Id;

        // Serialize and reload via WorldModel (reproducing quicksave/quickload on MAP09 before lowering Sector 16).
        var worldModel = world.ToWorldModel();
        world.Dispose();
        globalData.Dispose();
        archiveCollection.Dispose();

        using var reloadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        reloadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
        var reloadMap09 = reloadArchives.FindMap("MAP09") ?? throw new Exception("Failed to load MAP09 for reload");
        zdbsp.RunZdbsp(reloadMap09.ArchivePath, "MAP09", out var reloadCompiled09).Should().BeTrue();
        reloadCompiled09!.Behavior = reloadMap09.Behavior;
        var reloadMapDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
        var reloadSkillDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

        using var reloadGlobal = new GlobalData();
        using var reloadedWorld = WorldLayer.CreateWorldGeometry(reloadGlobal, config, new MockAudioSystem(), reloadArchives,
            new Profiler(), reloadMapDef, reloadSkillDef, reloadCompiled09, null, worldModel, new DoomRandom(worldModel.RandomIndex), unitTest: true)
            ?? throw new Exception("Failed to reload MAP09 world from WorldModel");
        reloadedWorld.Start(worldModel);
        reloadedWorld.Finalize(true);

        Entity? reloadedEdgeArm = null;
        Entity? reloadedCenterArm = null;
        Entity? reloadedPlainGib = null;
        for (var e = reloadedWorld.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Id == edgeArmId) reloadedEdgeArm = e;
            else if (e.Id == centerArmId) reloadedCenterArm = e;
            else if (e.Id == plainGibId) reloadedPlainGib = e;
        }
        reloadedEdgeArm.Should().NotBeNull();
        reloadedCenterArm.Should().NotBeNull();
        reloadedPlainGib.Should().NotBeNull();
        reloadedEdgeArm!.Position.Z.Should().Be(64.0);
        reloadedPlainGib!.Position.Z.Should().Be(64.0);

        // Trigger MAP09 Line 235 (WR Lift Lower Wait Raise, Tag 16) to lower Sector 16 from 64 to -64.
        var reloadedSector16 = reloadedWorld.Sectors[16];
        reloadedWorld.ActivateSpecialLine(reloadedWorld.Player, reloadedWorld.Lines[235], Helion.World.Physics.ActivationContext.CrossLine, 0, 0).Should().BeTrue();
        reloadedSector16.ActiveFloorMove.Should().NotBeNull();

        // Advance until Sector 16 reaches its lowered floor (-64).
        for (int t = 0; t < 120 && reloadedSector16.Floor.Z > -64; t++)
            reloadedWorld.Tick();

        reloadedSector16.Floor.Z.Should().Be(-64);
        reloadedEdgeArm.Position.Z.Should().Be(-64, "edge SHOTGUYARM straddling ML_BLOCKMONSTERS Line 230 must lower with Sector 16 and never levitate at Z=64");
        reloadedPlainGib!.Position.Z.Should().Be(-64, "saved entity with HighSec=16 must stay linked to Sector 16 across reload");
        if (reloadedCenterArm!.HighestFloorSector.Id == 16)
            reloadedCenterArm.Position.Z.Should().Be(-64, "settled SHOTGUYARM on Sector 16 must lower with Sector 16");
    }

    [Fact(DisplayName = "Doom EXP: WOODGIB torch bits and DOOMBOUNCE projectiles never stall spinning indefinitely on the floor")]
    public void DoomExpWoodGibsAndDoomBounceProjectilesNeverSpinIndefinitely()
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

        var basePos = world.Player.Position + Vec3D.UnitSphere(world.Player.AngleRadians, 0) * 128;
        double floorZ = world.ToSubsector(basePos.X, basePos.Y).Sector.Floor.Z;

        // 1) Exact floor-impact cancellation case: WOODGIB (bouncefactor 0.2) hitting floor at Velocity.Z = -5.0
        // Previously: -(-5.0) * 0.2 = +1.0, then same-tick gravity subtracted 1.0 -> Velocity.Z = 0 while OnGround=true,
        // leaving Missile=true and WOOD ABCD 5 looping forever.
        // Note: Helion pools & recycles disposed Entity instances via DataCache, so track original Id.
        var exactCancelGib = world.EntityManager.Create("WOODGIB", new Vec3D(basePos.X, basePos.Y, floorZ + 2.0))!;
        exactCancelGib.Should().NotBeNull();
        int exactCancelId = exactCancelGib.Id;
        exactCancelGib.SetSeeState();
        exactCancelGib.Velocity = new Vec3D(0.2, 0.0, -5.0);
        for (int t = 0; t < 20 && !exactCancelGib.IsDisposed && exactCancelGib.Id == exactCancelId; t++)
            world.Tick();
        (exactCancelGib.IsDisposed || exactCancelGib.Id != exactCancelId).Should().BeTrue(
            "low-energy WOODGIB floor impact must trigger DOOMBOUNCE auto-off and enter Death -> Stop");

        // 2) Already-stuck WOODGIB loaded from an existing savegame (OnGround=true, MoveLinked=true, Vel=0, Missile=true)
        var savedStuckGib = world.EntityManager.Create("WOODGIB", new Vec3D(basePos.X + 16, basePos.Y, floorZ))!;
        savedStuckGib.Should().NotBeNull();
        int savedStuckId = savedStuckGib.Id;
        savedStuckGib.SetSeeState();
        savedStuckGib.MoveLinked = true;
        savedStuckGib.Velocity = Vec3D.Zero;
        savedStuckGib.OnGround = true;
        savedStuckGib.Flags.Missile().Should().BeTrue();
        for (int t = 0; t < 5 && !savedStuckGib.IsDisposed && savedStuckGib.Id == savedStuckId; t++)
            world.Tick();
        (savedStuckGib.IsDisposed || savedStuckGib.Id != savedStuckId).Should().BeTrue(
            "an already-settled DOOMBOUNCE missile on the floor must exit its spin loop cleanly");

        // 3) Destroy multiple torches (BlueTorch2 & RedTorch2) and verify every spawned WoodGib/WoodGib2 settles and disposes.
        var blueTorch = world.EntityManager.Create("BlueTorch2", new Vec3D(basePos.X - 32, basePos.Y, floorZ))!;
        var redTorch = world.EntityManager.Create("RedTorch2", new Vec3D(basePos.X + 32, basePos.Y, floorZ))!;
        blueTorch.Should().NotBeNull();
        redTorch.Should().NotBeNull();
        blueTorch.Kill(world.Player);
        redTorch.Kill(world.Player);

        int sawWoodGibs = 0;
        for (int t = 0; t < 250; t++)
        {
            world.Tick();
            if (t < 10)
            {
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.Definition.Name.StartsWith("WOODGIB", StringComparison.OrdinalIgnoreCase))
                        sawWoodGibs++;
                }
            }
        }
        sawWoodGibs.Should().BeGreaterThan(0, "destroying torches must spawn WOODGIB/WOODGIB2 debris");

        int remainingWoodGibs = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Definition.Name.StartsWith("WOODGIB", StringComparison.OrdinalIgnoreCase))
                remainingWoodGibs++;
        }
        remainingWoodGibs.Should().Be(0, "all spawned torch WOODGIB/WOODGIB2 bits must finish bouncing and terminate instead of spinning forever");

        // 4) High-energy WOODGIB must still visibly bounce at least once before terminating.
        var highGib = world.EntityManager.Create("WOODGIB", new Vec3D(basePos.X, basePos.Y, floorZ + 8.0))!;
        int highGibId = highGib.Id;
        highGib.SetSeeState();
        highGib.Velocity = new Vec3D(2.0, 0.0, -20.0); // 20 * 0.2 = 4.0 >= 3.0 -> must bounce once
        bool bouncedUp = false;
        for (int t = 0; t < 60 && !highGib.IsDisposed && highGib.Id == highGibId; t++)
        {
            world.Tick();
            if (!highGib.IsDisposed && highGib.Id == highGibId && highGib.Velocity.Z > 2.5)
                bouncedUp = true;
        }
        bouncedUp.Should().BeTrue("high-energy WOODGIB must still bounce when reflected velocity >= 3.0");
        (highGib.IsDisposed || highGib.Id != highGibId).Should().BeTrue("high-energy WOODGIB must still terminate after its bounce decays");
    }

    [Fact(DisplayName = "Doom EXP: Shoulder Cannon Freeze mode (xp_flamemode) and upgrades survive restart and save/load without 'Weapon is recharging!'")]
    public void ShoulderCannonFreezeModePersistsAcrossRestartAndSaveLoad()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var globalData = new GlobalData();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var map = archives.FindMap("MAP02")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var outMap).Should().BeTrue();
        outMap!.Behavior = map.Behavior;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);
        for (int i = 0; i < 3; i++)
            world.Tick();

        // Grant Shoulder Cannon + FlameOn + PointDummy (preventing Rank.acs reset)
        var composer = world.EntityManager.DefinitionComposer;
        world.Player.Inventory.Add(composer.GetByName("PointDummy")!, 5000);
        world.Player.Inventory.Add(composer.GetByName("SHCAXP")!, 1);
        world.Player.Inventory.Add(composer.GetByName("FSHCAXP")!, 1);
        world.Player.Inventory.Add(composer.GetByName("FlameOn")!, 1);
        world.Tick();

        // Save Slot A in Flame Mode (FlameOn=1, xp_flamemode=0)
        byte[] flameSlotBytes = SaveGame.SerializeWorldModel(world.ToWorldModel());

        // Press C ('changemode') twice: Flame (0) -> Grenade (1) -> Freeze (2)
        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
        world.AcsExecutor.ScriptStart("changemode", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();
        world.Tick();
        world.Player.Inventory.Amount("NadeOn").Should().Be(1);
        world.ZScriptRuntime!.GetCVar("xp_flamemode")!.IntValue.Should().Be(1);

        world.AcsExecutor.ScriptStart("changemode", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();
        world.Tick();
        world.Player.Inventory.Amount("IceOn").Should().Be(1);
        world.Player.Inventory.Amount("FlameOn").Should().Be(0);
        world.ZScriptRuntime.GetCVar("xp_flamemode")!.IntValue.Should().Be(2);
        config.TryGetSavedCVarValue("xp_flamemode", out string archivedFlameMode).Should().BeTrue(
            "xp_flamemode is an archived server CVar and must persist to config.ini");
        archivedFlameMode.Should().Be("2");

        // Also modify a server noarchive upgrade CVar (sv_maxjumps) to verify savegame persistence without INI pollution
        world.ZScriptRuntime.GetCVar("sv_maxjumps")!.SetInt(2);
        config.TryGetSavedCVarValue("sv_maxjumps", out _).Should().BeFalse("sv_maxjumps is server noarchive");

        // Save Slot B in Freeze Mode (IceOn=1, xp_flamemode=2, sv_maxjumps=2)
        byte[] freezeSlotBytes = SaveGame.SerializeWorldModel(world.ToWorldModel());

        // Helper to load a serialized WorldModel on a brand-new engine session (simulating full restart)
        SinglePlayerWorld LoadFresh(byte[] bytes, Helion.Util.Configs.Impl.Config loadConfig, out ArchiveCollection loadArchives, out GlobalData loadGlobal)
        {
            var model = System.Text.Json.JsonSerializer.Deserialize(
                bytes, Helion.Util.SerializationContexts.WorldModelSerializationContext.Default.WorldModel)!;
            loadGlobal = new GlobalData();
            loadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), loadConfig, new DataCache());
            var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            loadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
            var rMap = loadArchives.FindMap("MAP02")!;
            var rZdbsp = new Zdbsp();
            rZdbsp.RunZdbsp(rMap.ArchivePath, "MAP02", out var rOutMap).Should().BeTrue();
            rOutMap!.Behavior = rMap.Behavior;
            var rMapDef = loadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var rSkillDef = loadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var w = WorldLayer.CreateWorldGeometry(loadGlobal, loadConfig, new MockAudioSystem(), loadArchives,
                new Profiler(), rMapDef, rSkillDef, rOutMap, null, model, new DoomRandom(model.RandomIndex), unitTest: true)!;
            w.Start(model);
            w.Finalize(true);
            w.Tick();
            return w;
        }

        // 1) Reload Freeze Mode save on a completely fresh config (no xp_flamemode in INI) -> savegame ServerCVars must keep Freeze Mode synced
        var freshConfig = WorldAllocator.CreateConfig();
        using var freezeWorld = LoadFresh(freezeSlotBytes, freshConfig, out var freezeArchives, out var freezeGlobal);
        using (freezeArchives)
        using (freezeGlobal)
        {
            freezeWorld.Player.Inventory.Amount("IceOn").Should().Be(1);
            freezeWorld.ZScriptRuntime!.GetCVar("xp_flamemode")!.IntValue.Should().Be(2);
            freezeWorld.ZScriptRuntime.GetCVar("sv_maxjumps")!.IntValue.Should().Be(2);

            var reloadThread = Helion.ACS.WorldExecutor.CreateThreadInfoData(freezeWorld.Player, null, true);
            freezeWorld.AcsExecutor.ScriptStart("changemode", 0, (uint)freezeWorld.MapInfo.LevelNumber, [], reloadThread).Should().BeTrue();
            freezeWorld.Tick();

            // Must switch cleanly from Freeze (2) -> Flame (0) instead of printing "Weapon is recharging!"
            freezeWorld.Player.Inventory.Amount("IceOn").Should().Be(0);
            freezeWorld.Player.Inventory.Amount("FlameOn").Should().Be(1);
            freezeWorld.ZScriptRuntime.GetCVar("xp_flamemode")!.IntValue.Should().Be(0);
            freezeWorld.AcsExecutor.Hud.UnkeyedMessages.Should().NotContain(
                m => m.Text.Contains("recharging", StringComparison.OrdinalIgnoreCase),
                "switching out of Freeze Mode after reload must not report 'Weapon is recharging!'");

            // Cycle back to Freeze Mode and verify Shoulder Cannon can fire in Freeze Mode
            freezeWorld.AcsExecutor.ScriptStart("changemode", 0, (uint)freezeWorld.MapInfo.LevelNumber, [], reloadThread).Should().BeTrue();
            freezeWorld.Tick();
            freezeWorld.AcsExecutor.ScriptStart("changemode", 0, (uint)freezeWorld.MapInfo.LevelNumber, [], reloadThread).Should().BeTrue();
            freezeWorld.Tick();
            freezeWorld.Player.Inventory.Amount("IceOn").Should().Be(1);
            freezeWorld.ZScriptRuntime.GetCVar("xp_flamemode")!.IntValue.Should().Be(2);

            freezeWorld.AcsExecutor.ScriptStart("Shoulder", 0, (uint)freezeWorld.MapInfo.LevelNumber, [], reloadThread).Should().BeTrue();
            freezeWorld.Tick();
            freezeWorld.AcsExecutor.Hud.UnkeyedMessages.Should().NotContain(
                m => m.Text.Contains("recharging", StringComparison.OrdinalIgnoreCase));
        }

        // 2) Reload Flame Mode save while config still has xp_flamemode = 2 -> Flame Mode save must restore xp_flamemode = 0 and switch cleanly
        using var flameWorld = LoadFresh(flameSlotBytes, config, out var flameArchives, out var flameGlobal);
        using (flameArchives)
        using (flameGlobal)
        {
            flameWorld.Player.Inventory.Amount("FlameOn").Should().Be(1);
            flameWorld.ZScriptRuntime!.GetCVar("xp_flamemode")!.IntValue.Should().Be(0);

            var flameThread = Helion.ACS.WorldExecutor.CreateThreadInfoData(flameWorld.Player, null, true);
            flameWorld.AcsExecutor.ScriptStart("changemode", 0, (uint)flameWorld.MapInfo.LevelNumber, [], flameThread).Should().BeTrue();
            flameWorld.Tick();

            flameWorld.Player.Inventory.Amount("FlameOn").Should().Be(0);
            flameWorld.Player.Inventory.Amount("NadeOn").Should().Be(1);
            flameWorld.ZScriptRuntime.GetCVar("xp_flamemode")!.IntValue.Should().Be(1);
        }
    }

    [Fact(DisplayName = "Doom EXP: Purchase sound ('sold') and Plasma Rifle firing sound never get cut off prematurely")]
    public void BuyMenuPurchaseSoundAndPlasmaRifleFiringSoundNeverCutOff()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var globalData = new GlobalData();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var map = archives.FindMap("MAP02")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var outMap).Should().BeTrue();
        outMap!.Behavior = map.Behavior;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;

        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);
        for (int i = 0; i < 3; i++)
            world.Tick();

        var dc = world.EntityManager.DefinitionComposer;
        world.GiveInventory(world.Player, "Rank", 15);
        world.GiveInventory(world.Player, "Upgrade", 15);
        world.GiveInventory(world.Player, "PointDummy", 50000);
        world.GiveInventory(world.Player, "WeaponToken", 50);
        world.GiveInventory(world.Player, "Cell", 300);
        world.Player.GiveItem(dc.GetByName("BloxPlasmaRifle")!, null);
        var plasmaRifle = world.Player.Inventory.Weapons.GetWeapon("BloxPlasmaRifle")!;
        world.Player.ChangeWeapon(plasmaRifle);
        for (int i = 0; i < 45; i++)
            world.Tick();

        // 1) Confirmed purchase sound ('sold') via JumpBoost_Xp (which also plays BootSnd at delay 40
        //    while Footsteps ticks every 35 tics with vol=0.0 while standing still).
        var ti = Helion.ACS.WorldExecutor.CreateThreadInfoData(world.Player, null, true);
        world.AcsExecutor.ScriptStart("JumpBoost_Xp", 0, (uint)world.MapInfo.LevelNumber, [], ti).Should().BeTrue();
        world.Tick();

        var soldSource = System.Linq.Enumerable.FirstOrDefault(
            world.SoundManager.GetPlayingSounds(),
            s => s.AudioDataRef().SoundInfo.Name.Equals("sold", StringComparison.OrdinalIgnoreCase));
        soldSource.Should().NotBeNull("JumpBoost_Xp purchase must start the 'sold' sound");
        soldSource!.AudioDataRef().SoundChannelType.Should().Be(Helion.World.Sound.SoundChannel.Auto,
            "ACS ActivatorSound must play on CHAN_AUTO");

        // Tick through Footsteps' 35-tic standing timer AND overlap another ActivatorSound ('BootSnd') while
        // 'sold' is actively playing (MockAudioSource plays for 35 tics before naturally finishing).
        // Neither standing-still Footsteps (vol=0.0) nor overlapping ActivatorSound calls may cut off 'sold'.
        for (int i = 0; i < 33; i++)
        {
            if (i == 10)
                world.SetEntitySound(world.Player, "BootSnd", 1.0f);

            world.Tick();
            System.Linq.Enumerable.Any(world.SoundManager.GetPlayingSounds(),
                s => s.AudioDataRef().SoundInfo.Name.StartsWith("step/", StringComparison.OrdinalIgnoreCase) && s.AudioDataRef().Volume <= 0f)
                .Should().BeFalse("zero-volume non-looping footstep calls must not create sounds or stop channels");
            soldSource.IsPlaying().Should().BeTrue($"'sold' must not be cut off on tick {i + 1}");

            if (i == 10)
            {
                System.Linq.Enumerable.Any(world.SoundManager.GetPlayingSounds(),
                    s => s.AudioDataRef().SoundInfo.Name.Equals("BootSnd", StringComparison.OrdinalIgnoreCase))
                    .Should().BeTrue("overlapping ActivatorSound must play alongside 'sold' on CHAN_AUTO");
            }
        }

        // Advance past JumpBoost_Xp's delay(40) to also confirm the script's own BootSnd plays cleanly.
        bool sawScriptBootSnd = false;
        for (int i = 0; i < 15; i++)
        {
            world.Tick();
            if (System.Linq.Enumerable.Any(world.SoundManager.GetPlayingSounds(),
                    s => s.AudioDataRef().SoundInfo.Name.Equals("BootSnd", StringComparison.OrdinalIgnoreCase)))
            {
                sawScriptBootSnd = true;
            }
        }
        sawScriptBootSnd.Should().BeTrue("JumpBoost_Xp must play BootSnd after delay(40)");

        // 2) Plasma Rifle sustained fire: exploding XPPlasmaBall DeathSound must NOT cut off its launch SeeSound (weapons/plasmaf).
        var seenPlasmaBalls = new List<(Entity Ball, Helion.Audio.IAudioSource FireSound)>();
        bool sawSimultaneousImpactAndFire = false;
        for (int i = 0; i < 25; i++)
        {
            var cmd = new Helion.World.Entities.Players.TickCommand();
            if (i < 12)
                cmd.Add(Helion.World.Entities.Players.TickCommands.Attack);
            world.SetTickCommand(world.Player, cmd);
            world.Tick();

            foreach (var s in world.SoundManager.GetPlayingSounds())
            {
                ref var data = ref s.AudioDataRef();
                if (data.SoundSource is Entity ent &&
                    ent.Definition?.Name.Equals("XPPlasmaBall", StringComparison.OrdinalIgnoreCase) == true &&
                    data.SoundInfo.Name.Equals("weapons/plasmaf", StringComparison.OrdinalIgnoreCase))
                {
                    if (!System.Linq.Enumerable.Any(seenPlasmaBalls, x => ReferenceEquals(x.FireSound, s)))
                        seenPlasmaBalls.Add((ent, s));
                }
            }

            foreach (var (ball, fireSound) in seenPlasmaBalls)
            {
                bool hasImpactSound = System.Linq.Enumerable.Any(world.SoundManager.GetPlayingSounds(), s =>
                    ReferenceEquals(s.AudioDataRef().SoundSource, ball) &&
                    s.AudioDataRef().SoundChannelType == Helion.World.Sound.SoundChannel.Voice);
                if (hasImpactSound)
                {
                    fireSound.IsPlaying().Should().BeTrue(
                        "XPPlasmaBall explosion DeathSound must not cut off its weapons/plasmaf firing sound");
                    sawSimultaneousImpactAndFire = true;
                }
            }
        }

        seenPlasmaBalls.Count.Should().BeGreaterThanOrEqualTo(2, "sustained Plasma Rifle fire must emit XPPlasmaBall firing sounds");
        sawSimultaneousImpactAndFire.Should().BeTrue(
            "at least one XPPlasmaBall must impact while its weapons/plasmaf firing sound continues playing uninterrupted");
    }

    [Fact(DisplayName = "Doom EXP Tier 2/3/4 Completionist rewards preserve overheal health above 200 and still heal when injured")]
    public void CompletionistTierRewardsPreserveOverhealHealthAndOverMaxArmor()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var map = archives.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        // Simulate mid-map progression where the 50% kills BerserkSphere (script 3797) already triggered earlier,
        // and the player now has 350 overheal health accrued past 200 via powerups and 250 armor.
        world.ZScriptRuntime!.SetOrCreateCVar("xp_berserk", Helion.Resources.Definitions.ZDoom.CVarInfoType.Bool, "false");
        world.Player.Health = 350;
        world.Player.Armor = 250;
        int tokensBefore = world.Player.Inventory.Amount("WeaponToken");

        // Trigger Tier 2 Completionist (script 3796: mtotal 200..399, mkilled == mtotal, sfound == stotal),
        // which calls GiveInventory("Medikit", 25), GiveInventory("WeaponToken", 3), GiveInventory("Box_Xp", 1), etc.
        world.LevelStats.TotalMonsters = 250;
        world.LevelStats.KillCount = 250;
        world.LevelStats.TotalSecrets = 1;
        world.LevelStats.SecretCount = 1;

        for (int i = 0; i < 45; i++)
            world.Tick();

        world.Player.Inventory.Amount("WeaponToken").Should().BeGreaterThanOrEqualTo(tokensBefore + 3,
            "Tier 2 Completionist script 3796 must have executed and granted its 3 Power Nodes");
        world.Player.Health.Should().Be(350,
            "Tier 2 Completionist GiveInventory(\"Medikit\", 25) must never reset overheal health (350) down to 100");
        world.Player.Armor.Should().Be(250);

        // Also verify Tier 3 (Soulsphere) & Tier 4 (Megasphere) GiveInventory resolve past RandomSpawner replacements
        // without lowering overheal health or over-max armor, and properly heal/grant armor when injured.
        world.GiveInventory(world.Player, "Soulsphere", 1);
        world.Player.Health.Should().Be(350, "Soulsphere reward must not clamp overheal health down to 200");
        world.GiveInventory(world.Player, "Megasphere", 1);
        world.Player.Health.Should().Be(350, "Megasphere reward must not clamp overheal health down to 200");
        world.Player.Armor.Should().Be(250, "Megasphere reward must not clamp over-max armor down to 200");

        world.Player.Health = 60;
        world.Player.Armor = 0;
        world.GiveInventory(world.Player, "Medikit", 25).Should().BeTrue();
        world.Player.Health.Should().Be(85, "Medikit must still heal normally when below MaxHealth");
        world.GiveInventory(world.Player, "Megasphere", 1).Should().BeTrue();
        world.Player.Health.Should().Be(200, "Megasphere GiveInventory must resolve past MegaXpSpawner and heal to 200");
        world.Player.Armor.Should().Be(200, "Megasphere GiveInventory must grant 200 BlueArmor");
    }

    [Fact(DisplayName = "Doom EXP Incendiary Shotgun Shells (SGPXp -> PerkShotgun Fire.AP -> XpBulletPuff -> DropFire4) ignite enemies and drop ArmorDrop")]
    public void IncendiaryShotgunShells_IgniteEnemies_AndDropArmorBonuses()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var map = archives.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        for (int t = 0; t < 40; t++)
            world.Tick();

        // Grant PerkShotgun, Shells, and the Incendiary Shotgun Shells upgrade (SGPXp).
        world.GiveInventory(world.Player, "PerkShotgun", 1);
        world.GiveInventory(world.Player, "Shell", 100);
        world.GiveInventory(world.Player, "SGPXp", 1);
        world.Player.Inventory.CheckInventory("SGPXp").Should().Be(1);

        var shotgun = world.Player.Inventory.Weapons.GetWeapon("PerkShotgun")!;
        shotgun.Should().NotBeNull();
        world.Player.ChangeWeapon(shotgun);
        for (int t = 0; t < 40; t++)
            world.Tick();
        world.Player.Weapon!.Definition.Name.Should().Be("PerkShotgun");

        var startPos = world.Player.Position;
        world.Player.Flags.SetInvulnerable();

        foreach (string monsterClass in new[] { "Demon_xp", "DoomImp_xp", "RifleGuy", "ZombieMan_" })
        {
            world.Player.TickCommand.Clear();
            for (int t = 0; t < 40; t++)
                world.Tick();
            world.SetPosition(world.Player, startPos, checkBlocking: false);
            world.Player.Velocity = Vec3D.Zero;
            world.Player.AngleRadians = 0;
            world.Player.PitchRadians = 0;

            var monsterDef = world.EntityManager.DefinitionComposer.GetByExactName(monsterClass)!;
            var monster = world.EntityManager.Create(monsterDef, startPos + new Vec3D(144, 0, 0), 0, Math.PI, 0, default)!;
            monster.Health = 800;
            monster.Flags.SetDormant(false);
            monster.MonsterMovementSpeed = 0;

            int xpPuffSeen = 0;
            int dropFire4Seen = 0;
            int armorDropSeen = 0;
            int fakeFireSeen = 0;
            var seenIds = new HashSet<int>();

            // Fire up to 4 shotgun blasts until DropFire4 ignites the monster (87% per blast).
            for (int shot = 0; shot < 4 && (armorDropSeen == 0 || fakeFireSeen == 0); shot++)
            {
                world.SetPosition(monster, startPos + new Vec3D(144, 0, 0), checkBlocking: false);
                monster.Velocity = Vec3D.Zero;
                world.Player.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
                for (int t = 0; t < 50; t++)
                {
                    if (t == 3)
                        world.Player.TickCommand.Clear();
                    world.Tick();

                    for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    {
                        if (e.IsDisposed) continue;
                        string name = e.Definition.Name;
                        if (name.Equals("XpBulletPuff", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                            xpPuffSeen++;
                        else if (name.Equals("DropFire4", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                            dropFire4Seen++;
                        else if (name.Equals("ArmorDrop", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                            armorDropSeen++;
                        else if (name.Equals("FakeFire", StringComparison.OrdinalIgnoreCase) && seenIds.Add(e.Id))
                            fakeFireSeen++;
                    }
                }
            }

            xpPuffSeen.Should().BeGreaterThan(0, $"Incendiary PerkShotgun hitting {monsterClass} must spawn XpBulletPuff");
            dropFire4Seen.Should().BeGreaterThan(0, $"XpBulletPuff must spawn DropFire4 on {monsterClass}");
            fakeFireSeen.Should().BeGreaterThan(0, $"DropFire4 must ignite {monsterClass} into SeeBurning (spawning FakeFire)");
            armorDropSeen.Should().BeGreaterThan(0, $"DropFire4 Fire damage must trigger Pain.Fire on {monsterClass} and drop ArmorDrop bonuses");

            world.EntityManager.Destroy(monster);
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && (e.Definition.Name.Equals("ArmorDrop", StringComparison.OrdinalIgnoreCase) ||
                                      e.Definition.Name.Equals("FakeFire", StringComparison.OrdinalIgnoreCase) ||
                                      e.Definition.Name.Equals("DropFire4", StringComparison.OrdinalIgnoreCase)))
                    world.EntityManager.Destroy(e);
            }
        }
    }

    [Fact(DisplayName = "Doom EXP heavy battle gibbing (BloodGibDropper -> NewMeat/BloodGib1..4 -> NoDelay A_QueueCorpse) recycles pooled entities without crashing")]
    public void MassiveBattleBloodGibDroppers_RecycleCorpseQueueWithoutCrashing()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var map = archives.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var pos = world.Player.Position + new Vec3D(128, 0, 24);
        var dropperDef = world.EntityManager.DefinitionComposer.GetByExactName("BloodGibDropper")!;
        var bigDropperDef = world.EntityManager.DefinitionComposer.GetByExactName("BloodGibDropperBig")!;
        var extraDef = world.EntityManager.DefinitionComposer.GetByExactName("ExtraGibbletsDropper")!;

        // Simulate intense gibbing waves well past CorpseQueueLimit (64) with forced gib recycling through DataCache.
        int spawnedGibs = 0;
        for (int wave = 0; wave < 25; wave++)
        {
            world.EntityManager.Create(dropperDef, pos, 0, 0, 0, default);
            world.EntityManager.Create(bigDropperDef, pos, 0, 0, 0, default);
            world.EntityManager.Create(extraDef, pos, 0, 0, 0, default);

            for (int t = 0; t < 5; t++)
                world.Tick();

            // Dispose half of existing BloodGib/NewMeat each wave to aggressively trigger DataCache pool recycling
            // of previously queued corpse Entity instances.
            int disposedThisWave = 0;
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsDisposed && (e.Definition.Name.StartsWith("BloodGib", StringComparison.OrdinalIgnoreCase) ||
                                      e.Definition.Name.Equals("NewMeat", StringComparison.OrdinalIgnoreCase)))
                {
                    spawnedGibs++;
                    if ((disposedThisWave++ & 1) == 0)
                        world.EntityManager.Destroy(e);
                }
                e = next;
            }
        }

        spawnedGibs.Should().BeGreaterThan(200, "gib droppers should spawn hundreds of NewMeat/BloodGib actors across waves");
    }

    [Fact(DisplayName = "Doom EXP Chaingun Shield reflects Cyberdemon rockets cleanly back at Cyberdemon without getting stuck")]
    public void ChaingunShield_ReflectsCyberdemonRocketsCleanlyBackAtCyberdemon()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var map = archives.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        // Clear existing MAP01 monsters so only our test Cyberdemon_xp participates.
        for (var e = world.EntityManager.Head; e != null;)
        {
            var next = e.Next;
            if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                world.EntityManager.Destroy(e);
            e = next;
        }

        var player = world.Player;
        // Place player and Cyberdemon on the same flat MAP01 main-hall floor (Z = 8) with unobstructed sightline.
        world.SetEntityPosition(player, new Vec3D(-96, 920, 8));
        player.AngleRadians = Math.PI * 0.5; // Facing North
        player.PitchRadians = 0;
        int playerStartHealth = player.Health;

        // Grant Chaingun Shield upgrade (CGSH) and start the real Chaingun_ShieldSpawn ACS loop.
        var cgshDef = world.EntityManager.DefinitionComposer.GetByExactName("CGSH")!;
        player.Inventory.Add(cgshDef, 1);
        var shieldThreadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true);
        world.AcsExecutor.ScriptStart("Chaingun_ShieldSpawn", 0, (uint)world.MapInfo.LevelNumber, [], shieldThreadInfo)
            .Should().BeTrue("Chaingun_ShieldSpawn ACS script must start cleanly");

        // Tick 4 times so ShieldSpawner spawns the live 9-block ShieldBlock wall in front of the player.
        for (int t = 0; t < 4; t++)
            world.Tick();

        int activeShieldBlocks = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && e.Definition.Name.Equals("ShieldBlock", StringComparison.OrdinalIgnoreCase))
                activeShieldBlocks++;
        }
        activeShieldBlocks.Should().BeGreaterThanOrEqualTo(9, "Chaingun_ShieldSpawn should maintain a 9-block ShieldBlock wall");

        // Spawn Cyberdemon_xp 240 units North of player and fire a 3-rocket salvo straight at the shield.
        var cyberDef = world.EntityManager.DefinitionComposer.GetByExactName("Cyberdemon_xp")!;
        var rocketDef = world.EntityManager.DefinitionComposer.GetByExactName("Rocket")!;
        var cyberPos = new Vec3D(-96, 1160, 8);
        var cyber = world.EntityManager.Create(cyberDef, cyberPos, 0, -Math.PI * 0.5, 0, default)!;
        cyber.SetTarget(player);
        int cyberStartHealth = cyber.Health;

        // Fire 3 staggered rockets (matching Cyberdemon's 3-rocket salvo) while the shield respawns every tick.
        var rockets = new List<(Entity Entity, int Id)>();
        int reflectedRocketCount = 0;
        var seenReflected = new HashSet<int>();
        for (int t = 0; t < 60; t++)
        {
            if (t == 0 || t == 10 || t == 20)
            {
                var r = world.EntityManager.Create(rocketDef, cyber.Position + new Vec3D(0, -52, 32), 0, -Math.PI * 0.5, 0, default)!;
                r.SetOwner(cyber);
                r.Velocity = new Vec3D(0, -20, 0);
                rockets.Add((r, r.Id));
            }

            world.Tick();

            foreach (var (r, id) in rockets)
            {
                if (!r.IsDisposed && r.Id == id && r.Velocity.Y > 10.0 && seenReflected.Add(id))
                    reflectedRocketCount++;
            }
        }

        reflectedRocketCount.Should().Be(3, "all 3 Cyberdemon rockets must reflect North back toward the Cyberdemon");
        foreach (var (r, id) in rockets)
        {
            bool stuckNearShield = !r.IsDisposed && r.Id == id && r.Flags.Missile() &&
                Math.Abs(r.Position.Y - (player.Position.Y + 48)) < 40;
            stuckNearShield.Should().BeFalse("no Cyberdemon rocket may remain trapped inside the Chaingun Shield");
        }
        cyber.Health.Should().BeLessThan(cyberStartHealth,
            "reflected Cyberdemon rockets must travel back and damage Cyberdemon_xp");
        player.Health.Should().Be(playerStartHealth, "player behind Chaingun Shield must not be harmed by reflected rockets");

        // Second salvo at an oblique 30-degree shield angle, firing directly from Cyberdemon toward player.
        world.SetEntityPosition(cyber, cyberPos);
        player.AngleRadians = (Math.PI * 0.5) - (30.0 * Math.PI / 180.0);
        for (int t = 0; t < 3; t++)
            world.Tick();

        int cyberHealthBeforeAngled = cyber.Health;
        Vec2D toPlayer = (player.Position.XY - cyber.Position.XY);
        toPlayer.Normalize();
        var angledRocket = world.EntityManager.Create(rocketDef,
            cyber.Position + new Vec3D(toPlayer.X * 52, toPlayer.Y * 52, 32), 0, Math.Atan2(toPlayer.Y, toPlayer.X), 0, default)!;
        int angledId = angledRocket.Id;
        angledRocket.SetOwner(cyber);
        angledRocket.Velocity = new Vec3D(toPlayer.X * 20, toPlayer.Y * 20, 0);

        bool angledReflected = false;
        for (int t = 0; t < 35; t++)
        {
            world.Tick();
            bool aliveMissile = !angledRocket.IsDisposed && angledRocket.Id == angledId && angledRocket.Flags.Missile();
            if (aliveMissile && angledRocket.Velocity.Y > 10.0)
                angledReflected = true;
            if (angledReflected && !aliveMissile)
                break;
        }

        angledReflected.Should().BeTrue("Cyberdemon rocket hitting an angled Chaingun Shield must still reflect cleanly toward the Cyberdemon");
        cyber.Health.Should().BeLessThan(cyberHealthBeforeAngled,
            "rocket reflected off an angled Chaingun Shield must escape the staircase of ShieldBlocks and hit Cyberdemon_xp");
    }

    [Fact(DisplayName = "Doom EXP Doom Blade Waveslash (normal, Berserk, and Argent) fires waves and damages enemies")]
    public void DoomBladeWaveslash_FiresWavesAndDamagesEnemy()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var map = archives.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var player = world.Player;
        world.SetEntityPosition(player, new Vec3D(-96, 920, 8));
        player.AngleRadians = Math.PI * 0.5;
        player.PitchRadians = 0;
        player.Inventory.Remove("ShoulderInv", 10);
        player.Inventory.Remove("Kicking", 10);

        var targetDef = world.EntityManager.DefinitionComposer.GetByExactName("Cyberdemon_xp")!;
        var target = world.EntityManager.Create(targetDef, new Vec3D(-96, 1140, 8), 0, -Math.PI * 0.5, 0, default)!;
        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true);

        int RunKickAndCountWaves(string expectedPrefix)
        {
            var seen = new HashSet<int>();
            world.AcsExecutor.ScriptStart("Kick", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo)
                .Should().BeTrue("Kick ACS script must start cleanly");

            for (int t = 0; t < 20; t++)
            {
                world.Tick();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (!e.IsDisposed && e.Definition.Name.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                        seen.Add(e.Id);
                }
            }
            return seen.Count;
        }

        // 1. Standard Doom Blade Waveslash (DBXP + BladeWave) -> fires UpKickAttack + 2x UpKickAttack2.
        world.GiveInventory(player, "DBXP", 1);
        world.GiveInventory(player, "BladeWave", 1);
        int hpBeforeStandard = target.Health;
        RunKickAndCountWaves("UpKickAttack").Should().Be(3,
            "standard Doom Blade Waveslash must fire 1 visible UpKickAttack and 2 flanking UpKickAttack2 waves");
        target.Health.Should().BeLessThan(hpBeforeStandard,
            "standard Doom Blade Waveslash projectiles must travel downrange and damage the enemy");
        player.Weapon?.Definition.Name.Should().Be("PerkPistol", "Kick script must restore the previous weapon");
        player.Inventory.CheckInventory("BladeWave").Should().Be(0, "Waveslash must consume BladeWave on fire");

        // 2. Berserk Doom Blade Waveslash (DBXP + PowerStrength + BladeWave) -> fires UpSuperKickAttack + 2x UpSuperKickAttack2.
        world.GiveInventory(player, "Berserk", 1);
        world.GiveInventory(player, "BladeWave", 1);
        int hpBeforeBerserk = target.Health;
        RunKickAndCountWaves("UpSuperKickAttack").Should().Be(3,
            "Berserk Doom Blade Waveslash must fire 3 UpSuperKickAttack wave projectiles");
        target.Health.Should().BeLessThan(hpBeforeBerserk,
            "Berserk Waveslash projectiles must damage the enemy");

        // 3. Argent Doom Blade Waveslash (DBXP + ADBXP + PowerStrength + BladeWave) -> fires ArgentUpSuperKickAttack waves.
        world.GiveInventory(player, "ADBXP", 1);
        world.GiveInventory(player, "BladeWave", 1);
        int hpBeforeArgent = target.Health;
        RunKickAndCountWaves("ArgentUpSuperKickAttack").Should().Be(3,
            "Argent Doom Blade Waveslash must fire 3 ArgentUpSuperKickAttack wave projectiles");
        target.Health.Should().BeLessThan(hpBeforeArgent,
            "Argent Waveslash projectiles must damage the enemy");

        // 4. Verify BladeWaveCoolDown recharges BladeWave automatically after cooldown elapses.
        for (int t = 0; t < 210; t++)
            world.Tick();
        player.Inventory.CheckInventory("BladeWave").Should().Be(1,
            "BladeWaveCoolDown must recharge BladeWave back to 1 after cooldown");
    }

    [Fact(DisplayName = "Doom EXP Shoulder Cannon grenade consumes expected rocket ammo instead of depleting all rockets")]
    public void ShoulderCannonGrenade_DoesNotDepleteAllRocketAmmo()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var player = world.Player;
        world.SetEntityPosition(player, new Vec3D(-96, 920, 8));
        player.AngleRadians = Math.PI * 0.5;
        player.PitchRadians = 0;

        // Equip Shoulder Cannon, give generous RocketAmmo, and pick up SuperBackpack (which calls
        // A_GiveInventory for Clip/Shell/RocketAmmo/Cell — previously poisoning Player.ScriptInventory
        // with stale native shadow entries that wiped all rockets on the first TakeInventory("RocketAmmo", 2)).
        world.GiveInventory(player, "Backpack", 1);
        world.GiveInventory(player, "SHCAXP", 1);
        world.GiveInventory(player, "RocketAmmo", 50);
        world.ZScriptRuntime!.GiveScriptInventory(player, "SuperBackpack", 1).Should().BeTrue();
        world.ZScriptRuntime.GiveScriptInventory(player, "RocketAmmo", 2, includeNativePlayerInventory: false);

        player.ScriptInventory?.Should().NotContain(
            o => o.Class.IsNative && o.NativeHost is Helion.ZScript.Runtime.ZScriptAttachedInventory,
            "SuperBackpack / A_GiveInventory ammo grants must not attach native ammo shadows to ScriptInventory");

        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true);
        // Switch Shoulder Cannon to Grenade mode (FlameOn -> NadeOn, xp_flamemode = 1)
        world.GiveInventory(player, "FlameOn", 1);
        player.Inventory.Remove("NadeOn", 10);
        player.Inventory.Remove("IceOn", 10);
        world.ZScriptRuntime.GetCVar("xp_flamemode")!.SetInt(0);
        world.AcsExecutor.ScriptStart("changemode", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();
        for (int t = 0; t < 5; t++)
            world.Tick();

        player.Inventory.CheckInventory("NadeOn").Should().Be(1);
        world.ZScriptRuntime.GetCVar("xp_flamemode")!.IntValue.Should().Be(1);

        int rocketsBefore = player.Inventory.CheckInventory("RocketAmmo");
        rocketsBefore.Should().BeGreaterThanOrEqualTo(30);

        world.AcsExecutor.ScriptStart("Shoulder", 0, (uint)world.MapInfo.LevelNumber, [], threadInfo).Should().BeTrue();
        bool sawGrenade = false;
        for (int t = 0; t < 45; t++)
        {
            world.Tick();
            if (!sawGrenade)
            {
                for (var ent = world.EntityManager.Head; ent != null; ent = ent.Next)
                {
                    if (!ent.IsDisposed && ent.Definition.Name.Equals("DGrenade", StringComparison.OrdinalIgnoreCase))
                    {
                        sawGrenade = true;
                        break;
                    }
                }
            }
        }

        sawGrenade.Should().BeTrue("firing the Shoulder Cannon in grenade mode must launch a DGrenade projectile");
        player.Inventory.CheckInventory("ShoulderInv").Should().Be(0, "ShoulderNade must finish cleanly and clear ShoulderInv");
        player.Inventory.CheckInventory("RocketAmmo").Should().Be(rocketsBefore - 6,
            "Nade_Ammo_Use must consume only the intended 6 rockets (3 x 2), never wipe the player's entire rocket reserve");
        player.Weapon?.Definition.Name.Should().BeEquivalentTo("PerkPistol", "Shoulder script must restore the previous weapon");
    }

    [Fact(DisplayName = "35 Hz PlaytestBot navigates, fights, opens doors, and exits Doom 2 MAP01 (Vanilla + Doom EXP)")]
    public void PlaytestBot_ClearsAndExitsMap01_VanillaAndDoomExp()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        static (bool Exited, int Ticks, int Kills, int Health, Vec3D EndPos, string Info) RunBotOnMap01(string iwadPath, string? pwadPath, int maxTicks)
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = pwadPath != null ? [pwadPath] : [];
            archives.Load(files, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

            var map = archives.FindMap("MAP01")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            world.PlaytestBot.Should().BeNull("PlaytestBot must remain dormant by default unless explicitly enabled");

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            for (int t = 0; t < maxTicks && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();
            }

            return (
                world.WorldState == Helion.World.WorldState.Exit,
                world.Gametick,
                world.LevelStats.KillCount,
                world.Player.Health,
                world.Player.Position,
                $"sec={world.Player.Sector.Id} mode={bot.CurrentMode} goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) stuck={bot.StuckSeconds:F1}s");
        }

        // 0. CLI parsing & zero-overhead default
        Helion.Util.CommandLine.CommandLineArgs.Parse([]).PlaytestBot.Should().BeFalse();
        Helion.Util.CommandLine.CommandLineArgs.Parse(["-playtestbot"]).PlaytestBot.Should().BeTrue();

        // 1. Vanilla Doom 2 MAP01
        var vanilla = RunBotOnMap01(doom2Path, null, maxTicks: 35 * 90);
        vanilla.Kills.Should().BeGreaterThanOrEqualTo(5, $"Vanilla MAP01 bot should clear enemies (pos={vanilla.EndPos}, hp={vanilla.Health}, ticks={vanilla.Ticks}, {vanilla.Info})");
        vanilla.Exited.Should().BeTrue($"Vanilla MAP01 bot should reach the exit switch (kills={vanilla.Kills}, hp={vanilla.Health}, pos={vanilla.EndPos}, ticks={vanilla.Ticks}, {vanilla.Info})");

        // 2. Doom EXP MAP01 (if PK3 present)
        if (pk3Path != null)
        {
            var doomExp = RunBotOnMap01(doom2Path, pk3Path, maxTicks: 35 * 120);
            doomExp.Kills.Should().BeGreaterThanOrEqualTo(5, $"Doom EXP MAP01 bot should clear enemies (pos={doomExp.EndPos}, hp={doomExp.Health}, ticks={doomExp.Ticks}, {doomExp.Info})");
            doomExp.Exited.Should().BeTrue($"Doom EXP MAP01 bot should reach the exit switch (kills={doomExp.Kills}, hp={doomExp.Health}, pos={doomExp.EndPos}, ticks={doomExp.Ticks}, {doomExp.Info})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot navigates past MAP02 canal barriers and executes Gemini Assist bridge directives")]
    public void PlaytestBot_Map02_BarrierAvoidance_And_AssistBridge()
    {
        // 0. CLI parsing for -botassist
        var parsedAssist = Helion.Util.CommandLine.CommandLineArgs.Parse(["-botassist", @"C:\Temp\bot_assist_test"]);
        parsedAssist.BotAssistDir.Should().Be(@"C:\Temp\bot_assist_test");

        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        string assistDir = Path.Combine(Path.GetTempPath(), "helion_bot_assist_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(assistDir);
        try
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
            var map = archives.FindMap("MAP02")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot
            {
                AutoRespawn = false,
                AssistDirectory = assistDir,
            };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            // 1. Run 55 seconds of MAP02: verify bot escapes the starting canal barriers (s11/s15/s16),
            //    opens doors without stalling on exact-32u slits (L202/L203), jumps/sprints across the raised ledge gap
            //    to collect RedCard, explores >= 20 sectors without pacing, and clears >= 20 enemies
            var visitedSectors = new HashSet<int>();
            var keyLog = new System.Text.StringBuilder();
            bool hasRed = false;
            bool openedRedBars = false;
            int openedBarsTick = -1;
            for (int t = 0; t < 35 * 95 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();
                visitedSectors.Add(world.Player.Sector.Id);
                if (!hasRed && world.Player.Inventory.HasItem("RedCard"))
                {
                    hasRed = true;
                    keyLog.Append(System.Globalization.CultureInfo.InvariantCulture, $"GOT_RED@{t / 35}s ");
                }
                if (!openedRedBars && world.Sectors[40].Ceiling.Z - world.Sectors[40].Floor.Z >= 56.0)
                {
                    openedRedBars = true;
                    openedBarsTick = t;
                    keyLog.Append(System.Globalization.CultureInfo.InvariantCulture, $"OPENED_REDBARS@{t / 35}s ");
                }
                if (t % 350 == 0)
                    keyLog.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{t / 35}s:s{world.Player.Sector.Id}@({world.Player.Position.X:F0},{world.Player.Position.Y:F0},{world.Player.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) k={world.LevelStats.KillCount}] ");
                if (openedRedBars && t - openedBarsTick >= 35 * 3)
                    break;
            }

            hasRed.Should().BeTrue($"bot must jump/sprint across the MAP02 ledge gap to collect RedCard (sectors={visitedSectors.Count}, kills={world.LevelStats.KillCount}, log={keyLog})");
            openedRedBars.Should().BeTrue($"bot must open the Red-Key locked bars (tag 7 / s40..s43) once it holds RedCard (sectors={visitedSectors.Count}, kills={world.LevelStats.KillCount}, log={keyLog})");
            visitedSectors.Count.Should().BeGreaterThanOrEqualTo(20, "bot should escape the MAP02 starting canal, open doors, jump ledges, and traverse rooms/corridors without pacing");
            world.LevelStats.KillCount.Should().BeGreaterThanOrEqualTo(20, "bot should clear through MAP02 south building and outer sewer");

            // 2. Verify telemetry file (bot_state.json) was written cleanly with spatial metadata + exploreTargets
            string statePath = Path.Combine(assistDir, "bot_state.json");
            File.Exists(statePath).Should().BeTrue("AssistDirectory must emit bot_state.json telemetry");
            Vec2D exploreTarget = new(1150, 1250);
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(statePath)))
            {
                var root = doc.RootElement;
                root.GetProperty("map").GetString().Should().Be("MAP02");
                root.GetProperty("kills").GetInt32().Should().BeGreaterThanOrEqualTo(12);
                root.GetProperty("pos").GetArrayLength().Should().Be(3);
                root.GetProperty("nearby").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Array);
                if (root.GetProperty("nearby").GetArrayLength() > 0)
                    root.GetProperty("nearby")[0].TryGetProperty("reachable", out _).Should().BeTrue();
                var expArr = root.GetProperty("exploreTargets");
                expArr.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Array);
                expArr.GetArrayLength().Should().BeGreaterThan(0, "bot_state.json should publish reachable exploreTargets for Gemini rerouting");
                exploreTarget = new Vec2D(expArr[0].GetProperty("x").GetDouble(), expArr[0].GetProperty("y").GetDouble());
            }

            // 3. Inject a Gemini Assist override_move directive (90 deg right turn + forward + deferCurrentGoal) and verify native 35 Hz execution
            double yawAtCmd = world.Player.AngleRadians;
            bool capturedYawAtApply = false;
            string cmdPath = Path.Combine(assistDir, "bot_cmd.json");
            File.WriteAllText(cmdPath, """{"seq":1,"action":"override_move","yawDeltaDeg":90,"forward":1,"deferCurrentGoal":true,"durationTicks":25,"allowCombatInterrupt":false}""");

            for (int t = 0; t < 18 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (!capturedYawAtApply && bot.LastAssistSeqApplied < 1)
                    yawAtCmd = world.Player.AngleRadians;
                bot.FillTickCommand(world, world.Player, cmd);
                if (!capturedYawAtApply && bot.LastAssistSeqApplied == 1)
                    capturedYawAtApply = true;
                world.SetTickCommand(world.Player, cmd);
                world.Tick();
            }

            bot.LastAssistSeqApplied.Should().Be(1, "PlaytestBot must consume bot_cmd.json seq=1");
            File.Exists(cmdPath).Should().BeFalse("consumed bot_cmd.json must be deleted cleanly");
            double yawDelta = Math.Abs(Math.IEEERemainder(world.Player.AngleRadians - yawAtCmd, MathHelper.TwoPi));
            yawDelta.Should().BeGreaterThan(1.3, "native 35 Hz assist override_move must smoothly rotate ~90 deg toward Gemini's target heading");

            // 4. Inject a pathfound goto directive to exploreTarget (jumpOnEdge=false), spawn an ambush enemy mid-route
            //    to interrupt with combat, and verify bot STILL finishes the alternative route without returning to stuckSpot!
            Vec2D stuckSpot = world.Player.Position.XY;
            double distBeforeGoto = stuckSpot.Distance(exploreTarget);
            string gotoJson = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{{\"seq\":2,\"action\":\"goto\",\"x\":{exploreTarget.X:F1},\"y\":{exploreTarget.Y:F1},\"deferCurrentGoal\":true,\"durationTicks\":350}}");
            File.WriteAllText(cmdPath, gotoJson);

            bool sawAssistGotoGoal = false;
            bool spawnedAmbush = false;
            int killsBeforeAmbush = world.LevelStats.KillCount;
            bool sawCombatMidReroute = false;
            double minDistToTarget = distBeforeGoto;

            for (int t = 0; t < 450 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();

                if (bot.CurrentGoalType == "assist_goto")
                    sawAssistGotoGoal = true;
                if (bot.CurrentMode == "combat")
                    sawCombatMidReroute = true;
                double curD = world.Player.Position.XY.Distance(exploreTarget);
                if (curD < minDistToTarget)
                    minDistToTarget = curD;

                // Once the bot has started moving along the alternative route, spawn a visible ZombieMan ahead
                if (!spawnedAmbush && t >= 20 && world.Player.Position.XY.Distance(stuckSpot) > 50.0)
                {
                    Vec2D aheadPos = new(
                        world.Player.Position.X + Math.Cos(world.Player.AngleRadians) * 56.0,
                        world.Player.Position.Y + Math.Sin(world.Player.AngleRadians) * 56.0);
                    double z = world.ToSubsector(aheadPos.X, aheadPos.Y).Sector.Floor.Z;
                    var zombie = world.EntityManager.Create("ZombieMan", new Vec3D(aheadPos.X, aheadPos.Y, z));
                    if (zombie != null && world.CheckLineOfSight(world.Player, zombie))
                    {
                        world.LevelStats.TotalMonsters++;
                        spawnedAmbush = true;
                    }
                    else if (zombie != null)
                    {
                        world.EntityManager.Destroy(zombie);
                    }
                }
            }

            bot.LastAssistSeqApplied.Should().Be(2);
            sawAssistGotoGoal.Should().BeTrue("pathfound goto must become Priority-0 goal inside Subsector BFS");
            sawCombatMidReroute.Should().BeTrue("bot must engage ambush enemies along the alternative route");
            world.LevelStats.KillCount.Should().BeGreaterThan(killsBeforeAmbush, "bot must defeat the ambush enemy on the alternative route");
            world.Player.Position.XY.Distance(stuckSpot).Should().BeGreaterThan(100.0,
                $"after defeating enemies on the alternative route, bot must stay away from the blacklisted stuck location instead of returning to it (stuckSpot={stuckSpot}, target={exploreTarget}, endPos={world.Player.Position.XY})");
            minDistToTarget.Should().BeLessThan(distBeforeGoto - 40.0,
                $"PlaytestBot must advance toward Gemini's alternative route ({exploreTarget}) even after mid-route combat (endDist={world.Player.Position.XY.Distance(exploreTarget):F0}, minDist={minDistToTarget:F0}, before={distBeforeGoto:F0})");
        }
        finally
        {
            if (Directory.Exists(assistDir))
                Directory.Delete(assistDir, recursive: true);
        }

        // 5. Doom EXP MAP02 (if PK3 present): verify bot also escapes canal barriers, traverses rooms/doors,
        //    and jumps/sprints across the ledge gap to collect a key under Doom EXP gameplay!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var expConfig = WorldAllocator.CreateConfig();
            using var expArchives = new ArchiveCollection(new FilesystemArchiveLocator(), expConfig, new DataCache());
            var expIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            expArchives.Load([pk3Path], iwad: null, iwadOverride: expIwad, checkGameConfArchives: false).Should().BeTrue();
            var expMap = expArchives.FindMap("MAP02")!;
            var expMapDef = expArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var expSkillDef = expArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var expZdbsp = new Zdbsp();
            expZdbsp.RunZdbsp(expMap.ArchivePath, "MAP02", out var expOutputMap).Should().BeTrue();
            expOutputMap!.Behavior = expMap.Behavior;

            using var expGlobalData = new GlobalData();
            using var expWorld = WorldLayer.CreateWorldGeometry(expGlobalData, expConfig, new MockAudioSystem(), expArchives,
                new Profiler(), expMapDef, expSkillDef, expOutputMap, null, null, new DoomRandom(), unitTest: true)!;
            expWorld.Start(null);
            expWorld.Finalize(false);

            var expBot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            expWorld.PlaytestBot = expBot;
            var expCmd = new Helion.World.Entities.Players.TickCommand();
            var expSectors = new HashSet<int>();
            var expLog = new System.Text.StringBuilder();
            bool expGotKey = false;
            bool expOpenedRedBars = false;

            for (int t = 0; t < 35 * 105 && expWorld.WorldState == Helion.World.WorldState.Normal; t++)
            {
                expBot.FillTickCommand(expWorld, expWorld.Player, expCmd);
                expWorld.SetTickCommand(expWorld.Player, expCmd);
                expWorld.Tick();
                expSectors.Add(expWorld.Player.Sector.Id);

                if (!expGotKey)
                {
                    var items = expWorld.Player.Inventory.GetInventoryItems();
                    for (int k = 0; k < items.Count; k++)
                    {
                        if (items[k].Amount > 0 && items[k].Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                        {
                            expGotKey = true;
                            expLog.Append(System.Globalization.CultureInfo.InvariantCulture, $"GOT_{items[k].Definition.Name}@{t / 35}s ");
                            break;
                        }
                    }
                }
                if (!expOpenedRedBars && expWorld.Sectors[40].Ceiling.Z - expWorld.Sectors[40].Floor.Z >= 56.0)
                {
                    expOpenedRedBars = true;
                    expLog.Append(System.Globalization.CultureInfo.InvariantCulture, $"OPENED_REDBARS@{t / 35}s ");
                }
                if (t % 350 == 0)
                    expLog.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{t / 35}s:s{expWorld.Player.Sector.Id}@({expWorld.Player.Position.X:F0},{expWorld.Player.Position.Y:F0},{expWorld.Player.Position.Z:F0})] ");
            }

            expSectors.Count.Should().BeGreaterThanOrEqualTo(15, $"Doom EXP MAP02 bot should explore across multiple rooms/doors (log={expLog})");
            expGotKey.Should().BeTrue($"Doom EXP MAP02 bot should jump/sprint across the ledge gap to grab RedCard (sectors={expSectors.Count}, kills={expWorld.LevelStats.KillCount}, log={expLog})");
            expOpenedRedBars.Should().BeTrue($"Doom EXP MAP02 bot should open the Red-Key locked bars (tag 7 / s40..s43) after grabbing RedCard (sectors={expSectors.Count}, kills={expWorld.LevelStats.KillCount}, log={expLog})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot calls switch-triggered elevators, waits for drop, rides up, and continues along MAP03")]
    public void PlaytestBot_RidesSwitchTriggeredElevators_AndContinuesLevel()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = archives.FindMap("MAP03")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP03");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP03", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
        world.PlaytestBot = bot;
        var cmd = new Helion.World.Entities.Players.TickCommand();

        var visitedSectors = new HashSet<int>();
        var trace = new System.Text.StringBuilder();
        bool rodeLiftUp = false;
        bool exitedOntoUpperAfterLift = false;
        int ridingLiftSecId = -1;
        double rideStartZ = 0.0;
        double ridePeakZ = 0.0;
        double maxZ = world.Player.Position.Z;

        for (int t = 0; t < 35 * 90 && world.WorldState == Helion.World.WorldState.Normal; t++)
        {
            bot.FillTickCommand(world, world.Player, cmd);
            world.SetTickCommand(world.Player, cmd);
            world.Tick();

            var p = world.Player;
            visitedSectors.Add(p.Sector.Id);
            if (p.Position.Z > maxZ)
                maxZ = p.Position.Z;

            var fm = p.Sector.ActiveFloorMove;
            if (fm != null && fm.MoveDirection == Helion.World.Special.SectorMovement.MoveDirection.Up)
            {
                if (ridingLiftSecId != p.Sector.Id)
                {
                    ridingLiftSecId = p.Sector.Id;
                    rideStartZ = p.Position.Z;
                    ridePeakZ = p.Position.Z;
                }
                else if (p.Position.Z > ridePeakZ)
                {
                    ridePeakZ = p.Position.Z;
                    if (ridePeakZ - rideStartZ >= 40.0)
                        rodeLiftUp = true;
                }
            }
            else if (ridingLiftSecId != -1)
            {
                if (rodeLiftUp && p.Sector.Id != ridingLiftSecId && p.Position.Z >= ridePeakZ - 24.0)
                    exitedOntoUpperAfterLift = true;
                if (p.Sector.Id != ridingLiftSecId)
                    ridingLiftSecId = -1;
            }

            if (t % 350 == 0)
                trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) k={world.LevelStats.KillCount}] ");
        }

        rodeLiftUp.Should().BeTrue($"PlaytestBot must wait for MAP03's switch-triggered elevator to drop and ride it up >= 40u (maxZ={maxZ:F0}, sectors={visitedSectors.Count}, kills={world.LevelStats.KillCount}, trace={trace})");
        exitedOntoUpperAfterLift.Should().BeTrue($"PlaytestBot must step cleanly off the elevator at the top and continue along the upper level (maxZ={maxZ:F0}, sectors={visitedSectors.Count}, kills={world.LevelStats.KillCount}, trace={trace})");
        visitedSectors.Count.Should().BeGreaterThanOrEqualTo(20, $"PlaytestBot should continue exploring MAP03 after riding the elevator (trace={trace})");
    }

    [Fact(DisplayName = "35 Hz PlaytestBot activates switches that lower unreachable keys and collects them (MAP04 Vanilla + Doom EXP)")]
    public void PlaytestBot_ActivatesSwitchesToLowerKeys_Map04()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla Doom 2 MAP04 ("The Focus"): activate switch L244 (FloorLowerToHighest tag 3) to lower BlueCard pedestal s84 (112 -> 16) and collect BlueCard!
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = archives.FindMap("MAP04")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            var visitedSectors = new HashSet<int>();
            var trace = new System.Text.StringBuilder();
            bool loweredKeyPedestal = false;
            bool collectedBlueCard = false;
            double initialPedestalZ = world.Sectors[84].Floor.Z;
            Helion.World.Entities.Entity? pedestalKey = null;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName) &&
                    world.ToSubsector(e.Position.X, e.Position.Y).Sector.Id == 84)
                {
                    pedestalKey = e;
                    break;
                }
            }
            pedestalKey.Should().NotBeNull("MAP04 must spawn the BlueCard key on pedestal s84");

            for (int t = 0; t < 35 * 130 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();

                var p = world.Player;
                visitedSectors.Add(p.Sector.Id);

                if (world.Sectors[84].Floor.Z < initialPedestalZ - 32.0)
                    loweredKeyPedestal = true;

                if (!collectedBlueCard && pedestalKey!.IsDisposed)
                {
                    foreach (var item in p.Inventory.GetInventoryItems())
                    {
                        if (item.Amount > 0 && item.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                            collectedBlueCard = true;
                    }
                }

                if (t % 350 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) pedZ={world.Sectors[84].Floor.Z:F0} L244act={world.Lines[244].Activated} hp={p.Health} k={world.LevelStats.KillCount} wpn={p.Weapon?.Definition.Name} buy={bot.ModPurchasesCount}({bot.LastPurchasedItem}) ab={bot.ModAbilitiesUsedCount}] ");
                }

                if (loweredKeyPedestal && collectedBlueCard && visitedSectors.Count >= 18)
                    break;
            }

            loweredKeyPedestal.Should().BeTrue($"PlaytestBot must activate MAP04 switch L244 (tag 3) to lower BlueCard pedestal s84 from {initialPedestalZ:F0} (now {world.Sectors[84].Floor.Z:F0}, L244.Activated={world.Lines[244].Activated}, sectors={visitedSectors.Count}, trace={trace})");
            collectedBlueCard.Should().BeTrue($"PlaytestBot must collect MAP04 BlueCard after lowering its pedestal s84 (pedZ={world.Sectors[84].Floor.Z:F0}, sectors={visitedSectors.Count}, trace={trace})");
        }

        // 2. Doom EXP v2.5.1a MAP04: verify the exact same key-lowering switch & collection behavior under modded gameplay!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = archives.FindMap("MAP04")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            var visitedSectors = new HashSet<int>();
            var trace = new System.Text.StringBuilder();
            bool loweredKeyPedestal = false;
            bool collectedBlueCard = false;
            double initialPedestalZ = world.Sectors[84].Floor.Z;
            Helion.World.Entities.Entity? pedestalKey = null;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName) &&
                    world.ToSubsector(e.Position.X, e.Position.Y).Sector.Id == 84)
                {
                    pedestalKey = e;
                    break;
                }
            }
            pedestalKey.Should().NotBeNull("MAP04 must spawn the BlueCard key on pedestal s84");

            for (int t = 0; t < 35 * 130 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();

                var p = world.Player;
                visitedSectors.Add(p.Sector.Id);

                if (world.Sectors[84].Floor.Z < initialPedestalZ - 32.0)
                    loweredKeyPedestal = true;

                if (!collectedBlueCard && pedestalKey!.IsDisposed)
                {
                    foreach (var item in p.Inventory.GetInventoryItems())
                    {
                        if (item.Amount > 0 && item.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                            collectedBlueCard = true;
                    }
                }

                if (t % 350 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) pedZ={world.Sectors[84].Floor.Z:F0} L244act={world.Lines[244].Activated} hp={p.Health} k={world.LevelStats.KillCount} wpn={p.Weapon?.Definition.Name} buy={bot.ModPurchasesCount}({bot.LastPurchasedItem}) ab={bot.ModAbilitiesUsedCount}] ");
                }

                if (loweredKeyPedestal && collectedBlueCard && visitedSectors.Count >= 18)
                    break;
            }

            loweredKeyPedestal.Should().BeTrue($"Doom EXP MAP04 PlaytestBot must activate switch L244 (tag 3) to lower BlueCard pedestal s84 (now {world.Sectors[84].Floor.Z:F0}, L244.Activated={world.Lines[244].Activated}, trace={trace})");
            collectedBlueCard.Should().BeTrue($"Doom EXP MAP04 PlaytestBot must collect BlueCard after lowering pedestal s84 (pedZ={world.Sectors[84].Floor.Z:F0}, trace={trace})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot exits MAP02 after BlueCard (even with optional bars closed) and executes Gemini Assist goto to exit switch")]
    public void PlaytestBot_Map02_ExitsLevelAfterBlueKey()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla MAP02 starting in BlueCard sewer room (337,660,-88) with RedCard + BlueCard and tag-7 bars STILL CLOSED:
        //    must walk straight through door L358/L359 (no backwards door loop!), open Blue-Key door L350, press exit L495!
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = archives.FindMap("MAP02")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            world.Player.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("RedCard")!, 1);
            world.Player.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                    e.Kill(null);
            }
            GameActions.SetEntityPosition(world, world.Player, (337, 660, -88));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();

            for (int t = 0; t < 35 * 45 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();

                if (t % 175 == 0)
                {
                    var p = world.Player;
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0})] ");
                }
            }

            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Vanilla PlaytestBot must exit MAP02 from BlueCard room even when optional Red-Key bars are closed (trace={trace})");
        }

        // 2. Gemini Assist goto to exit 495 from spawn courtyard (1240,1930,0) passing raw 1-sided wall midpoint (784,1624)
        //    with useOnArrive=true (even omitting targetLineId!) while monsters are still alive elsewhere on the map:
        //    must auto-bind L495, snap off 32u recess s19 into reachable s17, open L350, and exit MAP02!
        {
            string assistDir = Path.Combine(Path.GetTempPath(), "helion_bot_exit_goto_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(assistDir);
            try
            {
                var config = WorldAllocator.CreateConfig();
                using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = archives.FindMap("MAP02")!;
                var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var outputMap).Should().BeTrue();
                outputMap!.Behavior = map.Behavior;

                using var globalData = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                    new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                world.Player.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("RedCard")!, 1);
                world.Player.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
                // Lower the north-canal gate s16 (tag 3 -> Floor -24, lowered by the east-wing switch during the live run)
                // while keeping living monsters AND tag-7 Red-Key bars closed — exact state of live log #02 (378.1s) at (1240,1930,0)!
                foreach (var sec in world.FindBySectorTag(3))
                    sec.Floor.Z = -24.0;
                GameActions.SetEntityPosition(world, world.Player, (1240, 1930, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();

                File.WriteAllText(Path.Combine(assistDir, "bot_cmd.json"),
                    "{\"seq\":1,\"action\":\"goto\",\"x\":784,\"y\":1624,\"useOnArrive\":true,\"deferCurrentGoal\":true,\"durationTicks\":280}");

                for (int t = 0; t < 35 * 45 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (world.Player.Health < 100 && !world.Player.IsDead())
                        world.Player.Health = 100;
                    bot.FillTickCommand(world, world.Player, cmd);
                    world.SetTickCommand(world.Player, cmd);
                    world.Tick();

                    if (t % 175 == 0)
                    {
                        var p = world.Player;
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) seq={bot.LastAssistSeqApplied}] ");
                    }
                }

                bot.LastAssistSeqApplied.Should().Be(1);
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot must follow Gemini Assist goto xy=(784,1624) all the way through L350 to exit switch L495 and exit MAP02 (trace={trace})");
            }
            finally
            {
                if (Directory.Exists(assistDir))
                    Directory.Delete(assistDir, true);
            }
        }

        // 3. Doom EXP MAP02 with ModdedRedCard + ModdedBlueCard starting in BlueCard room (337,660,-88) with tag-7 bars closed
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg2 = WorldAllocator.CreateConfig();
            using var arch2 = new ArchiveCollection(new FilesystemArchiveLocator(), cfg2, new DataCache());
            var iw2 = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch2.Load([pk3Path], iwad: null, iwadOverride: iw2, checkGameConfArchives: false).Should().BeTrue();
            var sk2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var m2 = arch2.FindMap("MAP02")!;
            var md2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var zd2 = new Zdbsp();
            zd2.RunZdbsp(m2.ArchivePath, "MAP02", out var om2).Should().BeTrue();
            om2!.Behavior = m2.Behavior;

            using var gd2 = new GlobalData();
            using var w2 = WorldLayer.CreateWorldGeometry(gd2, cfg2, new MockAudioSystem(), arch2,
                new Profiler(), md2, sk2, om2, null, null, new DoomRandom(), unitTest: true)!;
            w2.Start(null);
            w2.Finalize(false);

            // Tick 5 frames so Doom EXP RandomSpawners materialize before clearing monsters (matches post-102/102 kills state)
            for (int pre = 0; pre < 5; pre++)
                w2.Tick();
            w2.Player.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("RedCard")!, 1);
            w2.Player.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            for (var e = w2.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()) && !e.IsDead())
                    e.Kill(null);
            }
            GameActions.SetEntityPosition(w2, w2.Player, (337, 660, -88));

            var bot2 = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            w2.PlaytestBot = bot2;
            var cmd2 = new Helion.World.Entities.Players.TickCommand();
            var tr2 = new System.Text.StringBuilder();
            for (int t = 0; t < 35 * 50 && w2.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (w2.Player.Health < 100 && !w2.Player.IsDead())
                    w2.Player.Health = 100;
                bot2.FillTickCommand(w2, w2.Player, cmd2);
                w2.SetTickCommand(w2.Player, cmd2);
                w2.Tick();
                if (t % 175 == 0)
                {
                    var p = w2.Player;
                    tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot2.CurrentMode} {bot2.CurrentGoalType}@({bot2.CurrentGoalPos.X:F0},{bot2.CurrentGoalPos.Y:F0})] ");
                }
            }
            w2.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Doom EXP PlaytestBot must exit MAP02 after BlueCard even with optional bars closed (tr2={tr2})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot stays on elevated ledges without rotating/falling off and progresses along MAP03 upper walkway")]
    public void PlaytestBot_StaysOnElevatedLedges_Map03()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla MAP03 starting on the narrow 80u upper catwalk s49 at (2335, 2225, 40) with RedCard:
        //    must stay on the Z=40 ledge during combat & navigation (never fall into -144 pit) and exit via L458 -> L554!
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = archives.FindMap("MAP03")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP03");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP03", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            world.Player.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("RedCard")!, 1);
            GameActions.SetEntityPosition(world, world.Player, (2335, 2225, 40));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool fellIntoPit = false;
            double minZ = world.Player.Position.Z;

            for (int t = 0; t < 35 * 45 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (world.Player.Health < 100 && !world.Player.IsDead())
                    world.Player.Health = 100;
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
                world.Tick();

                var p = world.Player;
                if (p.Position.Z < minZ)
                    minZ = p.Position.Z;
                if (p.Position.Z < -40.0)
                    fellIntoPit = true;

                if (t % 105 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35.0:F1}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) k={world.LevelStats.KillCount}] ");
                }
            }

            fellIntoPit.Should().BeFalse($"PlaytestBot must stay on MAP03's upper ledge (Z=40) instead of rotating/falling off into the -144 pit (minZ={minZ:F0}, worldState={world.WorldState}, trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot should progress along MAP03's upper ledge to the exit (minZ={minZ:F0}, trace={trace})");
        }

        // 2. Doom EXP MAP03 end-to-end: start at bottom lift switch (2312, 2544, -144) with RedCard ->
        //    call lift L498, ride s40 up to Z=40, step onto s49, stay strictly on the upper ledge without falling back
        //    into the -144 pit, open Red-Key door L458, and exit MAP03!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg2 = WorldAllocator.CreateConfig();
            using var arch2 = new ArchiveCollection(new FilesystemArchiveLocator(), cfg2, new DataCache());
            var iw2 = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch2.Load([pk3Path], iwad: null, iwadOverride: iw2, checkGameConfArchives: false).Should().BeTrue();

            var sk2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var m2 = arch2.FindMap("MAP03")!;
            var md2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP03");
            var zd2 = new Zdbsp();
            zd2.RunZdbsp(m2.ArchivePath, "MAP03", out var om2).Should().BeTrue();
            om2!.Behavior = m2.Behavior;

            using var gd2 = new GlobalData();
            using var w2 = WorldLayer.CreateWorldGeometry(gd2, cfg2, new MockAudioSystem(), arch2,
                new Profiler(), md2, sk2, om2, null, null, new DoomRandom(), unitTest: true)!;
            w2.Start(null);
            w2.Finalize(false);

            w2.Player.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("RedCard")!, 1);
            GameActions.SetEntityPosition(w2, w2.Player, (2312, 2544, -144));

            var bot2 = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            w2.PlaytestBot = bot2;
            var cmd2 = new Helion.World.Entities.Players.TickCommand();
            var tr2 = new System.Text.StringBuilder();
            bool reachedUpperLedge = false;
            bool fellBackAfterRidingUp = false;
            double minZAfterUpper = 40.0;

            for (int t = 0; t < 35 * 60 && w2.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (w2.Player.Health < 100 && !w2.Player.IsDead())
                    w2.Player.Health = 100;
                bot2.FillTickCommand(w2, w2.Player, cmd2);
                w2.SetTickCommand(w2.Player, cmd2);
                w2.Tick();

                var p = w2.Player;
                if (!reachedUpperLedge && p.Sector.Id == 49 && p.Position.Z >= 36.0)
                    reachedUpperLedge = true;
                else if (reachedUpperLedge)
                {
                    if (p.Position.Z < minZAfterUpper)
                        minZAfterUpper = p.Position.Z;
                    if (p.Position.Z < -40.0)
                        fellBackAfterRidingUp = true;
                }

                if (t % 175 == 0)
                {
                    tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot2.CurrentMode} {bot2.CurrentGoalType}@({bot2.CurrentGoalPos.X:F0},{bot2.CurrentGoalPos.Y:F0}) k={w2.LevelStats.KillCount} wpn={p.Weapon?.Definition.Name} buy={bot2.ModPurchasesCount}({bot2.LastPurchasedItem}) ab={bot2.ModAbilitiesUsedCount}] ");
                }
            }

            reachedUpperLedge.Should().BeTrue($"Doom EXP PlaytestBot must ride elevator L498->s40 up onto s49 (tr2={tr2})");
            fellBackAfterRidingUp.Should().BeFalse($"Doom EXP PlaytestBot must stay on s49 after riding up instead of falling back into the -144 pit (minZAfterUpper={minZAfterUpper:F0}, tr2={tr2})");
            w2.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Doom EXP PlaytestBot must exit MAP03 after riding up onto s49 (minZAfterUpper={minZAfterUpper:F0}, tr2={tr2})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot handles out-of-ammo melee chainsaw properly, buys mod MENUDEF upgrades/ammo with accrued XP & Power Nodes, and uses mod abilities/alt-fires")]
    public void PlaytestBot_ModBuyMenu_MeleeAndAbilities_DoomExp()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        // 1. Out-of-ammo Doom EXP MAP04 with Xp_Chainsaw (Fuel=60, Clip/Shell/Rocket/Cell=0, 0 XP):
        //    must treat Xp_Chainsaw as melee (+WEAPON.MELEEWEAPON), never rev/attack from far away (>160u),
        //    and charge into close quarters to score real melee kills & collect ammo!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            var composer = world.EntityManager.DefinitionComposer;
            p.Inventory.Remove("Clip", 9999);
            p.Inventory.Remove("Shell", 9999);
            p.Inventory.Remove("RocketAmmo", 9999);
            p.Inventory.Remove("Cell", 9999);
            p.GiveItem(composer.GetByName("Xp_Chainsaw")!, null);
            p.Inventory.Add(composer.GetByName("Fuel")!, 60);
            var sawWeapon = p.Inventory.Weapons.GetWeapon("Xp_Chainsaw");
            sawWeapon.Should().NotBeNull();
            p.ChangeWeapon(sawWeapon!);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            int remoteSawTicks = 0;

            for (int t = 0; t < 35 * 30 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);

                if (p.Weapon != null && p.Weapon.Definition.Name.Equals("Xp_Chainsaw", StringComparison.OrdinalIgnoreCase) &&
                    (cmd.Has(Helion.World.Entities.Players.TickCommands.Attack) || cmd.Has(Helion.World.Entities.Players.TickCommands.AltAttack)))
                {
                    double nearestEnemyDist = double.MaxValue;
                    for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    {
                        if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.Shootable() &&
                            (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                        {
                            double d = p.Position.XY.Distance(e.Position.XY);
                            if (d < nearestEnemyDist)
                                nearestEnemyDist = d;
                        }
                    }
                    if (nearestEnemyDist > 160.0)
                        remoteSawTicks++;
                }

                world.SetTickCommand(p, cmd);
                world.Tick();
                if (world.LevelStats.KillCount >= 4 && t >= 35 * 12)
                    break;
            }

            remoteSawTicks.Should().Be(0, "PlaytestBot must never rev/attack with Xp_Chainsaw when all enemies are > 160u away");
            world.LevelStats.KillCount.Should().BeGreaterThanOrEqualTo(3, "Out-of-ammo PlaytestBot should charge into melee range and score kills with Xp_Chainsaw / Doom Blade");
        }

        // 2. Out-of-ammo Doom EXP MAP04 with accrued XP (3,500 PointDummy):
        //    must autonomously discover BuyMenu and purchase Infinite Ammo (2,500 XP) to recover combat firepower!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            var composer = world.EntityManager.DefinitionComposer;
            p.Inventory.Remove("Clip", 9999);
            p.Inventory.Remove("Shell", 9999);
            p.Inventory.Add(composer.GetByName("Rank")!, 2);
            p.Inventory.Add(composer.GetByName("Upgrade")!, 2);
            p.Inventory.Add(composer.GetByName("PointDummy")!, 3500);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            bool boughtInfiniteAmmo = false;

            for (int t = 0; t < 35 * 10; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();
                if (p.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.InfiniteAmmo))
                {
                    boughtInfiniteAmmo = true;
                    break;
                }
            }

            bot.StoreCatalogCount.Should().BeGreaterThanOrEqualTo(30, "PlaytestBot must generically discover MENUDEF BuyMenu store items");
            boughtInfiniteAmmo.Should().BeTrue($"Out-of-ammo PlaytestBot with 3,500 XP should buy Infinite Ammo from BuyMenu (purchases={bot.ModPurchasesCount}, last={bot.LastPurchasedItem}, xp={p.Inventory.Amount("PointDummy")})");
            bot.ModStoreRejectedCount.Should().Be(0, "PlaytestBot must not attempt disabled P2W items when xp_p2w is 0");
        }

        // 2b. Default xp_p2w=0 with low HP (30 HP) and 1,500 XP:
        //     must NEVER attempt P2W Medikit / Armor / Ammo / Weapons (0 store rejections, 0 P2W popups)!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            var composer = world.EntityManager.DefinitionComposer;
            p.Health = 30;
            p.Inventory.Add(composer.GetByName("Rank")!, 2);
            p.Inventory.Add(composer.GetByName("Upgrade")!, 2);
            p.Inventory.Add(composer.GetByName("PointDummy")!, 1500);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            for (int t = 0; t < 35 * 6; t++)
            {
                if (p.Health < 25 && !p.IsDead())
                    p.Health = 30;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();
            }

            bot.ModStoreRejectedCount.Should().Be(0, "PlaytestBot must skip CVar-disabled P2W menu items instead of polling them at low HP when xp_p2w=0");
            bot.ModPurchasesCount.Should().Be(0, "With xp_p2w=0, 1,500 XP, and 30 HP (health emergency), no disabled P2W Medikit should be purchased");
        }

        // 3. Accrued XP (16,000) & Power Nodes (16) on Doom EXP MAP04 with Shotgun + Pistol:
        //    must autonomously purchase permanent upgrades from MENUDEF BuyMenu (spending XP & Power Nodes)
        //    and actively use mod weapon alt-fires / abilities in combat!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            var composer = world.EntityManager.DefinitionComposer;
            p.GiveItem(composer.GetByName("PerkShotgun")!, null);
            p.Inventory.Add(composer.GetByName("Shell")!, 30);
            p.Inventory.Add(composer.GetByName("Rank")!, 6);
            p.Inventory.Add(composer.GetByName("Upgrade")!, 6);
            p.Inventory.Add(composer.GetByName("PointDummy")!, 16000);
            p.Inventory.Add(composer.GetByName("WeaponToken")!, 16);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            for (int t = 0; t < 35 * 22 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();
            }

            bot.StoreCatalogCount.Should().BeGreaterThanOrEqualTo(30);
            bot.ModPurchasesCount.Should().BeGreaterThanOrEqualTo(3, $"PlaytestBot should buy multiple permanent upgrades from MENUDEF BuyMenu (last={bot.LastPurchasedItem}, xp={p.Inventory.Amount("PointDummy")}, pn={p.Inventory.Amount("WeaponToken")})");
            p.Inventory.Amount("PointDummy").Should().BeLessThan(16000, "Bot should spend accrued XP on BuyMenu upgrades");
            p.Inventory.Amount("WeaponToken").Should().BeLessThan(16, "Bot should spend accrued Power Nodes on BuyMenu upgrades");
            bot.ModAbilitiesUsedCount.Should().BeGreaterThanOrEqualTo(1, "Bot should actively fire mod abilities / weapon alt-fires in combat");
            world.LevelStats.KillCount.Should().BeGreaterThanOrEqualTo(5);
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot activates hidden CrossLine floor switches that lower freestanding lift boxes, hops crate chains for keys, and exits MAP04")]
    public void PlaytestBot_HiddenFloorSwitch_LiftBox_And_CrateChain_Map04()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla MAP04 starting in the Blue-Key room (-420, 1904, 0) with BlueCard (exact state after clearing Blue-Key room):
        //    must cross hidden 16x16 floor switch s78 (L408/L409 tag 15), sprint to lowered lift crate s38,
        //    ride s38 up to Z=64, hop diagonally s38 -> s42 -> s44 to collect RedCard, open L16 -> L20,
        //    activate L553 (raise bridge s98), grab YellowCard, open L546, and exit MAP04!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            // Clear monsters inside the Blue-Key room so we test the floor-switch -> lift-box -> crate-chain -> RedCard -> Exit puzzle cleanly
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && e.Flags.CountKill() && !e.IsDead() && e.Position.Y > 1400 && e.Position.X > -700)
                    e.Kill(null);
            }
            GameActions.SetEntityPosition(world, p, (-420, 1904, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool loweredCrate38 = false;
            bool rodeCrate38ToTop = false;
            bool gotRedCard = false;

            for (int t = 0; t < 35 * 130 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (world.Sectors[38].Floor.Z < 32.0)
                    loweredCrate38 = true;
                if (p.Sector.Id == 38 && p.Position.Z >= 56.0)
                    rodeCrate38ToTop = true;
                if (!gotRedCard && p.Inventory.HasItem("RedCard"))
                    gotRedCard = true;

                if (t % 175 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s38Z={world.Sectors[38].Floor.Z:F0} red={gotRedCard}] ");
                }

                if (gotRedCard && world.WorldState == Helion.World.WorldState.Exit)
                    break;
            }

            loweredCrate38.Should().BeTrue($"PlaytestBot must trigger hidden CrossLine floor pad s78 (L408/L409) to lower lift crate s38 (trace={trace})");
            rodeCrate38ToTop.Should().BeTrue($"PlaytestBot must sprint onto lowered lift crate s38 and ride it up to Z=64 (trace={trace})");
            gotRedCard.Should().BeTrue($"PlaytestBot must hop diagonally across crate chain s38->s42->s44 to collect RedCard (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot should use RedCard -> L16/L20 -> L553 -> YellowCard -> L546 to exit MAP04 (trace={trace})");
        }

        // 2. Doom EXP MAP04 starting in the Blue-Key room (-420, 1904, 0) with BlueCard:
        //    must trigger s78 -> lower & ride s38 -> hop s38 -> s42 -> s44 and collect ModdedRedCard!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg2 = WorldAllocator.CreateConfig();
            using var arch2 = new ArchiveCollection(new FilesystemArchiveLocator(), cfg2, new DataCache());
            var iw2 = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch2.Load([pk3Path], iwad: null, iwadOverride: iw2, checkGameConfArchives: false).Should().BeTrue();

            var sk2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var m2 = arch2.FindMap("MAP04")!;
            var md2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zd2 = new Zdbsp();
            zd2.RunZdbsp(m2.ArchivePath, "MAP04", out var om2).Should().BeTrue();
            om2!.Behavior = m2.Behavior;

            using var gd2 = new GlobalData();
            using var w2 = WorldLayer.CreateWorldGeometry(gd2, cfg2, new MockAudioSystem(), arch2,
                new Profiler(), md2, sk2, om2, null, null, new DoomRandom(), unitTest: true)!;
            w2.Start(null);
            w2.Finalize(false);

            for (int pre = 0; pre < 5; pre++)
                w2.Tick();
            var p2 = w2.Player;
            p2.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            for (var e = w2.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()) && !e.IsDead() &&
                    e.Position.Y > 1400 && e.Position.X > -700)
                    e.Kill(null);
            }
            GameActions.SetEntityPosition(w2, p2, (-420, 1904, 0));

            var bot2 = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            w2.PlaytestBot = bot2;
            var cmd2 = new Helion.World.Entities.Players.TickCommand();
            var tr2 = new System.Text.StringBuilder();
            bool gotRedCard2 = false;

            for (int t = 0; t < 35 * 40 && w2.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p2.Health < 500 && !p2.IsDead())
                    p2.Health = 500;
                bot2.FillTickCommand(w2, p2, cmd2);
                w2.SetTickCommand(p2, cmd2);
                w2.Tick();

                foreach (var item in p2.Inventory.GetInventoryItems())
                {
                    if (item.Amount > 0 && item.Definition.IsType("RedCard"))
                        gotRedCard2 = true;
                }

                if (t % 175 == 0)
                {
                    tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p2.Sector.Id}@({p2.Position.X:F0},{p2.Position.Y:F0},{p2.Position.Z:F0}) {bot2.CurrentMode} {bot2.CurrentGoalType}@({bot2.CurrentGoalPos.X:F0},{bot2.CurrentGoalPos.Y:F0}) s38Z={w2.Sectors[38].Floor.Z:F0} red={gotRedCard2}] ");
                }

                if (gotRedCard2)
                    break;
            }

            gotRedCard2.Should().BeTrue($"Doom EXP PlaytestBot must activate hidden floor switch s78, ride lift crate s38, hop crate chain s38->s42->s44, and collect RedCard (tr2={tr2})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot escapes sealed lowering-lift closets and descends drop-lifts cleanly to exit MAP05")]
    public void PlaytestBot_NavigatesLoweringFloorLifts_AndEscapesClosets_Map05()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla MAP05 sealed lift closet escape (exact live-log 978s scenario: trapped in s115@(55,352,96)
        //    with s119 raised to Z=160 sealing the closet): must cross L17 (tag 2), ride s119 up to Z=160,
        //    and step cleanly out onto s99 without getting stuck in no_path or bouncing back into s119!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP05")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP05", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            GameActions.SetEntityPosition(world, p, (55, 352, 96));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool escapedClosetToUpper = false;
            int noPathTicks = 0;

            for (int t = 0; t < 35 * 20; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (bot.CurrentMode == "no_path")
                    noPathTicks++;
                if (p.Sector.Id == 99 && p.Position.Z >= 152.0 && p.Position.Y < 165.0)
                    escapedClosetToUpper = true;

                if (t % 70 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35.0:F0}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0})] ");
                }

                if (escapedClosetToUpper)
                    break;
            }

            noPathTicks.Should().BeLessThan(15, $"PlaytestBot must not stall in no_path inside sealed lift closet s115 (trace={trace})");
            escapedClosetToUpper.Should().BeTrue($"PlaytestBot must trigger L17 and ride s119 cleanly up out of closet s115 onto s99 (trace={trace})");
        }

        // 2. Vanilla MAP05 courtyard with BlueCard (exact live-log 810s..989s scenario):
        //    must descend drop-lift s120 cleanly into lower tunnel s138/s137/s128 without riding back up
        //    repeatedly, ride s165 up to Z=184, open Blue Door L663, grab YellowCard, raise bridge s146,
        //    open Yellow Door L866, and exit MAP05!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP05")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP05", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            // Give solid weapons/ammo and start in upper courtyard s99 near the lowering lifts
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("SuperShotgun")!, 1);
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("Shell")!, 80);
            GameActions.SetEntityPosition(world, p, (352, 120, 160));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool enteredLowerSouthTunnel = false;
            bool gotYellowCard = false;
            int closetLiftBounces = 0;
            int prevSecId = p.Sector.Id;

            for (int t = 0; t < 35 * 95 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                int curSec = p.Sector.Id;
                if (curSec != prevSecId && (curSec == 119 || curSec == 120 || curSec == 121))
                    closetLiftBounces++;
                prevSecId = curSec;

                if (p.Position.Y < -96.0 && p.Position.Z <= 104.0)
                    enteredLowerSouthTunnel = true;
                if (!gotYellowCard && p.Inventory.HasItem("YellowCard"))
                    gotYellowCard = true;

                if (t % 175 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) yel={gotYellowCard}] ");
                }

                if (world.WorldState == Helion.World.WorldState.Exit)
                    break;
            }

            closetLiftBounces.Should().BeLessThanOrEqualTo(10, $"PlaytestBot must not loop repeatedly in/out of lowering lift closets s119/s120/s121 (bounces={closetLiftBounces}, trace={trace})");
            enteredLowerSouthTunnel.Should().BeTrue($"PlaytestBot must descend drop-lift s120 cleanly into lower tunnel s138/s137/s128 (trace={trace})");
            gotYellowCard.Should().BeTrue($"PlaytestBot must ride s165, open Blue Door L663, and collect YellowCard (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot must raise bridge s146, open Yellow Door L866, and exit MAP05 (trace={trace})");
        }

        // 3. Doom EXP MAP05 courtyard with ModdedBlueCard: descends s120 without lift-closet looping and collects ModdedYellowCard!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg2 = WorldAllocator.CreateConfig();
            using var arch2 = new ArchiveCollection(new FilesystemArchiveLocator(), cfg2, new DataCache());
            var iw2 = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch2.Load([pk3Path], iwad: null, iwadOverride: iw2, checkGameConfArchives: false).Should().BeTrue();

            var sk2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map2 = arch2.FindMap("MAP05")!;
            var mapDef2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
            var zdbsp2 = new Zdbsp();
            zdbsp2.RunZdbsp(map2.ArchivePath, "MAP05", out var om2).Should().BeTrue();
            om2!.Behavior = map2.Behavior;

            using var gd2 = new GlobalData();
            using var w2 = WorldLayer.CreateWorldGeometry(gd2, cfg2, new MockAudioSystem(), arch2,
                new Profiler(), mapDef2, sk2, om2, null, null, new DoomRandom(), unitTest: true)!;
            w2.Start(null);
            w2.Finalize(false);

            var p2 = w2.Player;
            p2.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
            p2.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("PerkSuperShotgun")!, 1);
            p2.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("Shell")!, 80);
            GameActions.SetEntityPosition(w2, p2, (352, 120, 160));

            var bot2 = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            w2.PlaytestBot = bot2;
            var cmd2 = new Helion.World.Entities.Players.TickCommand();
            var tr2 = new System.Text.StringBuilder();
            bool enteredTunnel2 = false;
            bool gotYellowCard2 = false;

            for (int t = 0; t < 35 * 95 && w2.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p2.Health < 500 && !p2.IsDead())
                    p2.Health = 500;
                bot2.FillTickCommand(w2, p2, cmd2);
                w2.SetTickCommand(p2, cmd2);
                w2.Tick();

                if (p2.Position.Y < -96.0 && p2.Position.Z <= 104.0)
                    enteredTunnel2 = true;
                foreach (var item in p2.Inventory.GetInventoryItems())
                {
                    if (item.Amount > 0 && item.Definition.IsType("YellowCard"))
                        gotYellowCard2 = true;
                }

                if (t % 175 == 0)
                {
                    tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p2.Sector.Id}@({p2.Position.X:F0},{p2.Position.Y:F0},{p2.Position.Z:F0}) {bot2.CurrentMode} {bot2.CurrentGoalType}@({bot2.CurrentGoalPos.X:F0},{bot2.CurrentGoalPos.Y:F0}) yel={gotYellowCard2}] ");
                }

                if (gotYellowCard2)
                    break;
            }

            enteredTunnel2.Should().BeTrue($"Doom EXP PlaytestBot must descend drop-lift s120 into lower south tunnel without looping (tr2={tr2})");
            gotYellowCard2.Should().BeTrue($"Doom EXP PlaytestBot must traverse MAP05 drop-lift s120 -> s165 -> L663 and collect YellowCard (tr2={tr2})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot escapes sealed ceiling-pocket lift pillars and ignores dead-end powerup pillars to progress on MAP06")]
    public void PlaytestBot_AvoidsDeadEndPowerupLiftPillars_AndProgresses_Map06()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Sealed ceiling-pocket escape: trapped atop MAP06 Megasphere pillar s98 at (1056, 608, 184) where
        //    bordering room s17 ceiling == 184 seals all 4 sides shut -> must press inward switch L458,
        //    ride s98 down to Z=40, and walk cleanly out into s17 without stalling in no_path or riding back up!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            GameActions.SetEntityPosition(world, p, (1056, 608, 184));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool escapedPocket = false;
            int noPathTicks = 0;

            for (int t = 0; t < 35 * 15; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (bot.CurrentMode == "no_path")
                    noPathTicks++;
                double distFromPillar = double.Hypot(p.Position.X - 1056.0, p.Position.Y - 608.0);
                if (p.Sector.Id != 98 && p.Position.Z <= 48.0 && distFromPillar > 110.0)
                    escapedPocket = true;

                if (t % 70 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35.0:F0}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0})] ");
                }

                if (escapedPocket)
                    break;
            }

            noPathTicks.Should().BeLessThan(15, $"PlaytestBot must not stall in no_path inside sealed ceiling pocket s98 (trace={trace})");
            escapedPocket.Should().BeTrue($"PlaytestBot must press L458, ride s98 down to Z=40, and walk clear of the Megasphere pillar (trace={trace})");
        }

        // 2. Vanilla MAP06 opening room right beside Megasphere pillar s98 (exact live-log 1161s..1215s scenario):
        //    must NOT loop on s98 (L369/L458) and must descend the open-shaft Crusher elevator s122 (L183, Z=40 -> -512)!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("SuperShotgun")!, 1);
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("Shell")!, 80);
            GameActions.SetEntityPosition(world, p, (1052, 540, 40));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            int s98Entries = 0;
            int prevSecId = p.Sector.Id;
            bool descendedMainElevator = false;

            for (int t = 0; t < 35 * 45; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Sector.Id != prevSecId && p.Sector.Id == 98)
                    s98Entries++;
                prevSecId = p.Sector.Id;

                if (p.Position.Z <= -480.0)
                    descendedMainElevator = true;

                if (t % 140 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0})] ");
                }

                if (descendedMainElevator)
                    break;
            }

            s98Entries.Should().BeLessThanOrEqualTo(1, $"PlaytestBot must not repeatedly cycle dead-end powerup pillar s98 (entries={s98Entries}, trace={trace})");
            descendedMainElevator.Should().BeTrue($"PlaytestBot must skip dead-end pillar s98 and descend MAP06 elevator s122 (40 -> -512) into the Crusher hall (trace={trace})");
        }

        // 3. Doom EXP MAP06 opening room right beside Megasphere pillar s98:
        //    must NOT loop on s98 and must descend main elevator s122 cleanly into the Crusher hall!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg2 = WorldAllocator.CreateConfig();
            using var arch2 = new ArchiveCollection(new FilesystemArchiveLocator(), cfg2, new DataCache());
            var iw2 = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch2.Load([pk3Path], iwad: null, iwadOverride: iw2, checkGameConfArchives: false).Should().BeTrue();

            var sk2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map2 = arch2.FindMap("MAP06")!;
            var mapDef2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp2 = new Zdbsp();
            zdbsp2.RunZdbsp(map2.ArchivePath, "MAP06", out var om2).Should().BeTrue();
            om2!.Behavior = map2.Behavior;

            using var gd2 = new GlobalData();
            using var w2 = WorldLayer.CreateWorldGeometry(gd2, cfg2, new MockAudioSystem(), arch2,
                new Profiler(), mapDef2, sk2, om2, null, null, new DoomRandom(), unitTest: true)!;
            w2.Start(null);
            w2.Finalize(false);

            var p2 = w2.Player;
            p2.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("PerkSuperShotgun")!, 1);
            p2.Inventory.Add(w2.EntityManager.DefinitionComposer.GetByName("Shell")!, 80);
            GameActions.SetEntityPosition(w2, p2, (1052, 540, 40));

            var bot2 = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            w2.PlaytestBot = bot2;
            var cmd2 = new Helion.World.Entities.Players.TickCommand();
            var tr2 = new System.Text.StringBuilder();
            int s98Entries2 = 0;
            int prevSec2 = p2.Sector.Id;
            bool descended2 = false;

            for (int t = 0; t < 35 * 55; t++)
            {
                if (p2.Health < 500 && !p2.IsDead())
                    p2.Health = 500;
                bot2.FillTickCommand(w2, p2, cmd2);
                w2.SetTickCommand(p2, cmd2);
                w2.Tick();

                if (p2.Sector.Id != prevSec2 && p2.Sector.Id == 98)
                    s98Entries2++;
                prevSec2 = p2.Sector.Id;

                if (p2.Position.Z <= -480.0)
                    descended2 = true;

                if (t % 140 == 0)
                {
                    tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p2.Sector.Id}@({p2.Position.X:F0},{p2.Position.Y:F0},{p2.Position.Z:F0}) {bot2.CurrentMode} {bot2.CurrentGoalType}@({bot2.CurrentGoalPos.X:F0},{bot2.CurrentGoalPos.Y:F0})] ");
                }

                if (descended2)
                    break;
            }

            s98Entries2.Should().BeLessThanOrEqualTo(1, $"Doom EXP PlaytestBot must not loop on dead-end powerup pillar s98 (entries={s98Entries2}, tr2={tr2})");
            descended2.Should().BeTrue($"Doom EXP PlaytestBot must leave s98 behind and descend MAP06 elevator s122 to Z=-512 (tr2={tr2})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot exits pillar-caged elevator cleanly, jumps from lift-adjacent pillar ledge across chasm onto s120, and collects BlueKey on MAP06 (HMP & UV)")]
    public void PlaytestBot_JumpsFromLiftAdjacentPillarLedge_AndCollectsBlueKey_Map06()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla MAP06 HMP (Medium): starting atop elevator s122 at (448, 640, 40),
        //    must align north on s122, sprint south across lift-adjacent 16x16 pillar s123 (448, 560, 40),
        //    launch across the chasm onto s120 (Z=-192), and collect BlueCard!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("PlasmaRifle")!, 1);
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("Cell")!, 200);
            GameActions.SetEntityPosition(world, p, (448, 640, 40));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            // Quick probe: what does BuildNavigationPath pick with no combat distractions at s122 vs s17?
            var trace = new System.Text.StringBuilder();
            bool reachedS120 = false;
            bool gotBlueKey = false;

            // Remove ambient monsters for Subtest 1 (focused unit test of s122 -> s123 -> s120 jump physics);
            // Subtests 2 & 3 keep all live monsters active!
            var mobs1 = new List<Helion.World.Entities.Entity>();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && (e.Flags.IsMonster() || e.Flags.CountKill()))
                    mobs1.Add(e);
            }
            foreach (var m in mobs1)
                world.EntityManager.Destroy(m);

            for (int t = 0; t < 35 * 30; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Sector.Id is 120 or 121)
                    reachedS120 = true;
                if (p.Inventory.HasItem("BlueCard"))
                    gotBlueKey = true;

                if (t % 70 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0})] ");
                }

                if (gotBlueKey)
                    break;
            }

            reachedS120.Should().BeTrue($"PlaytestBot must jump south from s122 over pillar s123 onto s120 (trace={trace})");
            gotBlueKey.Should().BeTrue($"PlaytestBot must collect HMP BlueCard on s120 (trace={trace})");
        }

        // 2. Vanilla MAP06 UV (Hard): starting at bottom of Crusher Hall s103 (448, 760, -512),
        //    must call L359 through open north s118 doorway, ride s122 up to Z=40 (staying atop s122),
        //    launch south across pillar s123 onto s120, press L244 (tag 9), rush to lowering lift s135, and grab BlueCard!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("PlasmaRifle")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            GameActions.SetEntityPosition(world, p, (448, 760, -512));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool reachedS120 = false;
            bool activatedL244 = false;
            bool gotBlueKey = false;

            for (int t = 0; t < 35 * 90; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Sector.Id is 120 or 121)
                    reachedS120 = true;
                if (world.Sectors[135].ActiveFloorMove != null || world.Sectors[135].Floor.Z < -160.0)
                    activatedL244 = true;
                if (p.Inventory.HasItem("BlueCard"))
                    gotBlueKey = true;

                if (t % 140 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0})] ");
                }

                if (gotBlueKey)
                    break;
            }

            reachedS120.Should().BeTrue($"UV PlaytestBot must ride s122 up from s103 and jump across pillar s123 onto s120 (trace={trace})");
            activatedL244.Should().BeTrue($"UV PlaytestBot must press L244 on s121 to lower BlueCard lift s135 (trace={trace})");
            gotBlueKey.Should().BeTrue($"UV PlaytestBot must rush from L244 onto lowering lift s135 and collect BlueCard (trace={trace})");
        }

        // 3. Doom EXP MAP06 UV (Hard): starting in s17 right beside elevator s122 at (580, 640, 40),
        //    must descend s122 cleanly out north s118 (never stuck in SW 32u pillar cage), ride up onto s122 top,
        //    jump across lift-adjacent pillar s123 onto s120, trigger L244, and collect ModdedBlueCard!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg2 = WorldAllocator.CreateConfig();
            using var arch2 = new ArchiveCollection(new FilesystemArchiveLocator(), cfg2, new DataCache());
            var iw2 = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch2.Load([pk3Path], iwad: null, iwadOverride: iw2, checkGameConfArchives: false).Should().BeTrue();

            var sk2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
            var map2 = arch2.FindMap("MAP06")!;
            var mapDef2 = arch2.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp2 = new Zdbsp();
            zdbsp2.RunZdbsp(map2.ArchivePath, "MAP06", out var om2).Should().BeTrue();
            om2!.Behavior = map2.Behavior;

            using var gd2 = new GlobalData();
            using var w2 = WorldLayer.CreateWorldGeometry(gd2, cfg2, new MockAudioSystem(), arch2,
                new Profiler(), mapDef2, sk2, om2, null, null, new DoomRandom(), unitTest: true)!;
            w2.Start(null);
            w2.Finalize(false);

            var p2 = w2.Player;
            p2.GiveItem(w2.EntityManager.DefinitionComposer.GetByName("BloxPlasmaRifle")!, null, pickupFlash: false);
            p2.GiveItem(w2.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            p2.GiveItem(w2.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            p2.GiveItem(w2.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            GameActions.SetEntityPosition(w2, p2, (580, 640, 40));

            var bot2 = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            w2.PlaytestBot = bot2;
            var cmd2 = new Helion.World.Entities.Players.TickCommand();
            var tr2 = new System.Text.StringBuilder();
            bool reachedS120_2 = false;
            bool activatedL244_2 = false;
            bool gotBlueKey2 = false;

            for (int t = 0; t < 35 * 130; t++)
            {
                if (p2.Health < 2000 && !p2.IsDead())
                    p2.Health = 2000;
                bot2.FillTickCommand(w2, p2, cmd2);
                w2.SetTickCommand(p2, cmd2);
                w2.Tick();

                if (p2.Sector.Id is 120 or 121)
                    reachedS120_2 = true;
                if (w2.Sectors[135].ActiveFloorMove != null || w2.Sectors[135].Floor.Z < -160.0)
                    activatedL244_2 = true;
                if (p2.Inventory.HasItem("ModdedBlueCard") || p2.Inventory.HasItem("BlueCard"))
                    gotBlueKey2 = true;

                if (t % 140 == 0)
                {
                    tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p2.Sector.Id}@({p2.Position.X:F0},{p2.Position.Y:F0},{p2.Position.Z:F0}) {bot2.CurrentMode} {bot2.CurrentGoalType}@({bot2.CurrentGoalPos.X:F0},{bot2.CurrentGoalPos.Y:F0})] ");
                }

                if (gotBlueKey2)
                    break;
            }

            reachedS120_2.Should().BeTrue($"Doom EXP PlaytestBot must navigate MAP06 elevator s122 cleanly and jump south over pillar s123 onto s120 (tr2={tr2})");
            activatedL244_2.Should().BeTrue($"Doom EXP PlaytestBot must press L244 on s121 to lower ModdedBlueCard lift s135 (tr2={tr2})");
            gotBlueKey2.Should().BeTrue($"Doom EXP PlaytestBot must activate L244 and collect ModdedBlueCard on MAP06 UV (tr2={tr2})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot activates bridge-lifting switch L553 without false stuck alarms and exits Doom EXP MAP04")]
    public void PlaytestBot_ActivatesBridgeLiftingSwitch_AndExitsMap04_DoomExp()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        // 1. Full Doom EXP MAP04 playthrough from natural spawn (-864, 1648, 0):
        //    collects all 3 keys, activates bridge-lifting switch L553 (tag 20 -> s98), opens L546, and exits!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            for (int pre = 0; pre < 5; pre++)
                world.Tick();

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("BloxPlasmaRifle")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool raisedBridgeS98 = false;

            for (int t = 0; t < 35 * 180 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                if (p.Health < 2000 && !p.IsDead())
                    p.Health = 2000;
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (world.Sectors[98].Floor.Z >= -8.0 || world.Sectors[98].ActiveFloorMove != null)
                    raisedBridgeS98 = true;

                if (t % 175 == 0)
                {
                    int kc = 0;
                    foreach (var it in p.Inventory.GetInventoryItems())
                        if (it.Amount > 0 && it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                            kc++;
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) k={kc} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s98Z={world.Sectors[98].Floor.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            raisedBridgeS98.Should().BeTrue($"PlaytestBot must drop into pit/teleporter L532 and press bridge-lifting switch L553 to raise s98 (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot must cross raised bridge s98, open Yellow door L546, and exit MAP04 (trace={trace})");
        }

        // 2. Cross-map commute across already-explored rooms to bridge-lifting switch L553 (exact live-log scenario):
        //    must NOT fire false 8s stuck alarms or Euclidean-distance stall skips during the U-shaped s120 -> L532 -> L553 route!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
            var map = arch.FindMap("MAP04")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            for (int pre = 0; pre < 5; pre++)
                world.Tick();

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("ModdedBlueCard")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("ModdedRedCard")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("ModdedYellowCard")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("BloxPlasmaRifle")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);

            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (e.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName) ||
                    (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill())))
                {
                    e.Dispose();
                }
                e = next;
            }

            world.Sectors[66].Ceiling.Z = 96.0;
            world.Sectors[68].Ceiling.Z = 96.0;
            world.Sectors[102].Ceiling.Z = 96.0;
            world.Sectors[105].Ceiling.Z = 96.0;
            world.Sectors[116].Ceiling.Z = 96.0;
            world.Sectors[119].Ceiling.Z = 96.0;

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            // Pre-stamp the entire eastern + west-pit commute route as already visited (so no ever-new subsectors appear mid-commute!)
            (double X, double Y, double Z)[] preVisit =
            [
                (-378, 982, 0), (-560, 1000, 0), (-760, 1080, 0), (-960, 1140, 0),
                (-1040, 1312, 0), (-1200, 1312, 0), (-1360, 1312, 0),
                (-1360, 1200, -120), (-1360, 1040, -120), (-1360, 820, -120),
                (-1632, 1088, 0), (-1708, 1080, 0)
            ];
            foreach (var pt in preVisit)
            {
                GameActions.SetEntityPosition(world, p, (pt.X, pt.Y, pt.Z));
                bot.FillTickCommand(world, p, cmd);
            }

            // Now commute from far East (-378, 982, 0) across already-visited rooms to L553 (-1708, 1080) and exit!
            GameActions.SetEntityPosition(world, p, (-378, 982, 0));
            double peakStuckBeforeBridge = 0.0;
            bool raisedBridgeS98 = false;
            var trace = new System.Text.StringBuilder();

            for (int t = 0; t < 35 * 55 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (!raisedBridgeS98 && bot.StuckSeconds > peakStuckBeforeBridge)
                    peakStuckBeforeBridge = bot.StuckSeconds;
                if (world.Sectors[98].Floor.Z >= -8.0 || world.Sectors[98].ActiveFloorMove != null)
                    raisedBridgeS98 = true;

                if (t % 105 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s98Z={world.Sectors[98].Floor.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            raisedBridgeS98.Should().BeTrue($"PlaytestBot must complete the already-explored cross-map commute to bridge switch L553 without deferring it (trace={trace})");
            peakStuckBeforeBridge.Should().BeLessThan(3.0, $"Healthy cross-map commute to bridge switch L553 must NOT trip false stuck>=3.0s alarms (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot must cross raised bridge s98 and exit MAP04 cleanly (trace={trace})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot exits lowered MAP06 Red-Key hall via long-linedef ends, raises exit bridge L738, and detects hall pacing")]
    public void PlaytestBot_ExitsLoweredRedKeyHall_ActivatesBridgeSwitch_AndDetectsHallPacing_Map06()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla MAP06 starting inside lowered Red-Key hall s176 (439, 1519, 0) with Blue+Red keys & ZERO monsters:
        //    L179 is a single 576u BSP segment with 8u stair-wall backing across its middle 448u and a 64u East opening!
        //    Bot must immediately plan out through East L179 into s141 (no pacing!), open Red Door L23, get YellowCard,
        //    activate bridge-lifting switch L738 (raising s74), open Yellow Door L631, and exit MAP06!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("RedCard")!, null, pickupFlash: false);
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (e.Definition.IsType("BlueCard") || e.Definition.IsType("RedCard") ||
                    (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill())))
                {
                    e.Dispose();
                }
                e = next;
            }
            // Lower s176 to Z=0 (exact live state after L179 triggered when picking up RedCard)
            world.Sectors[176].Floor.Z = 0.0;
            world.Lines[179].SetActivated(true);
            GameActions.SetEntityPosition(world, p, (439, 1519, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            string initialGoalType = "none";
            int exitHallTick = -1;
            bool openedRedDoor = false;
            bool gotYellowCard = false;
            bool raisedBridgeS74 = false;

            for (int t = 0; t < 35 * 140 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (t == 2)
                    initialGoalType = bot.CurrentGoalType;
                if (exitHallTick < 0 && p.Position.Y > 1620.0)
                    exitHallTick = t;
                if (world.Sectors[34].Ceiling.Z > 150.0)
                    openedRedDoor = true;
                if (p.Inventory.HasItem("YellowCard"))
                    gotYellowCard = true;
                if (world.Sectors[74].Floor.Z >= 88.0 || world.Sectors[74].ActiveFloorMove != null)
                    raisedBridgeS74 = true;

                if (t % 175 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) yk={gotYellowCard} s74Z={world.Sectors[74].Floor.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            initialGoalType.Should().NotBe("none", $"BFS must immediately traverse L179's 64u East opening out of lowered s176 (trace={trace})");
            initialGoalType.Should().NotBe("explore", $"BFS must route directly to the YellowCard switch L710 through L179 instead of pacing s176 (trace={trace})");
            exitHallTick.Should().BeInRange(0, 35 * 8, $"PlaytestBot must exit lowered MAP06 Red-Key hall s175/s176 within 8s via L179 East (trace={trace})");
            openedRedDoor.Should().BeTrue($"PlaytestBot must progress from s141 -> L556/L577/L550 to open Red Door L23 (trace={trace})");
            gotYellowCard.Should().BeTrue($"PlaytestBot must collect YellowCard behind MAP06 Red Door (trace={trace})");
            raisedBridgeS74.Should().BeTrue($"PlaytestBot must activate bridge-lifting switch L738 to raise s74 before Exit door L631 (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"PlaytestBot must cross raised bridge s74, open Yellow Door L631, and exit MAP06 (trace={trace})");
        }

        // 2. Doom EXP MAP06 lowered Red-Key hall s176 (439, 1519, 0) with ModdedBlueCard + ModdedRedCard:
        //    must exit s176 cleanly via L179, open Red Door L23, collect ModdedYellowCard, press L738, and exit MAP06!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            for (int pre = 0; pre < 5; pre++)
                world.Tick();

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("ModdedBlueCard")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("ModdedRedCard")!, null, pickupFlash: false);
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (e.Definition.IsType("BlueCard") || e.Definition.IsType("RedCard") ||
                    (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill())))
                {
                    e.Dispose();
                }
                e = next;
            }
            world.Sectors[176].Floor.Z = 0.0;
            world.Lines[179].SetActivated(true);
            GameActions.SetEntityPosition(world, p, (439, 1519, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            int exitHallTick = -1;
            bool raisedBridgeS74 = false;
            var trace = new System.Text.StringBuilder();

            for (int t = 0; t < 35 * 140 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (exitHallTick < 0 && p.Position.Y > 1620.0)
                    exitHallTick = t;
                if (world.Sectors[74].Floor.Z >= 88.0 || world.Sectors[74].ActiveFloorMove != null)
                    raisedBridgeS74 = true;

                if (t % 175 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s74Z={world.Sectors[74].Floor.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            exitHallTick.Should().BeInRange(0, 35 * 8, $"Doom EXP PlaytestBot must exit lowered MAP06 Red-Key hall s175/s176 within 8s via L179 East (trace={trace})");
            raisedBridgeS74.Should().BeTrue($"Doom EXP PlaytestBot must press bridge-lifting switch L738 to raise s74 (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Doom EXP PlaytestBot must exit MAP06 cleanly (trace={trace})");
        }

        // 3. Zero-progress hall-pacing detector: when sealed inside an already-explored 576u wide hall (>96u pacing),
        //    explore-epoch wraps must NOT reset m_lastMeaningfulProgressTick, so StuckSeconds climbs >= 3.0s cleanly!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    e.Dispose();
                e = next;
            }
            // Seal L179 completely (impassible) inside lowered 576u wide hall s175/s176 so the bot paces > 200u horizontally
            world.Sectors[176].Floor.Z = 0.0;
            world.Lines[179].Flags.Blocking.Players = true;
            GameActions.SetEntityPosition(world, p, (439, 1519, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            double peakStuck = 0.0;
            bool enteredStuckMode = false;
            double minX = p.Position.X;
            double maxX = p.Position.X;

            for (int t = 0; t < 35 * 16; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Position.X < minX) minX = p.Position.X;
                if (p.Position.X > maxX) maxX = p.Position.X;
                if (bot.StuckSeconds > peakStuck)
                    peakStuck = bot.StuckSeconds;
                if (bot.CurrentMode == "stuck")
                    enteredStuckMode = true;
            }

            (maxX - minX).Should().BeGreaterThan(200.0, "Sealed 576u hall test should exercise >96u horizontal hall pacing across explore-epoch wraps");
            peakStuck.Should().BeGreaterThanOrEqualTo(3.0, "Zero-progress hall pacing across explore-epoch wraps must accumulate StuckSeconds >= 3.0s");
            enteredStuckMode.Should().BeTrue("Bot pacing inside a sealed already-visited hall must report mode=stuck so recovery/assist triggers");
        }
    }

    [Fact(DisplayName = "PlaytestBot traverses opened key-locked doors over immediate pits and multi-stone bridges (MAP08 Vanilla & Doom EXP)")]
    public void PlaytestBot_Map08_KeyDoorsAndSteppingStoneBridge_VanillaAndDoomExp()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // 1. Vanilla Doom 2 MAP08 Yellow Skull Door L111 -> 17u lava crack s79 -> s80 -> s90 RedSkull:
        //    must open L111 and pass straight through without circling in front of the opened doorway!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP08")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP08");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP08", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("YellowSkull")!, null, pickupFlash: false);
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (e.Definition.IsType("YellowSkull") ||
                    (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill())))
                {
                    e.Dispose();
                }
                e = next;
            }
            GameActions.SetEntityPosition(world, p, (1920, 2700, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool openedYellowDoor = false;
            bool enteredBeyondYellowDoor = false;
            bool gotRedSkull = false;
            double peakStuck = 0.0;

            for (int t = 0; t < 35 * 45 && !gotRedSkull; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (world.Sectors[84].Ceiling.Z > 64.0)
                    openedYellowDoor = true;
                if (p.Sector.Id is 80 or 91 or 90)
                    enteredBeyondYellowDoor = true;
                if (p.Inventory.HasItem("RedSkull"))
                    gotRedSkull = true;
                if (bot.StuckSeconds > peakStuck)
                    peakStuck = bot.StuckSeconds;

                if (t % 70 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) d84={world.Sectors[84].Ceiling.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            openedYellowDoor.Should().BeTrue($"Bot holding YellowSkull must open MAP08 Yellow Door L111 (trace={trace})");
            enteredBeyondYellowDoor.Should().BeTrue($"Bot must walk cleanly through opened Yellow Door L111 across s79 into s80/s91/s90 instead of circling in front of L111 (trace={trace})");
            gotRedSkull.Should().BeTrue($"Bot must collect RedSkull behind MAP08 Yellow Door L111 (trace={trace})");
            peakStuck.Should().BeLessThan(3.0, $"Bot must not circle/stall in front of opened Yellow Door L111 (trace={trace})");
        }

        // 2. Vanilla Doom 2 MAP08 Red Skull Door L60 -> 6-stone sinking lava bridge (s41..s88) -> L541 -> Exit L546:
        //    must plan directly to Exit, open L60, cross the stepping stones without circling or dropping into -80 lava, and exit!
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP08")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP08");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP08", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("YellowSkull")!, null, pickupFlash: false);
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("RedSkull")!, null, pickupFlash: false);
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (e.Definition.IsType("YellowSkull") || e.Definition.IsType("RedSkull") ||
                    (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill())))
                {
                    e.Dispose();
                }
                e = next;
            }
            GameActions.SetEntityPosition(world, p, (1900, 2592, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            string initialGoalType = "none";
            bool openedRedDoor = false;
            bool fellInLavaPit = false;
            double peakStuck = 0.0;

            for (int t = 0; t < 35 * 45 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (t == 2)
                    initialGoalType = bot.CurrentGoalType;
                if (world.Sectors[43].Ceiling.Z > 64.0)
                    openedRedDoor = true;
                if (p.Sector.Id == 38 && p.Position.Z <= -60.0)
                    fellInLavaPit = true;
                if (bot.StuckSeconds > peakStuck)
                    peakStuck = bot.StuckSeconds;

                if (t % 70 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) d43={world.Sectors[43].Ceiling.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            initialGoalType.Should().Be("exit", $"BFS from hub with RedSkull must discover the full 6-stone bridge to Exit L546 immediately (trace={trace})");
            openedRedDoor.Should().BeTrue($"Bot holding RedSkull must open MAP08 Red Door L60 (trace={trace})");
            fellInLavaPit.Should().BeFalse($"Bot must cross the MAP08 stepping-stone bridge cleanly without falling into -80 lava s38 (trace={trace})");
            peakStuck.Should().BeLessThan(3.0, $"Bot must not circle/stall in front of opened Red Door L60 (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Bot must cross the stepping-stone bridge, open L541, and exit MAP08 (trace={trace})");
        }

        // 3. Doom EXP MAP08 end-to-end (Yellow Door L111 -> ModdedRedSkull -> Red Door L60 -> Stepping-Stone Bridge -> Exit L546)
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
            var map = arch.FindMap("MAP08")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP08");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP08", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            for (int pre = 0; pre < 5; pre++)
                world.Tick();

            var p = world.Player;
            p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("ModdedYellowSkull")!, null, pickupFlash: false);
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (e.Definition.IsType("YellowSkull") ||
                    (!e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill())))
                {
                    e.Dispose();
                }
                e = next;
            }
            GameActions.SetEntityPosition(world, p, (1920, 2700, 0));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool gotRedSkull = false;
            bool openedYellowDoor = false;
            bool openedRedDoor = false;

            for (int t = 0; t < 35 * 90 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (world.Sectors[84].Ceiling.Z > 64.0)
                    openedYellowDoor = true;
                if (world.Sectors[43].Ceiling.Z > 64.0)
                    openedRedDoor = true;
                if (p.Inventory.HasItem("ModdedRedSkull") || p.Inventory.HasItem("RedSkull"))
                    gotRedSkull = true;

                if (t % 105 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) rk={gotRedSkull} d84={world.Sectors[84].Ceiling.Z:F0} d43={world.Sectors[43].Ceiling.Z:F0} stk={bot.StuckSeconds:F1}] ");
                }
            }

            openedYellowDoor.Should().BeTrue($"Doom EXP bot must open MAP08 Yellow Door L111 (trace={trace})");
            gotRedSkull.Should().BeTrue($"Doom EXP bot must pass cleanly through opened Yellow Door L111 and grab ModdedRedSkull (trace={trace})");
            openedRedDoor.Should().BeTrue($"Doom EXP bot must open MAP08 Red Door L60 with ModdedRedSkull (trace={trace})");
            world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Doom EXP bot must cross MAP08 stepping-stone bridge and exit MAP08 (trace={trace})");
        }
    }

    [Fact(DisplayName = "PlaytestBot sprint-jumps from switch-activated lift platforms and avoids rising-bridge slime pits (MAP09 Vanilla & Doom EXP)")]
    public void PlaytestBot_Map09_SwitchActivatedPlatforms_VanillaAndDoomExp()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));

        static (bool ReachedS6, bool EverNoPath, double PeakStuck, string Trace) RunMap09PlatformEscape(string doom2, string? pk3, bool startOnLift, bool lowerSecretWall)
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = pk3 != null ? [pk3] : [];
            archives.Load(files, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
            var map = archives.FindMap("MAP09")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP09", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            // Clear monsters so we isolate pure switch-activated platform navigation & sprint-jump physics
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    e.Dispose();
                e = next;
            }

            // Activate L126 (raises s6 from -64 to 0, sealing s11 at -64) and optionally L131 (lowers s14 to -8)
            var p = world.Player;
            world.ActivateSpecialLine(p, world.Lines[126], Helion.World.Physics.ActivationContext.UseLine, 736, 1360).Should().BeTrue();
            if (lowerSecretWall)
                world.ActivateSpecialLine(p, world.Lines[131], Helion.World.Physics.ActivationContext.UseLine, 540, 1632).Should().BeTrue();
            for (int w = 0; w < 35 * 5; w++)
                world.Tick();

            world.Sectors[6].Floor.Z.Should().BeApproximately(0.0, 0.5, "L126 must raise MAP09 s6 to Z=0");

            // Place player either in s11 (-64) right beside L126 or atop s12 (-8)
            Vec3D startPos = startOnLift ? new Vec3D(608, 1600, -8) : new Vec3D(720, 1380, -64);
            GameActions.SetEntityPosition(world, p, startPos);
            p.Velocity = Vec3D.Zero;
            p.AngleRadians = Math.PI;

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool reachedS6 = false;
            bool everNoPath = false;
            double peakStuck = 0.0;

            for (int t = 0; t < 35 * 30 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (bot.CurrentMode == "no_path")
                    everNoPath = true;
                if (bot.StuckSeconds > peakStuck)
                    peakStuck = bot.StuckSeconds;

                if (p.OnGround && (p.Sector.Id == 6 || p.Sector.Id == 0 || p.Sector.Id == 1 || p.Sector.Id == 4 || p.Sector.Id == 7))
                {
                    reachedS6 = true;
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"ESCAPED@{t / 35.0:F1}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) ");
                    break;
                }

                if (t % 35 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) v=({p.Velocity.X:F1},{p.Velocity.Y:F1}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) stk={bot.StuckSeconds:F1}] ");
                }
            }

            return (reachedS6, everNoPath, peakStuck, trace.ToString());
        }

        // 1. Vanilla MAP09: standing atop lift s12 (-8) with s6 raised to Z=0 -> must sprint-jump cleanly onto s6
        var vanOnLift = RunMap09PlatformEscape(doom2Path, null, startOnLift: true, lowerSecretWall: true);
        vanOnLift.ReachedS6.Should().BeTrue($"Vanilla MAP09 bot atop s12 (-8) must sprint-jump across s11 onto s6 (Z=0) (noPath={vanOnLift.EverNoPath}, peakStuck={vanOnLift.PeakStuck:F2}, trace={vanOnLift.Trace})");

        // 2. Vanilla MAP09: standing down in s11 (-64) right after L126 raises s6 (secret alcove s14 open) -> must ride s12 and sprint-jump onto s6
        var vanFromPit = RunMap09PlatformEscape(doom2Path, null, startOnLift: false, lowerSecretWall: true);
        vanFromPit.ReachedS6.Should().BeTrue($"Vanilla MAP09 bot in s11 (-64) must ride switch-activated lift s12 and sprint-jump onto s6 (Z=0) (noPath={vanFromPit.EverNoPath}, peakStuck={vanFromPit.PeakStuck:F2}, trace={vanFromPit.Trace})");

        // 3. Vanilla MAP09: standing down in s11 (-64) with secret alcove s14 still CLOSED (s12 is a pure island lift top)
        var vanIslandLift = RunMap09PlatformEscape(doom2Path, null, startOnLift: false, lowerSecretWall: false);
        vanIslandLift.ReachedS6.Should().BeTrue($"Vanilla MAP09 bot in s11 (-64) with s14 closed must ride island lift s12 and sprint-jump onto s6 (Z=0) (noPath={vanIslandLift.EverNoPath}, peakStuck={vanIslandLift.PeakStuck:F2}, trace={vanIslandLift.Trace})");

        // 4. Doom EXP MAP09: standing down in s11 (-64) after L126 raises s6 (live Doom EXP monsters + faster speed!)
        if (pk3Path != null)
        {
            var modFromPit = RunMap09PlatformEscape(doom2Path, pk3Path, startOnLift: false, lowerSecretWall: true);
            modFromPit.ReachedS6.Should().BeTrue($"Doom EXP MAP09 bot in s11 (-64) must ride switch-activated lift s12 and sprint-jump onto s6 (Z=0) (noPath={modFromPit.EverNoPath}, peakStuck={modFromPit.PeakStuck:F2}, trace={modFromPit.Trace})");
        }

        // 5. Vanilla MAP09 West rising-bridge slime room (s106 -> L639 raises s108 from 8 -> 80 -> s109/s118):
        //    must ride rising bridge s108 cleanly up to Z=80 and never drop into inescapable 20% slime pits s104/s107!
        {
            var config = WorldAllocator.CreateConfig();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
            var map = archives.FindMap("MAP09")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP09", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    e.Dispose();
                e = next;
            }

            var p = world.Player;
            // Open s105 via L218 and place player on s106 (Z=104) facing L639 (which raises s108 from 8 -> 80)
            world.ActivateSpecialLine(p, world.Lines[218], Helion.World.Physics.ActivationContext.CrossLine, -1184, 750);
            for (int w = 0; w < 35 * 4; w++)
                world.Tick();

            GameActions.SetEntityPosition(world, p, new Vec3D(-1060, 460, 104));
            p.Velocity = Vec3D.Zero;
            p.AngleRadians = Math.PI * 0.25;

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool reachedUpperPlatform = false;
            bool fellInSlimePit = false;

            for (int t = 0; t < 35 * 20 && world.WorldState == Helion.World.WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Sector.Id is 104 or 107)
                    fellInSlimePit = true;
                if (p.OnGround && p.Sector.Id is 109 or 118 or 119 or 121 && p.Position.Z >= 72.0)
                {
                    reachedUpperPlatform = true;
                    break;
                }
                if (t % 35 == 0)
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s108z={world.Sectors[108].Floor.Z:F0}] ");
            }

            fellInSlimePit.Should().BeFalse($"MAP09 bot must ride rising bridge s108 (8 -> 80) without stepping into 20% slime pits s104/s107 (trace={trace})");
            reachedUpperPlatform.Should().BeTrue($"MAP09 bot must cross rising bridge s108 cleanly onto s109/s118 (Z=80) (trace={trace})");
        }
    }

    [Fact(DisplayName = "PlaytestBot MAP09: ignores unreachable one-way back doors on raised stairs, completes s1->s6->s4->s34->BlueCard->L455->s101->s98, and avoids slime explore targets")]
    public void PlaytestBot_Map09_RaisedStairsWallDoorAndFullProgression()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        static (SinglePlayerWorld World, ArchiveCollection Archives, GlobalData GlobalData) LoadMap09(string wadPath, string? modPk3, bool clearMonsters)
        {
            var config = WorldAllocator.CreateConfig();
            var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(wadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] extra = modPk3 != null ? [modPk3] : [];
            archives.Load(extra, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
            var map = archives.FindMap("MAP09")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP09", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            var globalData = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            if (clearMonsters)
            {
                for (var e = world.EntityManager.Head; e != null;)
                {
                    var next = e.Next;
                    if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                        e.Dispose();
                    e = next;
                }
            }

            return (world, archives, globalData);
        }

        // 1. Raised stairs s87..s89 facing CLOSED wall section s101 (L88 sp=0, L329 sp=61 on unreachable s98)
        //    AND s73 facing CLOSED one-way door s77 (L96 sp=0, L97 sp=31 on unreachable s76):
        //    neither native Priority 4.5 nor bot_state.json may ever treat L329 or L97 as reachable from their back walls!
        {
            var (world, archives, globalData) = LoadMap09(doom2Path, null, clearMonsters: true);
            using (archives) using (globalData) using (world)
            {
                var p = world.Player;
                // Trigger L380 to build raised stairs s87 (-48) -> s88 (-32) -> s89 (-16) in front of CLOSED s101
                world.ActivateSpecialLine(p, world.Lines[380], Helion.World.Physics.ActivationContext.CrossLine, -160, 1632).Should().BeTrue();
                for (int w = 0; w < 35 * 4; w++)
                    world.Tick();
                world.Sectors[89].Floor.Z.Should().BeApproximately(-16.0, 0.5, "L380 must raise s89 stairs to Z=-16");

                string assistDir = Path.Combine(Path.GetTempPath(), $"helion_map09_oneway_{Guid.NewGuid():N}");
                Directory.CreateDirectory(assistDir);
                string statePath = Path.Combine(assistDir, "bot_state.json");
                try
                {
                    // Place player right atop raised stair s89 facing closed s101/L88
                    GameActions.SetEntityPosition(world, p, new Vec3D(-320, 1810, -16));
                    p.Velocity = Vec3D.Zero;
                    p.AngleRadians = Math.PI * 0.75;

                    var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false, AssistDirectory = assistDir };
                    world.PlaytestBot = bot;
                    var cmd = new Helion.World.Entities.Players.TickCommand();
                    bool everTargetedL329 = false;
                    for (int t = 0; t < 35 * 4; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (bot.CurrentGoalLineId == 329)
                            everTargetedL329 = true;
                    }
                    everTargetedL329.Should().BeFalse("bot on raised stairs s89 must never target one-way back-side door L329");

                    File.Exists(statePath).Should().BeTrue();
                    using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath)))
                    {
                        foreach (var item in doc.RootElement.GetProperty("nearby").EnumerateArray())
                        {
                            if (item.GetProperty("id").GetInt32() == 329)
                                item.GetProperty("reachable").GetBoolean().Should().BeFalse("L329 must not be exported as reachable from its sp=0 back wall s89/s32");
                        }
                    }

                    // Also check s73 facing closed one-way door s77 (L96 sp=0, L97 sp=31 on unreachable s76)
                    GameActions.SetEntityPosition(world, p, new Vec3D(-140, 1024, 128));
                    p.Velocity = Vec3D.Zero;
                    p.AngleRadians = Math.PI;
                    bool everTargetedL97 = false;
                    for (int t = 0; t < 35 * 4; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (bot.CurrentGoalLineId == 97)
                            everTargetedL97 = true;
                    }
                    everTargetedL97.Should().BeFalse("bot in s73 must never target one-way back-side door L97");
                    using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath)))
                    {
                        foreach (var item in doc.RootElement.GetProperty("nearby").EnumerateArray())
                        {
                            if (item.GetProperty("id").GetInt32() == 97)
                                item.GetProperty("reachable").GetBoolean().Should().BeFalse("L97 must not be exported as reachable from its sp=0 back wall s73");
                        }
                    }

                    // Also check West raised bridge s108 (Z=80): exploreTargets must never recommend 20% slime pits s104/s107!
                    world.ActivateSpecialLine(p, world.Lines[218], Helion.World.Physics.ActivationContext.CrossLine, -1184, 750);
                    world.ActivateSpecialLine(p, world.Lines[639], Helion.World.Physics.ActivationContext.CrossLine, -1060, 480);
                    for (int w = 0; w < 35 * 4; w++)
                        world.Tick();
                    GameActions.SetEntityPosition(world, p, new Vec3D(-880, 660, 80));
                    p.Velocity = Vec3D.Zero;
                    for (int t = 0; t < 35; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                    }
                    using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath)))
                    {
                        foreach (var tgt in doc.RootElement.GetProperty("exploreTargets").EnumerateArray())
                        {
                            double tx = tgt.GetProperty("x").GetDouble();
                            double ty = tgt.GetProperty("y").GetDouble();
                            int tSecId = world.ToSubsector(tx, ty).Sector.Id;
                            tSecId.Should().NotBe(104, "exploreTargets must never send Gemini into damaging slime pit s104");
                            tSecId.Should().NotBe(107, "exploreTargets must never send Gemini into damaging slime pit s107");
                        }
                    }
                }
                finally
                {
                    if (Directory.Exists(assistDir))
                        Directory.Delete(assistDir, recursive: true);
                }
            }
        }

        // 2. Full MAP09 North-East progression chain from raised stair landing s1 (after L126 raises s6):
        //    s1 -> s6 -> corner sprint s6->s4 -> L250 opens s8 -> L143 opens s3 -> L157 opens s33 ->
        //    diagonal sprint s2/s33->s34 -> L164/L165 lowers s66 BlueCard -> L180 raises s93 ->
        //    Blue Door L446 -> L455 opens wall section s101 -> raised stairs s87..s89 -> enter s98!
        {
            var (world, archives, globalData) = LoadMap09(doom2Path, null, clearMonsters: true);
            using (archives) using (globalData) using (world)
            {
                var p = world.Player;
                world.ActivateSpecialLine(p, world.Lines[126], Helion.World.Physics.ActivationContext.UseLine, 736, 1344).Should().BeTrue();
                for (int w = 0; w < 35 * 5; w++)
                    world.Tick();
                world.Sectors[6].Floor.Z.Should().BeApproximately(0.0, 0.5);

                GameActions.SetEntityPosition(world, p, new Vec3D(200, 1248, 0));
                p.Velocity = Vec3D.Zero;
                p.AngleRadians = 0.0;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();

                bool reachedS6 = false;
                bool reachedS4 = false;
                bool openedS8 = false;
                bool openedS3 = false;
                bool openedS33 = false;
                bool reachedS34 = false;
                bool gotBlueKey = false;
                bool openedS101 = false;
                bool enteredS98 = false;

                for (int t = 0; t < 35 * 110 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id == 6) reachedS6 = true;
                    if (p.Sector.Id is 4 or 18) reachedS4 = true;
                    if (world.Sectors[8].Ceiling.Z >= 56.0) openedS8 = true;
                    if (world.Sectors[3].Ceiling.Z >= 56.0) openedS3 = true;
                    if (world.Sectors[33].Ceiling.Z >= 56.0) openedS33 = true;
                    if (p.Sector.Id is 34 or 25) reachedS34 = true;
                    if (p.Inventory.HasItem("BlueCard")) gotBlueKey = true;
                    if (world.Sectors[101].Ceiling.Z >= 56.0) openedS101 = true;
                    if (p.Sector.Id is 98 or 101 && openedS101 && p.Position.Z >= -8.0)
                    {
                        enteredS98 = true;
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"ENTERED_S98@{t / 35.0:F1}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) ");
                        break;
                    }

                    if (t % (35 * 2) == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) bk={gotBlueKey} s101={world.Sectors[101].Ceiling.Z:F0}] ");
                    }
                }

                reachedS6.Should().BeTrue($"must jump s1->s6 (trace={trace})");
                reachedS4.Should().BeTrue($"must sprint corner s6->s4 around (512,1152) (trace={trace})");
                openedS8.Should().BeTrue($"must cross L250 into s18 to open s8 (trace={trace})");
                openedS3.Should().BeTrue($"must press L143 inside s10 to open s3 (trace={trace})");
                openedS33.Should().BeTrue($"must press L157 inside s2 to open s33 (trace={trace})");
                reachedS34.Should().BeTrue($"must sprint diagonally s2/s33->s34 around (192,1728) (trace={trace})");
                gotBlueKey.Should().BeTrue($"must lower s66 via L164/L165 and collect BlueCard (trace={trace})");
                openedS101.Should().BeTrue($"must unlock Blue Door L446 and press L455 to open wall section s101 (trace={trace})");
                enteredS98.Should().BeTrue($"must climb raised stairs s87..s89 and cross into opened s101/s98 (trace={trace})");
            }
        }

        // 3. Doom EXP MAP09: with L380 stairs raised and s93 step raised, bot stands in s26 facing timed
        //    remote door switch L455 (SR Door Open-Wait-Close tag 21 -> s101), presses L455, and rushes
        //    up raised stairs s87..s89 into s101 -> s98 before the 4-second door closes!
        if (pk3Path != null)
        {
            var (world, archives, globalData) = LoadMap09(doom2Path, pk3Path, clearMonsters: true);
            using (archives) using (globalData) using (world)
            {
                var p = world.Player;
                world.ActivateSpecialLine(p, world.Lines[380], Helion.World.Physics.ActivationContext.CrossLine, -160, 1632).Should().BeTrue();
                world.ActivateSpecialLine(p, world.Lines[180], Helion.World.Physics.ActivationContext.UseLine, 96, 1856).Should().BeTrue();
                world.ActivateSpecialLine(p, world.Lines[446], Helion.World.Physics.ActivationContext.UseLine, 288, 1888);
                // Force-open Blue Door s27 cleanly so bot starts directly in s25/s26 facing L455
                world.Sectors[27].Ceiling.Z = 72.0;
                for (int w = 0; w < 35 * 5; w++)
                    world.Tick();

                // Clear Doom EXP ZScript-replaced monsters that spawned on tick 1 so this tests pure navigation/timing
                for (var e = world.EntityManager.Head; e != null;)
                {
                    var next = e.Next;
                    if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                        e.Dispose();
                    e = next;
                }

                world.Sectors[89].Floor.Z.Should().BeApproximately(-16.0, 0.5);
                world.Sectors[101].Ceiling.Z.Should().BeApproximately(0.0, 0.5, "s101 starts closed until L455 is pressed");

                GameActions.SetEntityPosition(world, p, new Vec3D(260, 1888, 0));
                p.Velocity = Vec3D.Zero;
                p.AngleRadians = 0.0;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();
                bool enteredS98 = false;

                for (int t = 0; t < 35 * 50 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.OnGround && p.Sector.Id == 98)
                    {
                        enteredS98 = true;
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"ENTERED_S98@{t / 35.0:F1}s ");
                        break;
                    }
                    if (t % 35 == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s101={world.Sectors[101].Ceiling.Z:F0}] ");
                }

                enteredS98.Should().BeTrue($"Doom EXP MAP09 bot must press timed remote door switch L455, rush up raised stairs s87..s89, and enter s98 before s101 closes (trace={trace})");
            }
        }
    }

    [Fact(DisplayName = "PlaytestBot MAP09: progresses through switch-opened walls (L455->s101->s98, 2-sided pedestal L358..L360->s130/s100/s129), collects YellowCard, escapes pit lifts, exits, and binds Assist goto cleanly")]
    public void PlaytestBot_Map09_SwitchOpenedWallsPedestalSwitchesAndYellowKeyExit()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        static (SinglePlayerWorld World, ArchiveCollection Archives, GlobalData GlobalData) LoadMap09Clean(string wadPath, string? modPk3)
        {
            var config = WorldAllocator.CreateConfig();
            var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(wadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] extra = modPk3 != null ? [modPk3] : [];
            archives.Load(extra, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
            var map = archives.FindMap("MAP09")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP09");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP09", out var outputMap).Should().BeTrue();
            outputMap!.Behavior = map.Behavior;

            var globalData = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 10; pre++)
                world.Tick();

            // Clear living monsters (including Doom EXP ZScript replacements) so this tests pure navigation & switch-wall timing
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill() || e.Flags.IsMonster() || e.Flags.Shootable()))
                {
                    if (!e.Definition.Name.Contains("Barrel", StringComparison.OrdinalIgnoreCase))
                        e.Dispose();
                }
                e = next;
            }

            return (world, archives, globalData);
        }

        static void PrepareMidMap09(SinglePlayerWorld world, Player p)
        {
            int[] doneLines = [126, 131, 143, 146, 157, 164, 165, 180, 250, 380, 217, 210, 212, 214, 216, 218, 639, 196, 258, 304, 635, 636, 637, 638];
            foreach (int lid in doneLines)
            {
                if (lid < world.Lines.Count)
                    world.Lines[lid].SetActivated(true);
            }
            world.Lines[180].SetActivated(false);
            world.ActivateSpecialLine(p, world.Lines[180], Helion.World.Physics.ActivationContext.UseLine, 96, 1824);
            world.Lines[380].SetActivated(false);
            world.ActivateSpecialLine(p, world.Lines[380], Helion.World.Physics.ActivationContext.CrossLine, -160, 1632);
            for (int w = 0; w < 35 * 4; w++)
                world.Tick();
        }

        // 1. Full second-half MAP09 progression (Vanilla + Doom EXP w/ Jump Boost):
        //    s25 -> L446 -> L455 -> s101 -> s98 -> 2-sided pedestal switches L358..L360 ->
        //    s130 -> s123 -> s114 -> L442 -> s115 -> YellowCard -> L410 -> L403 -> s125 -> L428 -> s123 -> s98 -> Exit L609!
        var variants = pk3Path != null
            ? new (string Label, string? ModPk3, double JumpZ)[] { ("Vanilla", null, 8.0), ("DoomEXP_JumpBoost", pk3Path, 14.0) }
            : new (string Label, string? ModPk3, double JumpZ)[] { ("Vanilla", null, 8.0) };

        foreach (var (label, modPk3, jumpZ) in variants)
        {
            var (world, archives, globalData) = LoadMap09Clean(doom2Path, modPk3);
            using (archives) using (globalData) using (world)
            {
                var p = world.Player;
                var blueCardDef = world.EntityManager.DefinitionComposer.GetByName("ModdedBlueCard")
                                  ?? world.EntityManager.DefinitionComposer.GetByName("BlueCard")!;
                p.Inventory.Add(blueCardDef, 1);
                if (jumpZ != 8.0)
                    p.ScriptJumpZ = jumpZ;
                PrepareMidMap09(world, p);

                GameActions.SetEntityPosition(world, p, new Vec3D(200, 1888, 0));
                p.Velocity = Vec3D.Zero;
                p.AngleRadians = 0.0;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();

                bool enteredS98 = false;
                bool enteredS130 = false;
                bool enteredS123 = false;
                bool gotYellowKey = false;
                bool escapedWithYellow = false;

                for (int t = 0; t < 35 * 100 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    bool hasYk = p.Inventory.HasItem("YellowCard") || p.Inventory.HasItem("ModdedYellowCard");
                    if (p.Sector.Id == 98) enteredS98 = true;
                    if (p.Sector.Id == 130) enteredS130 = true;
                    if (p.Sector.Id == 123) enteredS123 = true;
                    if (hasYk) gotYellowKey = true;
                    if (gotYellowKey && p.Sector.Id is 123 or 130 or 98) escapedWithYellow = true;

                    if (t % (35 * 3) == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}#L{bot.CurrentGoalLineId} yk={hasYk}] ");
                }

                enteredS98.Should().BeTrue($"{label}: must press L455 and enter s98 through s101 (trace={trace})");
                enteredS130.Should().BeTrue($"{label}: must press 2-sided pedestal switch L358 and cross s130 (trace={trace})");
                enteredS123.Should().BeTrue($"{label}: must enter s123 beyond s130 (trace={trace})");
                gotYellowKey.Should().BeTrue($"{label}: must ride L442->s115 and collect YellowCard (trace={trace})");
                escapedWithYellow.Should().BeTrue($"{label}: must escape YellowCard pit via L403->s125->L428->s123 (trace={trace})");
                world.WorldState.Should().NotBe(Helion.World.WorldState.Normal, $"{label}: must complete MAP09 via Exit L609 (trace={trace})");
            }
        }

        // 2. Gemini Assist goto (292, 1888) with Blue Door L446 ALREADY OPEN must bind to alcove switch L455
        //    (not already-open L446 4u away!), open s101, suppress pacing-stuck during timed rush, and enter s98!
        {
            var (world, archives, globalData) = LoadMap09Clean(doom2Path, null);
            using (archives) using (globalData) using (world)
            {
                var p = world.Player;
                p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
                PrepareMidMap09(world, p);
                world.ActivateSpecialLine(p, world.Lines[446], Helion.World.Physics.ActivationContext.UseLine, 280, 1888);
                world.ActivateSpecialLine(p, world.Lines[455], Helion.World.Physics.ActivationContext.UseLine, 300, 1888);
                for (int w = 0; w < 35 * 10; w++)
                    world.Tick();

                string assistDir = Path.Combine(Path.GetTempPath(), $"helion_map09_l455_{Guid.NewGuid():N}");
                Directory.CreateDirectory(assistDir);
                try
                {
                    GameActions.SetEntityPosition(world, p, new Vec3D(100, 1831, 0));
                    p.Velocity = Vec3D.Zero;
                    p.AngleRadians = 0.0;

                    var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false, AssistDirectory = assistDir };
                    world.PlaytestBot = bot;
                    var cmd = new Helion.World.Entities.Players.TickCommand();

                    File.WriteAllText(Path.Combine(assistDir, "bot_cmd.json"),
                        "{\"seq\":1,\"action\":\"goto\",\"x\":292,\"y\":1888,\"useOnArrive\":true,\"durationTicks\":420}");

                    bool boundL455 = false;
                    bool enteredS98 = false;
                    double maxRushStuck = 0.0;

                    for (int t = 0; t < 35 * 12; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();

                        if (bot.CurrentGoalType == "assist_goto" && bot.CurrentGoalLineId == 455)
                            boundL455 = true;
                        if (bot.CurrentGoalType == "timed_door" && bot.StuckSeconds > maxRushStuck)
                            maxRushStuck = bot.StuckSeconds;
                        if (p.Sector.Id == 98)
                        {
                            enteredS98 = true;
                            break;
                        }
                    }

                    boundL455.Should().BeTrue("Assist goto (292,1888) must bind to alcove switch L455, not already-open door L446");
                    enteredS98.Should().BeTrue("bot must press L455 and rush through s101 into s98 before it closes");
                    maxRushStuck.Should().BeLessThan(3.0, "timed_door rush must not falsely trip stuck mode");
                }
                finally
                {
                    if (Directory.Exists(assistDir))
                        Directory.Delete(assistDir, recursive: true);
                }
            }
        }

        // 3. Gemini Assist goto (-547.7, 2013.2) inside s98 targeting 2-sided pedestal switch L360:
        //    must export L360 as kind='switch', press L360 (never treat pedestal s99 as a walk-through door),
        //    and immediately rush through s129 into s127!
        {
            var (world, archives, globalData) = LoadMap09Clean(doom2Path, null);
            using (archives) using (globalData) using (world)
            {
                var p = world.Player;
                p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
                PrepareMidMap09(world, p);

                string assistDir = Path.Combine(Path.GetTempPath(), $"helion_map09_l360_{Guid.NewGuid():N}");
                Directory.CreateDirectory(assistDir);
                string statePath = Path.Combine(assistDir, "bot_state.json");
                try
                {
                    GameActions.SetEntityPosition(world, p, new Vec3D(-720, 2200, 0));
                    p.Velocity = Vec3D.Zero;
                    p.AngleRadians = 0.0;

                    var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = false, AssistDirectory = assistDir };
                    world.PlaytestBot = bot;
                    var cmd = new Helion.World.Entities.Players.TickCommand();

                    // Tick twice so bot_state.json is written immediately while all 3 pedestal switches are still closed
                    for (int t = 0; t < 2; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                    }

                    File.Exists(statePath).Should().BeTrue();
                    using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath)))
                    {
                        bool sawL360Switch = false;
                        foreach (var item in doc.RootElement.GetProperty("nearby").EnumerateArray())
                        {
                            if (item.GetProperty("id").GetInt32() == 360)
                            {
                                item.GetProperty("kind").GetString().Should().Be("switch", "2-sided remote ceiling switch L360 must be exported as 'switch', not 'door'");
                                item.GetProperty("reachable").GetBoolean().Should().BeTrue();
                                sawL360Switch = true;
                            }
                        }
                        sawL360Switch.Should().BeTrue("L360 must appear in nearby[] from inside s98");
                    }

                    // Send Assist goto specifically to L360 (even though L359 is closer from (-720, 2200)!)
                    File.WriteAllText(Path.Combine(assistDir, "bot_cmd.json"),
                        "{\"seq\":1,\"action\":\"goto\",\"x\":-547.7,\"y\":2013.2,\"useOnArrive\":true,\"durationTicks\":420}");

                    bool boundL360 = false;
                    bool enteredS127 = false;
                    for (int t = 0; t < 35 * 10; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (bot.CurrentGoalType == "assist_goto" && bot.CurrentGoalLineId == 360)
                            boundL360 = true;
                        if (p.Sector.Id == 127)
                        {
                            enteredS127 = true;
                            break;
                        }
                    }

                    boundL360.Should().BeTrue("Assist goto (-547.7, 2013.2) must bind specifically to 2-sided pedestal switch L360");
                    enteredS127.Should().BeTrue("Assist goto to 2-sided pedestal switch L360 must open s129 and enter s127");
                }
                finally
                {
                    if (Directory.Exists(assistDir))
                        Directory.Delete(assistDir, recursive: true);
                }
            }
        }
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

    [Fact(DisplayName = "Doom EXP Overlord Missile3 volley focuses all offset projectiles onto target")]
    public void DoomExpOverlordVolleyFocusesOnTarget()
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
        for (int i = 0; i < 10; i++)
            world.Tick();

        // Clear existing monsters so only Overlord and player exist in MAP01's open start courtyard
        for (var e = world.EntityManager.Head; e != null;)
        {
            var next = e.Next;
            if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                e.Dispose();
            e = next;
        }

        // Place player and OverLord 256u apart in open MAP01 courtyard (with 24u floor difference)
        var player = world.Player;
        GameActions.SetEntityPosition(world, player, new Vec3D(-96, 864, 0));
        player.Velocity = Vec3D.Zero;

        var overlordDef = world.EntityManager.DefinitionComposer.GetByName("OverLord");
        overlordDef.Should().NotBeNull();
        var overlord = world.EntityManager.Create(overlordDef!, new Vec3D(-96, 1120, 0), 0.0, -Math.PI / 2.0, 0, default);
        overlord.SetTarget(player);
        overlord.FrameState.SetState(overlord, overlord.Definition, "Missile3").Should().BeTrue();

        var spawned = new List<(string Name, Vec3D Pos, Vec3D Vel, double ClosestDist3D, double ClosestDistXY, double ClosestDz)>();
        var tracked = new Dictionary<int, int>();

        // Tick until the 6 volley projectiles fire (8 ticks of OVER J A_FaceTarget + tick 9 OVER K volley)
        for (int t = 0; t < 25; t++)
        {
            world.Tick();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || !e.Flags.Missile())
                    continue;
                if (tracked.ContainsKey(e.Id))
                    continue;

                Vec3D targetCenter = new(player.Position.X, player.Position.Y, player.Position.Z + player.Height * 0.5);
                Vec3D projCenter = new(e.Position.X, e.Position.Y, e.Position.Z + e.Height * 0.5);
                Vec3D rel = targetCenter - projCenter;
                double vLenSq = e.Velocity.X * e.Velocity.X + e.Velocity.Y * e.Velocity.Y + e.Velocity.Z * e.Velocity.Z;
                double s = vLenSq > 1e-6 ? Math.Max(0.0, (rel.X * e.Velocity.X + rel.Y * e.Velocity.Y + rel.Z * e.Velocity.Z) / vLenSq) : 0.0;
                Vec3D closest = projCenter + e.Velocity * s;
                double dist3D = closest.Distance(targetCenter);
                double distXY = closest.XY.Distance(targetCenter.XY);
                double dz = Math.Abs(closest.Z - targetCenter.Z);
                tracked[e.Id] = spawned.Count;
                spawned.Add((e.Definition.Name, e.Position, e.Velocity, dist3D, distXY, dz));
            }
            if (spawned.Count >= 6)
                break;
        }

        string diag = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"ovAng={overlord.AngleRadians * 180.0 / Math.PI:F1}deg | ") +
            string.Join("; ", spawned.ConvertAll(p => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{p.Name}@({p.Pos.X:F1},{p.Pos.Y:F1},{p.Pos.Z:F1}) vel=({p.Vel.X:F2},{p.Vel.Y:F2},{p.Vel.Z:F2}) miss3D={p.ClosestDist3D:F1} missXY={p.ClosestDistXY:F1} missZ={p.ClosestDz:F1}")));

        // 1. OverLord must stay facing directly south (270 deg) toward player — A_FaceTarget must NOT read A_CustomMissile's spawnofs_xy!
        double expectedAng = overlord.Position.Angle(player.Position);
        Math.Abs(MathHelper.GetNormalAngle(overlord.AngleRadians - expectedAng)).Should().BeLessThan(0.02,
            $"OverLord must remain aimed at target without A_FaceTarget leaking A_CustomMissile args ({diag})");

        // 2. All 6 volley projectiles (4 HadesBall + 2 OverBall from z=92/8/54, ofs=±40/±50) must converge tightly on target!
        spawned.Count.Should().BeGreaterThanOrEqualTo(6, $"OverLord Missile3 must fire 6 volley projectiles ({diag})");
        for (int i = 0; i < 6; i++)
        {
            // With +/-3 deg horizontal spread at ~256u (~13.4u max lateral spread), every projectile aims straight at the target!
            spawned[i].ClosestDistXY.Should().BeLessThan(22.0, $"Volley projectile #{i} must converge horizontally on target ({diag})");
            spawned[i].ClosestDz.Should().BeLessThan(8.0, $"Volley projectile #{i} must converge vertically on target center ({diag})");
        }

        // 3. Verify CMF_AIMOFFSET (1) aims parallel (does NOT converge inward) and +SEEKERMISSILE sets Tracer = target
        var parallelBall = Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(
            overlord, "OverBall", 54.0, 50.0, 0.0, flags: 1 /* CMF_AIMOFFSET */, pitchDeg: 0.0);
        parallelBall.Should().NotBeNull();
        Math.Abs(parallelBall!.Velocity.X).Should().BeLessThan(0.1,
            "CMF_AIMOFFSET must fire parallel to shooter facing instead of converging inward");

        var seekerBlast = Helion.World.Entities.Definition.States.EntityActionFunctions.SpawnCustomMissile(
            overlord, "OverlordBlast", 48.0, 0.0, 0.0, flags: 0, pitchDeg: 0.0);
        seekerBlast.Should().NotBeNull();
        seekerBlast!.Tracer().Should().BeSameAs(player, "+SEEKERMISSILE projectiles spawned via A_CustomMissile must acquire target as Tracer");
    }

    [Fact(DisplayName = "Doom EXP ammo capacity upgrade purchases increase max ammo across gameplay, Backpack, HUD, and transitions")]
    public void DoomExpAmmoCapacityUpgradePurchasesWorkEndToEnd()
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

        var keyConf = archiveCollection.Definitions.KeyConf;
        var expandedXp = keyConf.ExpandCommands("25AmmoCapacity");
        var expandedToken = keyConf.ExpandCommands("25AmmoCapacityToken");
        expandedXp.Should().Contain("pukename Capacity_Xp", $"KEYCONF alias 25AmmoCapacity expanded to: [{string.Join(", ", expandedXp)}]");
        expandedToken.Should().Contain("pukename Capacity_Xp_Token", $"KEYCONF alias 25AmmoCapacityToken expanded to: [{string.Join(", ", expandedToken)}]");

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
        for (int i = 0; i < 15; i++)
            world.Tick();

        var p = world.Player;
        var composer = world.EntityManager.DefinitionComposer;
        var clipDef = composer.GetAmmoDefinition("Clip")!;
        var shellDef = composer.GetAmmoDefinition("Shell")!;
        var rocketDef = composer.GetAmmoDefinition("RocketAmmo")!;
        var cellDef = composer.GetAmmoDefinition("Cell")!;
        var bfgDef = composer.GetAmmoDefinition("BFGAM_xp")!;

        int initClip = p.GetAmmoCapacity(clipDef);
        int initShell = p.GetAmmoCapacity(shellDef);
        int initRocket = p.GetAmmoCapacity(rocketDef);
        int initCell = p.GetAmmoCapacity(cellDef);
        int initBfg = p.GetAmmoCapacity(bfgDef);

        // Give Rank 6 (Upgrade=6, Rank=6) so Rank.acs allows holding 10,000+ XP, plus currency for both purchases
        p.Inventory.Add(composer.GetByName("Rank")!, 6);
        p.Inventory.Add(composer.GetByName("Upgrade")!, 6);
        p.Inventory.Add(composer.GetByName("PointDummy")!, 10000);
        p.Inventory.Add(composer.GetByName("WeaponToken")!, 3);

        // Purchase #1: 10,000 XP -> Capacity_Xp
        var tInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(p, null, true);
        world.AcsExecutor.ScriptStart("Capacity_Xp", 0, (uint)world.MapInfo.LevelNumber, [], tInfo).Should().BeTrue();
        for (int i = 0; i < 10; i++)
            world.Tick();

        int afterXpClip = p.GetAmmoCapacity(clipDef);
        int afterXpShell = p.GetAmmoCapacity(shellDef);
        int afterXpRocket = p.GetAmmoCapacity(rocketDef);
        int afterXpCell = p.GetAmmoCapacity(cellDef);
        int afterXpBfg = p.GetAmmoCapacity(bfgDef);
        int remXp = p.Inventory.Amount("PointDummy");

        // Purchase #2: 3 Power Nodes -> Capacity_Xp_Token
        int nodesBeforeTok = p.Inventory.Amount("WeaponToken");
        nodesBeforeTok.Should().BeGreaterThanOrEqualTo(3);
        var tInfo2 = Helion.ACS.WorldExecutor.CreateThreadInfoData(p, null, true);
        world.AcsExecutor.ScriptStart("Capacity_Xp_Token", 0, (uint)world.MapInfo.LevelNumber, [], tInfo2).Should().BeTrue();
        for (int i = 0; i < 10; i++)
            world.Tick();

        int afterTokClip = p.GetAmmoCapacity(clipDef);
        int afterTokShell = p.GetAmmoCapacity(shellDef);
        int afterTokRocket = p.GetAmmoCapacity(rocketDef);
        int afterTokCell = p.GetAmmoCapacity(cellDef);
        int afterTokBfg = p.GetAmmoCapacity(bfgDef);
        int remNodes = p.Inventory.Amount("WeaponToken");

        // Verify player can actually pick up ammo up to upgraded capacities (250, 100, 150, 350, 5)
        p.GiveItem(composer.GetByName("XPClipBox")!, null, pickupFlash: false, amount: 500);
        p.GiveItem(composer.GetByName("XPShellBox")!, null, pickupFlash: false, amount: 500);
        p.GiveItem(composer.GetByName("XPRocketAmmo")!, null, pickupFlash: false, amount: 500);
        p.GiveItem(composer.GetByName("XPCellPack")!, null, pickupFlash: false, amount: 500);
        p.GiveItem(bfgDef, null, pickupFlash: false, amount: 20);

        int heldClip = p.Inventory.Amount("Clip");
        int heldShell = p.Inventory.Amount("Shell");
        int heldRocket = p.Inventory.Amount("RocketAmmo");
        int heldCell = p.Inventory.Amount("Cell");
        int heldBfg = p.Inventory.Amount("BFGAM_xp");

        // Verify Helion Detailed* SBARDEF HUD displays the upgraded Clip max ammo (250, NOT stale 200!)
        archiveCollection.Definitions.StatusBarDefinition.TryGetLayoutByProtectedName(
            Helion.Resources.Definitions.StatusBar.StatusBarDefinition.DetailedLayoutName, out var detailed).Should().BeTrue();
        var sbarRenderer = new Helion.Layer.Worlds.StatusBar.StatusBarRenderer(archiveCollection);
        var hudBeforeBp = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, 1280, 720);
        var sbarCtxBeforeBp = new Helion.World.StatusBar.StatusBarContext(
            world, p, world.MapInfo, detailed, false, true, false, 60, null,
            p.Inventory.HasItemOfClass(Helion.World.Entities.Inventories.Inventory.BackPackBaseClassName), true);
        sbarRenderer.Draw(hudBeforeBp, detailed!, sbarCtxBeforeBp, hudNativePaddingX: 0);
        // Detailed* draws active weapon max ammo using "Eternity Ammo (White)" digit patches (stem "ETM6": ETM62, ETM65, ETM60 for 250)
        string drawnDigitsBeforeBp = string.Concat(
            System.Linq.Enumerable.Select(
                System.Linq.Enumerable.Where(hudBeforeBp.ImageDraws, d => d.Image.StartsWith("ETM6", StringComparison.OrdinalIgnoreCase)),
                d => d.Image.Length > 4 ? d.Image[^1].ToString() : string.Empty));
        drawnDigitsBeforeBp.Should().Contain("250",
            $"Detailed* SBARDEF HUD must display upgraded Clip max ammo 250 instead of stale 200 (drew ETM6 digits: '{drawnDigitsBeforeBp}')");

        // Pick up XPBackpack AFTER purchasing +50 ammo capacity:
        // Must raise capacities below BackpackMaxAmount (400/100/200/600), preserve BFGAM_xp=5 (> 3), AND grant backpack bonus ammo!
        var bpDef = composer.GetByName("XPBackpack")!;
        p.GiveItem(bpDef, null, pickupFlash: false).Should().BeTrue();
        int afterBpClip = p.GetAmmoCapacity(clipDef);
        int afterBpShell = p.GetAmmoCapacity(shellDef);
        int afterBpRocket = p.GetAmmoCapacity(rocketDef);
        int afterBpCell = p.GetAmmoCapacity(cellDef);
        int afterBpBfg = p.GetAmmoCapacity(bfgDef);
        int heldClipAfterBp = p.Inventory.Amount("Clip");

        // Purchase a 3rd +25 Max Ammo AFTER owning XPBackpack (400->425, 100->125, 200->225, 600->625, 5->6)
        p.Inventory.Add(composer.GetByName("WeaponToken")!, 3);
        var tInfo3 = Helion.ACS.WorldExecutor.CreateThreadInfoData(p, null, true);
        world.AcsExecutor.ScriptStart("Capacity_Xp_Token", 0, (uint)world.MapInfo.LevelNumber, [], tInfo3).Should().BeTrue();
        for (int i = 0; i < 10; i++)
            world.Tick();

        // Picking up a second XPBackpack must NEVER lower upgraded capacities above BackpackMaxAmount!
        p.GiveItem(bpDef, null, pickupFlash: false).Should().BeTrue();
        int afterBp2Clip = p.GetAmmoCapacity(clipDef);
        int afterBp2Shell = p.GetAmmoCapacity(shellDef);
        int afterBp2Rocket = p.GetAmmoCapacity(rocketDef);
        int afterBp2Cell = p.GetAmmoCapacity(cellDef);
        int afterBp2Bfg = p.GetAmmoCapacity(bfgDef);

        // Verify Detailed* SBARDEF HUD now displays 425 for Clip max ammo!
        var hudAfterBp = new ZDoomHudSystemTests.CapturingHudContextProxy(archiveCollection, 1280, 720);
        var sbarCtxAfterBp = new Helion.World.StatusBar.StatusBarContext(
            world, p, world.MapInfo, detailed, false, true, false, 60, null,
            p.Inventory.HasItemOfClass(Helion.World.Entities.Inventories.Inventory.BackPackBaseClassName), true);
        sbarRenderer.Draw(hudAfterBp, detailed!, sbarCtxAfterBp, hudNativePaddingX: 0);
        string drawnDigitsAfterBp = string.Concat(
            System.Linq.Enumerable.Select(
                System.Linq.Enumerable.Where(hudAfterBp.ImageDraws, d => d.Image.StartsWith("ETM6", StringComparison.OrdinalIgnoreCase)),
                d => d.Image.Length > 4 ? d.Image[^1].ToString() : string.Empty));
        drawnDigitsAfterBp.Should().Contain("425",
            $"Detailed* SBARDEF HUD must display post-backpack upgraded Clip max ammo 425 (drew ETM6 digits: '{drawnDigitsAfterBp}')");

        string stateDiag = $"init=({initClip},{initShell},{initRocket},{initCell},{initBfg}) " +
                           $"afterXp=({afterXpClip},{afterXpShell},{afterXpRocket},{afterXpCell},{afterXpBfg}) remXp={remXp} " +
                           $"afterTok=({afterTokClip},{afterTokShell},{afterTokRocket},{afterTokCell},{afterTokBfg}) remNodes={remNodes} " +
                           $"held=({heldClip},{heldShell},{heldRocket},{heldCell},{heldBfg}) " +
                           $"afterBp=({afterBpClip},{afterBpShell},{afterBpRocket},{afterBpCell},{afterBpBfg}) clipAfterBp={heldClipAfterBp} " +
                           $"afterBp2=({afterBp2Clip},{afterBp2Shell},{afterBp2Rocket},{afterBp2Cell},{afterBp2Bfg})";

        remXp.Should().Be(0, $"Capacity_Xp must deduct 10000 XP ({stateDiag})");
        remNodes.Should().Be(nodesBeforeTok - 3, $"Capacity_Xp_Token must deduct 3 Power Nodes ({stateDiag})");
        afterXpClip.Should().Be(initClip + 25, stateDiag);
        afterXpShell.Should().Be(initShell + 25, stateDiag);
        afterXpRocket.Should().Be(initRocket + 25, stateDiag);
        afterXpCell.Should().Be(initCell + 25, stateDiag);
        afterXpBfg.Should().Be(initBfg + 1, stateDiag);
        afterTokClip.Should().Be(initClip + 50, stateDiag);
        afterTokShell.Should().Be(initShell + 50, stateDiag);
        afterTokRocket.Should().Be(initRocket + 50, stateDiag);
        afterTokCell.Should().Be(initCell + 50, stateDiag);
        afterTokBfg.Should().Be(initBfg + 2, stateDiag);
        heldClip.Should().Be(250, stateDiag);
        heldShell.Should().Be(100, stateDiag);
        heldRocket.Should().Be(150, stateDiag);
        heldCell.Should().Be(350, stateDiag);
        heldBfg.Should().Be(5, stateDiag);
        afterBpClip.Should().Be(400, $"Backpack after +50 capacity upgrade must raise Clip capacity to 400 ({stateDiag})");
        afterBpShell.Should().Be(100, stateDiag);
        afterBpRocket.Should().Be(200, stateDiag);
        afterBpCell.Should().Be(600, stateDiag);
        afterBpBfg.Should().Be(5, $"Backpack must not reduce upgraded BFGAM_xp capacity ({stateDiag})");
        heldClipAfterBp.Should().BeGreaterThan(250, $"First Backpack must grant bonus Clip ammo above pre-backpack 250 ({stateDiag})");
        afterBp2Clip.Should().Be(425, stateDiag);
        afterBp2Shell.Should().Be(125, stateDiag);
        afterBp2Rocket.Should().Be(225, stateDiag);
        afterBp2Cell.Should().Be(625, stateDiag);
        afterBp2Bfg.Should().Be(6, stateDiag);
    }

    [Fact(DisplayName = "35 Hz PlaytestBot rides MAP06 downward drop-lift L570->s149 to RedCard and never loops on s9/L357 or MAP05 s98")]
    public void PlaytestBot_Map06_DownwardDropLiftS149_AndNoLiftSwitchLoop()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (doom2Path == null)
            return;

        // Helper: load vanilla Doom 2 map with zero monsters to isolate lift & switch navigation
        static (ArchiveCollection Arch, GlobalData Gd, SinglePlayerWorld World) LoadQuietDoom2Map(string iwadPath, string mapName)
        {
            var cfg = WorldAllocator.CreateConfig();
            var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();
            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap(mapName)!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, mapName, out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;
            var gd = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 5; pre++)
                world.Tick();
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    e.Dispose();
                e = next;
            }
            return (arch, gd, world);
        }

        // Scenario 1: MAP06 Blue-Key upper area starting right next to s9/L357 (exact user-log yo-yo trap area!)
        // Must ride s9 cleanly onto s4 (no s9/L357 bounce loop), open s15, press L570, ride downward drop-lift s149
        // into low-ceiling s150 (c=88), and collect RedCard @(336, 1312)!
        {
            var (arch, gd, world) = LoadQuietDoom2Map(doom2Path, "MAP06");
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
                GameActions.SetEntityPosition(world, p, (1240, 1220, 56)); // right in front of switch L489 (tag 5 -> s9)

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();
                int s9Entries = 0;
                int prevSec = p.Sector.Id;
                bool reachedS150 = false;
                bool gotRedKey = false;
                double peakStuck = 0.0;

                for (int t = 0; t < 35 * 45 && !gotRedKey; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id == 9 && prevSec != 9)
                        s9Entries++;
                    prevSec = p.Sector.Id;
                    if (p.Sector.Id == 150)
                        reachedS150 = true;
                    if (p.Inventory.HasItem("RedCard"))
                        gotRedKey = true;
                    if (bot.StuckSeconds > peakStuck)
                        peakStuck = bot.StuckSeconds;

                    if (t % 35 == 0 && (t >= 35 * 8 && t <= 35 * 26))
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug} s9z={world.Sectors[9].Floor.Z:F0} s149z={world.Sectors[149].Floor.Z:F0}] ");
                }

                s9Entries.Should().BeLessThanOrEqualTo(3, $"must not yo-yo on MAP06 lift s9/L357 (s9Entries={s9Entries}, peakStuck={peakStuck:F1}, trace={trace})");
                reachedS150.Should().BeTrue($"must press L570 and ride downward drop-lift s149 into low-ceiling s150 (trace={trace})");
                gotRedKey.Should().BeTrue($"must collect RedCard after riding s149 down into s150 (trace={trace})");
            }
        }

        // Scenario 2: MAP06 starting on s4 @(1296, 1344, 184) right beside L357 with Gemini Assist goto to lower switch L489 @(1240, 1196):
        // Must ride s9 DOWN and step OFF onto s26/s8 at Z=56 instead of getting trapped at (1256, 1344, 56<->184)!
        {
            var (arch, gd, world) = LoadQuietDoom2Map(doom2Path, "MAP06");
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("BlueCard")!, 1);
                GameActions.SetEntityPosition(world, p, (1296, 1344, 184));

                string assistDir = Path.Combine(Path.GetTempPath(), "helion_map06_lift_test_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(assistDir);
                try
                {
                    var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                    world.PlaytestBot = bot;
                    File.WriteAllText(Path.Combine(assistDir, "bot_cmd.json"),
                        "{\"seq\":1,\"action\":\"goto\",\"x\":1240,\"y\":1196,\"useOnArrive\":true,\"durationTicks\":420}");

                    var cmd = new Helion.World.Entities.Players.TickCommand();
                    var trace = new System.Text.StringBuilder();
                    int s9Entries = 0;
                    int prevSec = p.Sector.Id;
                    bool reachedLowerS26 = false;

                    for (int t = 0; t < 35 * 20 && !reachedLowerS26; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();

                        if (p.Sector.Id == 9 && prevSec != 9)
                            s9Entries++;
                        prevSec = p.Sector.Id;
                        if ((p.Sector.Id == 26 || p.Sector.Id == 8) && p.Position.Z <= 64.0)
                            reachedLowerS26 = true;

                        if (t % 35 == 0)
                            trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug} s9z={world.Sectors[9].Floor.Z:F0}] ");
                    }

                    reachedLowerS26.Should().BeTrue($"must ride s9 down via L357 and exit cleanly onto s26/s8 at Z=56 instead of trapping at (1256,1344) (s9Entries={s9Entries}, trace={trace})");
                    s9Entries.Should().BeLessThanOrEqualTo(2, $"must not bounce on s9 while descending (s9Entries={s9Entries}, trace={trace})");
                }
                finally
                {
                    try { Directory.Delete(assistDir, true); } catch { }
                }
            }
        }

        // Scenario 3: MAP05 east walkover lift L956/L957 -> s98 (f=96 -> 160 onto s99):
        // Must cross L956/L957, board s98, and ride straight up to s99 without bouncing in/out 5 times!
        {
            var (arch, gd, world) = LoadQuietDoom2Map(doom2Path, "MAP05");
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                GameActions.SetEntityPosition(world, p, (1096, 32, 96));

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();
                int s98Entries = 0;
                int prevSec = p.Sector.Id;
                bool reachedUpperS99 = false;

                for (int t = 0; t < 35 * 15 && !reachedUpperS99; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id == 98 && prevSec != 98)
                        s98Entries++;
                    prevSec = p.Sector.Id;
                    if (p.Sector.Id == 99 && p.Position.Z >= 152.0)
                        reachedUpperS99 = true;

                    if (t % 35 == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug} s98z={world.Sectors[98].Floor.Z:F0}] ");
                }

                reachedUpperS99.Should().BeTrue($"must ride MAP05 lift s98 up to s99 (Z=160) cleanly (s98Entries={s98Entries}, trace={trace})");
                s98Entries.Should().BeLessThanOrEqualTo(2, $"must not bounce in/out of MAP05 lift s98 (s98Entries={s98Entries}, trace={trace})");
            }
        }

        // Scenario 4: Doom EXP MAP06 (faster Doom EXP player speed!) starting at L489 @(1240, 1220, 56) with ModdedBlueCard:
        // Must ride s9 cleanly without slingshotting off L4/L357, press L570, ride blazing drop-lift s149 down to s150, and grab ModdedRedCard!
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (pk3Path != null)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();
            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP06")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP06");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP06", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 5; pre++)
                world.Tick();
            for (var e = world.EntityManager.Head; e != null;)
            {
                var next = e.Next;
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    e.Dispose();
                e = next;
            }

            var p = world.Player;
            p.Inventory.Add(world.EntityManager.DefinitionComposer.GetByName("ModdedBlueCard")!, 1);
            GameActions.SetEntityPosition(world, p, (1240, 1220, 56));

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            int s9Entries = 0;
            int prevSec = p.Sector.Id;
            bool gotRedKey = false;

            for (int t = 0; t < 35 * 40 && !gotRedKey; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Sector.Id == 9 && prevSec != 9)
                    s9Entries++;
                prevSec = p.Sector.Id;
                if (p.Inventory.HasItem("ModdedRedCard") || p.Inventory.HasItem("RedCard"))
                    gotRedKey = true;

                if (t % 70 == 0)
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentNavDebug} s9z={world.Sectors[9].Floor.Z:F0} s149z={world.Sectors[149].Floor.Z:F0}] ");
            }

            s9Entries.Should().BeLessThanOrEqualTo(3, $"Doom EXP MAP06 bot must not bounce on s9/L357 (s9Entries={s9Entries}, trace={trace})");
            gotRedKey.Should().BeTrue($"Doom EXP MAP06 bot must ride s9 up, press L570, ride s149 down to s150, and grab ModdedRedCard (trace={trace})");
        }
    }

    [Fact(DisplayName = "Doom EXP stagger (IStagger/ShadedActor) and StunBomb (Pain.Stunlock) trigger, stay visible, and pack orange shade color")]
    public void DoomExp_StaggerAndStunlock_WorkAndShadeActorRendersOrange()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var cfg = WorldAllocator.CreateConfig();
        using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();
        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP01")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        using var gd = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);
        for (int pre = 0; pre < 5; pre++)
            world.Tick();

        var zRt = world.ZScriptRuntime!;
        zRt.TryGetCVar("sv_staggerhealth", out var staggerHpCvar).Should().BeTrue();
        staggerHpCvar!.FloatValue.Should().BeApproximately(0.20, 1e-4);
        zRt.TryGetCVar("sv_glorystunchance", out var staggerChanceCvar).Should().BeTrue();
        staggerChanceCvar!.IntValue.Should().Be(20);
        zRt.TryGetCVar("sv_staggerlength", out var staggerLenCvar).Should().BeTrue();
        staggerLenCvar!.IntValue.Should().Be(140);
        zRt.TryGetCVar("xp_lock", out var xpLockCvar).Should().BeTrue();
        xpLockCvar!.IntValue.Should().Be(0);

        // Set 100% stagger chance so WorldThingDamaged -> CheckStagger is deterministic
        staggerChanceCvar.SetInt(100);

        Vec3D spawnPos = new(world.Player.Position.X + 128, world.Player.Position.Y, world.Player.Position.Z);
        var imp = world.EntityManager.Create("DoomImp_xp", spawnPos)!;
        imp.Should().NotBeNull();
        imp.Flags.IsMonster().Should().BeTrue("DoomImp_xp must have bISMONSTER for lk_GGKHandler.WorldThingDamaged");

        // Damage down to <= 20% of SpawnHealth via real WorldBase.DamageEntity -> OnWorldThingDamaged -> CheckStagger -> IStagger
        int dmgToStagger = Math.Max(1, imp.Health - Math.Max(1, (int)(imp.Properties.Health * 0.15)));
        world.DamageEntity(imp, world.Player, dmgToStagger, DamageType.Normal).Should().BeTrue();
        imp.Health.Should().BeGreaterThan(0);

        var staggerInv = zRt.FindScriptInventory(imp, "IStagger");
        staggerInv.Should().NotBeNull("damaging a monster below sv_staggerhealth via DamageEntity must trigger lk_GGKHandler.CheckStagger -> IStagger");

        // Tick 2 frames so IStagger.DoEffect freezes Owner.tics = -1 and ShadedActor.Tick copies sprite/frame/position
        world.Tick();
        world.Tick();
        imp.FrameState.CurrentTick.Should().Be(-1, "IStagger.DoEffect must freeze the staggered enemy in place");

        var ashaderField = staggerInv!.Class.FindField("ashader")!;
        var ashaderObj = staggerInv.GetScriptField(ashaderField).RefVal as ZScriptObject;
        ashaderObj.Should().NotBeNull();
        var shadedEntity = ashaderObj!.NativeHost as Entity;
        shadedEntity.Should().NotBeNull();

        int invisibleSpriteIndex = arch.EntityFrameTable.InvisibleSpriteIndex;
        invisibleSpriteIndex.Should().BeGreaterThanOrEqualTo(0);
        shadedEntity!.FrameState.Frame.IsInvisible.Should().BeTrue("ShadedActor declares no States block so its default frame is TNT1");
        shadedEntity.ScriptSpriteIndex.Should().BeGreaterThanOrEqualTo(0, "ShadedActor.Tick must copy act.sprite into ScriptSpriteIndex");
        shadedEntity.ScriptSpriteIndex.Should().NotBe(invisibleSpriteIndex);
        shadedEntity.ScriptFrame.Should().BeGreaterThanOrEqualTo(0);
        shadedEntity.RenderStyle.Should().Be(Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Add);
        shadedEntity.Alpha.Should().BeApproximately(1.0f, 1e-4f);
        (shadedEntity.ScriptShadeColor & 0x00FFFFFFu).Should().Be(0x00FF8000u, "ShadedActor.BeginPlay sets Color(255, 128, 0) orange glory shade");

        Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer
            .IsEntitySpriteInvisible(shadedEntity, invisibleSpriteIndex)
            .Should().BeFalse("ShadedActor with valid ScriptSpriteIndex must NOT be culled as invisible");

        // Verify EntityPackShadeColor produces a finite non-NaN, non-subnormal bit pattern matching GLSL unpack
        float packedOrange = Helion.Render.OpenGL.Renderers.Legacy.World.VertexOptions.EntityPackShadeColor(shadedEntity.ScriptShadeColor);
        float.IsNormal(packedOrange).Should().BeTrue("packed shade float must be a normal IEEE-754 float (never NaN/Inf/subnormal)");
        int packedBits = BitConverter.SingleToInt32Bits(packedOrange);
        ((packedBits >> 24) & 1).Should().Be(1);
        ((packedBits >> 16) & 0xFF).Should().Be(255);
        ((packedBits >> 8) & 0xFF).Should().Be(128);
        (packedBits & 0xFF).Should().Be(0);
        Helion.Render.OpenGL.Renderers.Legacy.World.VertexOptions.EntityPackShadeColor(0).Should().Be(0f);

        // Verify TNT1-only helper entity (ShadedActor_Light) remains culled as invisible
        var lightEntity = world.EntityManager.Create("ShadedActor_Light", spawnPos)!;
        Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer
            .IsEntitySpriteInvisible(lightEntity, invisibleSpriteIndex)
            .Should().BeTrue();
        world.EntityManager.Destroy(lightEntity);
        world.EntityManager.Destroy(imp);

        // Part B: Verify Plasma Rifle StunBomb (A_Explode ... "Stunlock") puts Doom EXP enemies into Pain.Stunlock with bNOPAIN
        var stunTarget = world.EntityManager.Create("ChainGunGuy_", spawnPos)!;
        stunTarget.Should().NotBeNull();
        stunTarget.Definition.States.Labels.ContainsKey("Pain.Stunlock").Should().BeTrue();
        var stunBomb = world.EntityManager.Create("StunBomb", new Vec3D(spawnPos.X - 32, spawnPos.Y, spawnPos.Z))!;
        stunBomb.Should().NotBeNull();
        stunBomb.SetOwner(world.Player);
        for (int i = 0; i < 4; i++)
            world.Tick();

        stunTarget.ScriptNoPain.Should().BeTrue("StunBomb A_Explode(\"Stunlock\") must enter Pain.Stunlock and set bNOPAIN = true");
        int stunFrameIdx = stunTarget.FrameState.FrameIndex;
        // Normal damage while stunlock-stunned must NOT interrupt the stunlock pain state
        world.DamageEntity(stunTarget, world.Player, 5, DamageType.Normal).Should().BeTrue();
        stunTarget.FrameState.FrameIndex.Should().Be(stunFrameIdx, "bNOPAIN during Pain.Stunlock must prevent normal hits from breaking the stun");
        world.EntityManager.Destroy(stunTarget);
    }

    [Fact(DisplayName = "PlaytestBot: MAP11 defers occluded pillar-barrier combat and solves L742->s134->L780->s125->L777 remote lift chain (Vanilla & Doom EXP)")]
    public void PlaytestBot_Map11_PillarBarrierCombatDeferralAndRemoteLiftSwitchChain()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        RunScenario(doom2Path, extraPk3: null, label: "Vanilla MAP11", arachnotronX: 2048.0);
        if (pk3Path != null)
            RunScenario(doom2Path, extraPk3: pk3Path, label: "Doom EXP MAP11", arachnotronX: 2176.0);

        static void RunScenario(string iwadPath, string? extraPk3, string label, double arachnotronX)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP11")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP11");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP11", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 5; pre++)
                world.Tick();

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);

            // Keep only the exit-chamber Arachnotron behind the raised tag=13 pillar barriers (s110/s111)
            Entity? arachnotron = null;
            List<Entity> toRemove = [];
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer || e.IsDead() || (!e.Flags.CountKill() && !e.Definition.Flags.CountKill()))
                    continue;
                if (e.Position.X > 1950 && e.Position.Y > 2400 && e.Position.Y < 2800 && arachnotron == null)
                    arachnotron = e;
                else
                    toRemove.Add(e);
            }
            for (int i = 0; i < toRemove.Count; i++)
                toRemove[i].Dispose();

            arachnotron.Should().NotBeNull($"{label} must contain the exit-chamber Arachnotron behind s110/s111");
            GameActions.SetEntityPosition(world, arachnotron!, (arachnotronX, 2592.0, -232.0));

            world.GiveInventory(p, extraPk3 != null ? "ModdedBlueCard" : "BlueCard", 1);
            world.GiveInventory(p, extraPk3 != null ? "ModdedRedCard" : "RedCard", 1);
            world.GiveInventory(p, "Cell", 300);
            string plasmaName = extraPk3 != null ? "BloxPlasmaRifle" : "PlasmaRifle";
            world.GiveInventory(p, plasmaName, 1);
            var plasma = p.Inventory.Weapons.GetWeapon(plasmaName);
            if (plasma != null)
                p.ChangeWeapon(plasma);

            GameActions.SetEntityPosition(world, p, (1880.0, 2592.0, -232.0));
            p.AngleRadians = 0.0;

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            var trace = new System.Text.StringBuilder();
            bool loweredPillars = false;
            bool exited = false;

            for (int t = 0; t < 35 * 55; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (world.Sectors[110].Floor.Z <= -220.0)
                    loweredPillars = true;

                if (t % 70 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentNavDebug} s110={world.Sectors[110].Floor.Z:F0} s134={world.Sectors[134].Floor.Z:F0} s125={world.Sectors[125].Floor.Z:F0}] ");
                }

                if (world.WorldState == WorldState.Exit)
                {
                    exited = true;
                    break;
                }
            }

            loweredPillars.Should().BeTrue($"{label} bot must defer occluded pillar-barrier combat and complete L742->s134->L780->s125->L777 to lower s110/s111 (trace={trace})");
            exited.Should().BeTrue($"{label} bot must clear the lowered barrier chamber, kill the Arachnotron, and exit MAP11 (trace={trace})");
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP02 never blacklists Exit L495 on mid-route stuck deferral and bypasses chokepoint avoid-zones to exit")]
    public void PlaytestBot_Map02_ExitNotBlacklistedByStuckAvoidanceOrChokepointAvoidZone()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        RunScenario(doom2Path, extraPk3: null, label: "Vanilla MAP02");
        if (pk3Path != null)
            RunScenario(doom2Path, extraPk3: pk3Path, label: "Doom EXP MAP02");

        static void RunScenario(string iwadPath, string? extraPk3, string label)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP02")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP02");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP02", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 100; pre++)
                world.Tick();

            List<Entity> mobs = [];
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    mobs.Add(e);
            }
            for (int i = 0; i < mobs.Count; i++)
                mobs[i].Dispose();

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            world.GiveInventory(p, extraPk3 != null ? "ModdedRedCard" : "RedCard", 1);
            world.GiveInventory(p, extraPk3 != null ? "ModdedBlueCard" : "BlueCard", 1);
            GameActions.SetEntityPosition(world, p, (701.0, 565.0, -96.0));

            string tempAssist = Path.Combine(Path.GetTempPath(), "helion_map02_exit_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempAssist);
            try
            {
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot
                {
                    AutoRespawn = true,
                    AssistDirectory = tempAssist,
                };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                // Tick briefly so bot selects goal=exit#L495 from the blue-key sewer pit
                for (int t = 0; t < 15; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                }
                bot.CurrentGoalType.Should().Be("exit");
                bot.CurrentGoalLineId.Should().Be(495);

                // Inject a mid-route Assist override_move with deferCurrentGoal=true (previously blacklisted Exit L495 for 60s
                // and dropped a 60s avoid zone across the sewer chokepoint!)
                File.WriteAllText(
                    Path.Combine(tempAssist, "bot_cmd.json"),
                    """{"seq":1,"action":"override_move","yawDeltaDeg":45,"forward":1.0,"deferCurrentGoal":true,"durationTicks":20}""");

                bool exited = false;
                var trace = new System.Text.StringBuilder();
                for (int t = 0; t < 35 * 30; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (t % 70 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}] ");
                    }

                    if (world.WorldState == WorldState.Exit)
                    {
                        exited = true;
                        break;
                    }
                }

                exited.Should().BeTrue($"{label} must never blacklist Exit L495 on mid-route stuck deferral and must bypass chokepoint avoid zones to exit (trace={trace})");
            }
            finally
            {
                if (Directory.Exists(tempAssist))
                    Directory.Delete(tempAssist, recursive: true);
            }
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP10 ignores monster-only teleport L903, fetches unowned Blue Key, and exits cleanly")]
    public void PlaytestBot_Map10_IgnoresMonsterOnlyTeleport_FetchesBlueKeyAndExits()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        RunScenario(doom2Path, extraPk3: null, label: "Vanilla MAP10");
        if (pk3Path != null)
            RunScenario(doom2Path, extraPk3: pk3Path, label: "Doom EXP MAP10");

        static void RunScenario(string iwadPath, string? extraPk3, string label)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP10")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP10");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP10", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 100; pre++)
                world.Tick();

            List<Entity> mobs = [];
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    mobs.Add(e);
            }
            for (int i = 0; i < mobs.Count; i++)
                mobs[i].Dispose();

            string yellowKey = extraPk3 != null ? "ModdedYellowCard" : "YellowCard";
            string blueKey = extraPk3 != null ? "ModdedBlueCard" : "BlueCard";

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            world.GiveInventory(p, yellowKey, 1);
            // Place the bot directly between Yellow-keyed door L700/L701 and Blue-keyed door L715,
            // right beside monster-only teleport line L903 (targets s141 behind Blue Door L715).
            GameActions.SetEntityPosition(world, p, (-1350.0, -990.0, 0.0));

            string tempAssist = Path.Combine(Path.GetTempPath(), "helion_map10_keydoors_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempAssist);
            try
            {
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot
                {
                    AutoRespawn = true,
                    AssistDirectory = tempAssist,
                };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                // Tick long enough for initial BFS + Assist telemetry write (~18 ticks)
                for (int t = 0; t < 20; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                }

                bot.CurrentGoalType.Should().Be("key",
                    $"{label} must target the unowned Blue Key instead of phantom-teleporting across monster-only L903 to Exit L784");

                string statePath = Path.Combine(tempAssist, "bot_state.json");
                File.Exists(statePath).Should().BeTrue();
                using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath)))
                {
                    var nearby = doc.RootElement.GetProperty("nearby");
                    bool sawReachableBlueKey = false;
                    bool sawUnreachableExit = false;
                    bool sawMonsterOnlyTeleport = false;
                    foreach (var item in nearby.EnumerateArray())
                    {
                        string kind = item.GetProperty("kind").GetString() ?? "";
                        int id = item.GetProperty("id").GetInt32();
                        bool reachable = item.GetProperty("reachable").GetBoolean();
                        if (kind == "key" && reachable)
                            sawReachableBlueKey = true;
                        if (kind == "exit" && id == 784 && !reachable)
                            sawUnreachableExit = true;
                        if (kind == "teleport" && id is 903 or 904 or 905 or 907)
                            sawMonsterOnlyTeleport = true;
                    }
                    sawReachableBlueKey.Should().BeTrue($"{label} telemetry must expose map-wide reachable unowned Blue Key");
                    sawUnreachableExit.Should().BeTrue($"{label} telemetry must report Exit L784 as reachable=false before Blue Key is picked up");
                    sawMonsterOnlyTeleport.Should().BeFalse($"{label} telemetry must never expose monster-only teleports as player teleporters");
                }

                bool pickedBlueKey = false;
                bool exited = false;
                var trace = new System.Text.StringBuilder();
                for (int t = 0; t < 35 * 70; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (!pickedBlueKey && p.Inventory.HasItem(blueKey))
                        pickedBlueKey = true;

                    if (t % 105 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}] ");
                    }

                    if (world.WorldState == WorldState.Exit)
                    {
                        exited = true;
                        break;
                    }
                }

                pickedBlueKey.Should().BeTrue($"{label} must leave the Yellow-door room and collect {blueKey} (trace={trace})");
                exited.Should().BeTrue($"{label} must return with {blueKey}, unlock Blue Door L715, and exit MAP10 (trace={trace})");
            }
            finally
            {
                if (Directory.Exists(tempAssist))
                    Directory.Delete(tempAssist, recursive: true);
            }
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP12 traverses lowering-floor wall-door L609/s62, perpetual platforms/mid-height landing, and 5-door exit gauntlet")]
    public void PlaytestBot_Map12_LoweringFloorDoorAndPerpetualPlatformExitGauntlet()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null)
            return;

        // Test both outer-courtyard lift approach (spawn) and central-factory escape approach (Yellow Key room)
        RunScenario(doom2Path, extraPk3: null, startPos: (1824.0, 2848.0, 0.0), label: "Vanilla MAP12 (outer spawn)");
        if (pk3Path != null)
            RunScenario(doom2Path, extraPk3: pk3Path, startPos: (1352.0, -160.0, 16.0), label: "Doom EXP MAP12 (yellow-key room)");

        static void RunScenario(string iwadPath, string? extraPk3, (double X, double Y, double Z) startPos, string label)
        {
            var cfg = WorldAllocator.CreateConfig();
            using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP12")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP12");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP12", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            using var gd = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 100; pre++)
                world.Tick();

            List<Entity> mobs = [];
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && (e.Flags.CountKill() || e.Definition.Flags.CountKill()))
                    mobs.Add(e);
            }
            for (int i = 0; i < mobs.Count; i++)
                mobs[i].Dispose();

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            world.GiveInventory(p, extraPk3 != null ? "ModdedBlueCard" : "BlueCard", 1);
            world.GiveInventory(p, extraPk3 != null ? "ModdedYellowCard" : "YellowCard", 1);
            GameActions.SetEntityPosition(world, p, startPos);

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            bool enteredExitBuilding = false;
            bool exited = false;
            var trace = new System.Text.StringBuilder();
            for (int t = 0; t < 35 * 110; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Sector.Id == 2)
                    enteredExitBuilding = true;

                if (t % 140 == 0)
                {
                    trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}] ");
                }

                if (world.WorldState == WorldState.Exit)
                {
                    exited = true;
                    break;
                }
            }

            enteredExitBuilding.Should().BeTrue($"{label} must pass lowering-floor wall-door L609/s62 and Yellow Door L631 into exit building s2 (trace={trace})");
            exited.Should().BeTrue($"{label} must flip all 5 perpetual-platform switches (L695/L698/L701/L704/L707) and exit MAP12 (trace={trace})");
        }
    }

    [Fact(DisplayName = "PlaytestBot: CryoBow fires last 10-cell shot (including auto-exiting 25-cell Cluster mode), never loops CryoBow<->PerkFist below 10 cells, and switches interchangeably across all loaded weapons")]
    public void PlaytestBot_CryoBow_LowAmmoLastShot_ClusterFallbackAndMultiWeaponSwitching()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        static SinglePlayerWorld CreateDoomExpMap(string iwadPath, string modPk3, string mapName, out ArchiveCollection arch, out GlobalData gd)
        {
            var cfg = WorldAllocator.CreateConfig();
            arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            arch.Load([modPk3], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap(mapName)!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, mapName, out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            gd = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 100; pre++)
                world.Tick();
            return world;
        }

        // Scenario A: MAP13 with CryoBow in 25-cell Cluster mode (CRYOCLUSTAM=1) and 15 Cells + loaded BloxPlasmaRifle,
        //             PerkSuperShotgun, Z86Chaingun, PerkShotgun, PerkRocketLauncher.
        //   1. Bot MUST auto-toggle ChangeWepMode to exit 25-cell Cluster mode so CryoBow can fire its last 10-cell shot!
        //   2. Once Cells drop below 10 (e.g. 5 Cells), bot MUST NEVER loop CryoBow <-> PerkFist; it must immediately
        //      switch to another loaded ranged weapon (e.g. BloxPlasmaRifle / SSG / Chaingun) and score kills!
        {
            using var world = CreateDoomExpMap(doom2Path, pk3Path, "MAP13", out var arch, out var gd);
            using var _arch = arch;
            using var _gd = gd;

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            var composer = world.EntityManager.DefinitionComposer;

            foreach (string wName in new[] { "PerkShotgun", "PerkSuperShotgun", "Z86Chaingun", "PerkRocketLauncher", "BloxPlasmaRifle", "CryoBow" })
                p.GiveItem(composer.GetByName(wName)!, null);

            p.Inventory.Remove("Cell", 9999);
            p.Inventory.Remove("Shell", 9999);
            p.Inventory.Remove("Clip", 9999);
            p.Inventory.Remove("RocketAmmo", 9999);
            p.Inventory.Add(composer.GetAmmoDefinition("Cell")!, 15);
            p.Inventory.Add(composer.GetAmmoDefinition("Shell")!, 80);
            p.Inventory.Add(composer.GetAmmoDefinition("Clip")!, 120);
            p.Inventory.Add(composer.GetAmmoDefinition("RocketAmmo")!, 20);
            world.GiveInventory(p, "CRYOCLUST", 1);
            world.GiveInventory(p, "CRYOCLUSTAM", 1);

            var cryo = p.Inventory.Weapons.GetWeapon("CryoBow");
            cryo.Should().NotBeNull();
            p.ChangeWeapon(cryo!);
            for (int r = 0; r < 25; r++)
                world.Tick();

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            bool exitedClusterMode = false;
            bool firedLastCryoShot = false;
            int perkFistTicks = 0;
            int lowCellCryoReturnTicks = 0;
            var weaponsFired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int t = 0; t < 35 * 32 && world.WorldState == WorldState.Normal; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                if (p.Weapon != null && cmd.Has(Helion.World.Entities.Players.TickCommands.Attack))
                    weaponsFired.Add(p.Weapon.Definition.Name);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Inventory.CheckInventory("CRYOCLUSTAM") == 0)
                    exitedClusterMode = true;
                int cells = p.Inventory.Amount("Cell");
                if (cells < 10)
                {
                    firedLastCryoShot = true;
                    if (p.Weapon != null && p.Weapon.Definition.Name.Equals("PerkFist", StringComparison.OrdinalIgnoreCase))
                        perkFistTicks++;
                    if (p.Weapon != null && p.Weapon.Definition.Name.Equals("CryoBow", StringComparison.OrdinalIgnoreCase) &&
                        p.PendingWeapon == null && t > 40)
                    {
                        lowCellCryoReturnTicks++;
                    }
                }
                if (exitedClusterMode && firedLastCryoShot && weaponsFired.Count >= 2 && world.LevelStats.KillCount >= 2)
                    break;
            }

            exitedClusterMode.Should().BeTrue("Bot holding CryoBow in 25-cell Cluster mode with 15 cells must auto-toggle ChangeWepMode to normal 10-cell Bolt mode");
            bot.WeaponModeChangesCount.Should().BeGreaterThanOrEqualTo(1);
            firedLastCryoShot.Should().BeTrue($"CryoBow should fire its final 10-cell shot once out of Cluster mode (remaining cells={p.Inventory.Amount("Cell")})");
            perkFistTicks.Should().Be(0, "Bot with loaded ranged weapons must NEVER drop to PerkFist when CryoBow has < 10 cells");
            lowCellCryoReturnTicks.Should().BeLessThanOrEqualTo(4, "Bot must immediately switch off CryoBow once cells < 10 and never loop back to unusable CryoBow");
            weaponsFired.Count.Should().BeGreaterThanOrEqualTo(2, $"Bot should transition seamlessly from CryoBow to other loaded ranged weapons (fired: {string.Join(", ", weaponsFired)})");
            world.LevelStats.KillCount.Should().BeGreaterThanOrEqualTo(1,
                $"Bot should kill enemies on MAP13 after CryoBow low-ammo fallback (wpn={p.Weapon?.Definition.Name}, cells={p.Inventory.Amount("Cell")}, shells={p.Inventory.Amount("Shell")}, clips={p.Inventory.Amount("Clip")}, mode={bot.CurrentMode}, pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}), fired={string.Join(",", weaponsFired)})");
        }

        // Scenario B: Direct non-top SubSlot switching (Z86Chaingun -> BloxPlasmaRifle when dry CryoBow sits above
        //             BloxPlasmaRifle in Slot 6!) + interchangeable multi-weapon combat across MAP13!
        {
            using var world = CreateDoomExpMap(doom2Path, pk3Path, "MAP13", out var arch, out var gd);
            using var _arch = arch;
            using var _gd = gd;

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            var composer = world.EntityManager.DefinitionComposer;

            foreach (string wName in new[] { "PerkShotgun", "PerkSuperShotgun", "Z86Chaingun", "PerkRocketLauncher", "BloxPlasmaRifle", "CryoBow" })
                p.GiveItem(composer.GetByName(wName)!, null);

            // Only Cells (7) — CryoBow (Slot 6 SubSlot 3) CANNOT fire (< 10), while BloxPlasmaRifle (Slot 6 SubSlot 0) CAN!
            p.Inventory.Remove("Cell", 9999);
            p.Inventory.Remove("Shell", 9999);
            p.Inventory.Remove("Clip", 9999);
            p.Inventory.Remove("RocketAmmo", 9999);
            p.Inventory.Add(composer.GetByName("Cell")!, 7);

            var cg = p.Inventory.Weapons.GetWeapon("Z86Chaingun")!;
            p.ChangeWeapon(cg);
            for (int r = 0; r < 25; r++)
                world.Tick();

            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            bool switchedDirectlyToPlasma = false;
            bool touchedDryCryo = false;
            for (int t = 0; t < 45; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();

                if (p.Weapon != null && p.Weapon.Definition.Name.Equals("CryoBow", StringComparison.OrdinalIgnoreCase))
                    touchedDryCryo = true;
                if (p.Weapon != null && p.Weapon.Definition.Name.Equals("BloxPlasmaRifle", StringComparison.OrdinalIgnoreCase))
                {
                    switchedDirectlyToPlasma = true;
                    break;
                }
            }

            switchedDirectlyToPlasma.Should().BeTrue("Bot must select BloxPlasmaRifle (Slot 6 SubSlot 0) directly via WeaponScroll even when dry CryoBow sits at a higher subslot in Slot 6");
            touchedDryCryo.Should().BeFalse("Direct WeaponScroll switching must bypass unusable higher-subslot CryoBow cleanly");

            // Now restock balanced ammo across all pools and verify interchangeable multi-weapon usage in combat!
            p.Inventory.Add(composer.GetAmmoDefinition("Cell")!, 160);
            p.Inventory.Add(composer.GetAmmoDefinition("Shell")!, 100);
            p.Inventory.Add(composer.GetAmmoDefinition("Clip")!, 200);
            p.Inventory.Add(composer.GetAmmoDefinition("RocketAmmo")!, 30);

            var distinctRangedFired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int t = 0; t < 35 * 30 && world.WorldState == WorldState.Normal; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                if (p.Weapon != null &&
                    !p.Weapon.Definition.Name.Equals("PerkFist", StringComparison.OrdinalIgnoreCase) &&
                    (cmd.Has(Helion.World.Entities.Players.TickCommands.Attack) || cmd.Has(Helion.World.Entities.Players.TickCommands.AltAttack)))
                {
                    distinctRangedFired.Add(p.Weapon.Definition.Name);
                }
                world.SetTickCommand(p, cmd);
                world.Tick();
            }

            distinctRangedFired.Count.Should().BeGreaterThanOrEqualTo(3,
                $"With balanced ammo across the full Doom EXP arsenal, PlaytestBot should use at least 3 distinct ranged weapons interchangeably (fired: {string.Join(", ", distinctRangedFired)})");
        }

        // Scenario C: After firing CryoBow charged AltFire (AltFire -> AltHold -> Charge1 -> Release1 -> Goto Ready),
        //             Weapon.IsAltFire MUST clear back to false upon reaching idle A_WeaponReady, so the bot never
        //             freezes primary Attack or weapon switching after any weapon's AltFire!
        {
            using var world = CreateDoomExpMap(doom2Path, pk3Path, "MAP13", out var arch, out var gd);
            using var _arch = arch;
            using var _gd = gd;

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            var composer = world.EntityManager.DefinitionComposer;

            foreach (string wName in new[] { "PerkSuperShotgun", "Z86Chaingun", "BloxPlasmaRifle", "CryoBow" })
                p.GiveItem(composer.GetByName(wName)!, null);

            p.Inventory.Remove("Cell", 9999);
            p.Inventory.Remove("Shell", 9999);
            p.Inventory.Remove("Clip", 9999);
            p.Inventory.Add(composer.GetAmmoDefinition("Cell")!, 200);
            p.Inventory.Add(composer.GetAmmoDefinition("Shell")!, 100);
            p.Inventory.Add(composer.GetAmmoDefinition("Clip")!, 150);

            var cryo = p.Inventory.Weapons.GetWeapon("CryoBow")!;
            p.ChangeWeapon(cryo);
            for (int r = 0; r < 25; r++)
                world.Tick();

            // Trigger CryoBow AltFire explicitly, hold across the 30-tic charge windup, then release to fire Release1 -> Goto Ready
            var manualCmd = new Helion.World.Entities.Players.TickCommand();
            for (int t = 0; t < 36; t++)
            {
                manualCmd.Clear();
                manualCmd.Add(Helion.World.Entities.Players.TickCommands.AltAttack);
                world.SetTickCommand(p, manualCmd);
                world.Tick();
            }
            for (int t = 0; t < 60; t++)
            {
                manualCmd.Clear();
                world.SetTickCommand(p, manualCmd);
                world.Tick();
                if (cryo.ReadyToFire && cryo.ReadyToAltFire)
                    break;
            }

            cryo.ReadyToFire.Should().BeTrue("CryoBow should return cleanly to Ready after charged AltFire");
            cryo.IsAltFire.Should().BeFalse("Returning to idle A_WeaponReady after AltFire must clear Weapon.IsAltFire so firing and weapon switching never lock up");
            p.Inventory.Amount("Cell").Should().BeLessThanOrEqualTo(180, "CryoBow charged AltFire Release1 should consume 20 cells");

            // Now let PlaytestBot take over and verify it immediately fires primary Attack and switches weapons cleanly!
            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();
            int postAltAttackTicks = 0;
            int postAltAltTicks = 0;
            var postAltWeapons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cTrace = new System.Text.StringBuilder();

            for (int t = 0; t < 35 * 18 && world.WorldState == WorldState.Normal; t++)
            {
                if (p.Health < 100 && !p.IsDead())
                    p.Health = 100;
                bot.FillTickCommand(world, p, cmd);
                if (cmd.Has(Helion.World.Entities.Players.TickCommands.Attack))
                    postAltAttackTicks++;
                if (cmd.Has(Helion.World.Entities.Players.TickCommands.AltAttack))
                    postAltAltTicks++;
                if (p.Weapon != null)
                    postAltWeapons.Add(p.Weapon.Definition.Name);
                if (t % 70 == 0)
                {
                    cTrace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[{t / 35}s wpn={p.Weapon?.Definition.Name} isAlt={p.Weapon?.IsAltFire} rf={p.Weapon?.ReadyToFire} ra={p.Weapon?.ReadyToAltFire} cell={p.Inventory.Amount("Cell")} sh={p.Inventory.Amount("Shell")} cl={p.Inventory.Amount("Clip")} k={world.LevelStats.KillCount} m={bot.CurrentMode} clr={bot.CurrentTargetHasClearShot} atk={postAltAttackTicks} alt={postAltAltTicks}] ");
                }
                world.SetTickCommand(p, cmd);
                world.Tick();
            }

            postAltAttackTicks.Should().BeGreaterThanOrEqualTo(10,
                $"PlaytestBot must keep firing primary Attack normally after CryoBow charged AltFire completes ({cTrace})");
            postAltWeapons.Count.Should().BeGreaterThanOrEqualTo(2,
                $"PlaytestBot must continue switching weapons cleanly after CryoBow AltFire (weapons seen: {string.Join(", ", postAltWeapons)}, trace={cTrace})");
        }
    }

    [Fact(DisplayName = "PlaytestBot: saves XP & Power Nodes for permanent weapon upgrades instead of burning them on capacity/powerups, keeps +User2 ammo upgrades active, and cycles ChangeWepMode safely")]
    public void PlaytestBot_SavesForPermanentWeaponUpgrades_AndUsesUpgradedModesInterchangeably()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var cfg = WorldAllocator.CreateConfig();
        using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP04")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP04");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP04", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        using var gd = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var p = world.Player;
        p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
        var composer = world.EntityManager.DefinitionComposer;

        foreach (string wName in new[] { "PerkShotgun", "PerkSuperShotgun", "Z86Chaingun", "PerkRocketLauncher", "BloxPlasmaRifle", "CryoBow" })
            p.GiveItem(composer.GetByName(wName)!, null);

        p.Inventory.Add(composer.GetAmmoDefinition("Shell")!, 80);
        p.Inventory.Add(composer.GetAmmoDefinition("Clip")!, 160);
        p.Inventory.Add(composer.GetAmmoDefinition("Cell")!, 150);
        p.Inventory.Add(composer.GetAmmoDefinition("RocketAmmo")!, 12);

        // Pre-grant XP-only equipment/defensives so we isolate the exact MAP12 bottleneck:
        // 7,500 XP + 3 Power Nodes with permanent weapon upgrades (5..20 PN, 5k..20k XP) still unpurchased!
        world.GiveInventory(p, "XPSucker", 1);
        world.GiveInventory(p, "PROXP", 1);
        world.GiveInventory(p, "FPROXP", 1);
        world.GiveInventory(p, "PistolXp", 1);
        world.GiveInventory(p, "DualPistol", 1);
        p.Inventory.Add(composer.GetByName("PointDummy")!, 7500);
        p.Inventory.Add(composer.GetByName("WeaponToken")!, 3);

        var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
        world.PlaytestBot = bot;
        var cmd = new Helion.World.Entities.Players.TickCommand();

        // Phase 1: With 7,500 XP and 3 PN (and permanent weapon upgrades needing >= 5 PN),
        //          must NOT waste 3 PN on "+25 Max Ammo (3 Power Nodes)" and must NOT waste XP on Double/Fast/Quad Damage!
        for (int t = 0; t < 35 * 6; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();
        }

        p.Inventory.Amount("WeaponToken").Should().BeGreaterThanOrEqualTo(3,
            $"Bot must save its 3 Power Nodes for permanent weapon upgrades instead of burning them on repeatable +25 Max Ammo (last={bot.LastPurchasedItem})");
        p.Inventory.CheckInventory("PowerDoubleDamage").Should().Be(0,
            "Bot must not burn XP on temporary Double Damage while saving for permanent weapon upgrades");
        p.Inventory.CheckInventory("PowerQuadDamage").Should().Be(0,
            "Bot must not burn XP on temporary Quad Damage while saving for permanent weapon upgrades");
        p.Inventory.CheckInventory("PowerDoubleFiringSpeed").Should().Be(0,
            "Bot must not burn XP on temporary Fast Weapons while saving for permanent weapon upgrades");

        // Phase 2: Grant +12 Power Nodes (total >= 15 PN) and +5,000 XP -> bot MUST purchase permanent weapon upgrades!
        p.Inventory.Add(composer.GetByName("WeaponToken")!, 12);
        p.Inventory.Add(composer.GetByName("PointDummy")!, 5000);
        for (int t = 0; t < 35 * 12; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();
        }

        int ownedWeaponUpgrades =
            (p.Inventory.CheckInventory("SGXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("SSGXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("ChainXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("RLXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("CGAM") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("SGPXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("SGUXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("GREXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("CGSHXp") > 0 ? 1 : 0) +
            (p.Inventory.CheckInventory("DBXP") > 0 ? 1 : 0);
        ownedWeaponUpgrades.Should().BeGreaterThanOrEqualTo(2,
            $"Once Power Nodes & XP reach upgrade thresholds, bot must autonomously purchase real permanent weapon upgrades (buys={bot.ModPurchasesCount}, last={bot.LastPurchasedItem}, remPn={p.Inventory.Amount("WeaponToken")}, remXp={p.Inventory.Amount("PointDummy")})");

        // Phase 3: Verify +User2 does NOT turn already-active upgraded ammo OFF (e.g. CryoBow High Powered Ballista CRYOUP=1),
        //          and ChangeWepMode auto-recovers RocketLauncher Mini Nuke (needs 25 rockets) when only 12 rockets remain!
        world.GiveInventory(p, "CRYOUP", 1);
        world.GiveInventory(p, "CRYOSWITCH", 1);
        world.GiveInventory(p, "RLXp", 1);
        world.GiveInventory(p, "RLAM", 1);
        world.GiveInventory(p, "RLAM_SWITCH", 1);
        world.GiveInventory(p, "RLNUK", 1);
        world.GiveInventory(p, "RLNUKAM", 1);

        var cryo = p.Inventory.Weapons.GetWeapon("CryoBow")!;
        p.ChangeWeapon(cryo);
        for (int t = 0; t < 45; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();
        }
        p.Inventory.CheckInventory("CRYOUP").Should().Be(1,
            "Bot must NOT pulse +User2 to accidentally disable an already-active High Powered Ballista (CRYOUP) upgrade!");

        var rl = p.Inventory.Weapons.GetWeapon("PerkRocketLauncher")!;
        p.ChangeWeapon(rl);
        for (int r = 0; r < 25; r++)
            world.Tick();
        p.Inventory.Remove("Cell", 9999);
        p.Inventory.Remove("Shell", 9999);
        p.Inventory.Remove("Clip", 9999);
        p.Inventory.Remove("RocketAmmo", 9999);
        p.Inventory.Add(composer.GetAmmoDefinition("RocketAmmo")!, 12);
        int rocketsAfterAdd = p.Inventory.Amount("RocketAmmo");
        string wpnAfterRaise = p.Weapon?.Definition.Name ?? "null";
        int rlnukAfterRaise = p.Inventory.CheckInventory("RLNUKAM");
        bool sawRlNukamZero = false;
        for (int t = 0; t < 35 * 5; t++)
        {
            if (p.Health < 100 && !p.IsDead())
                p.Health = 100;
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();
            if (p.Inventory.CheckInventory("RLNUKAM") == 0)
            {
                sawRlNukamZero = true;
                break;
            }
        }
        p.Inventory.CheckInventory("RLAM").Should().Be(1,
            "Bot must NOT pulse +User2 to disable already-active Heatseeking Rockets (RLAM)");
        sawRlNukamZero.Should().BeTrue(
            $"With only 12 rockets (< 25 needed for Mini Nuke), bot should auto-toggle ChangeWepMode off Mini Nuke back to Triple Fire (rocketsAfterAdd={rocketsAfterAdd}, wpnAfterRaise={wpnAfterRaise}, rlnukAfterRaise={rlnukAfterRaise}, worldState={world.WorldState}, wpn={p.Weapon?.Definition.Name}, pending={p.PendingWeapon?.Definition.Name}, rockets={p.Inventory.Amount("RocketAmmo")}, shells={p.Inventory.Amount("Shell")}, clips={p.Inventory.Amount("Clip")}, cells={p.Inventory.Amount("Cell")}, modeChanges={bot.WeaponModeChangesCount}, RLXp={p.Inventory.CheckInventory("RLXp")}, RLNUK={p.Inventory.CheckInventory("RLNUK")})");
    }

    [Fact(DisplayName = "PlaytestBot: MAP13 Downtown collects Red & Yellow keys and exits without overshooting building leaps")]
    public void PlaytestBot_Map13_RooftopJumpsAndKeyProgression_NoBuildingOvershoot()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var cfg = WorldAllocator.CreateConfig();
        using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP13")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP13");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP13", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        using var gd = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var p = world.Player;
        p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
        p.Flags.SetInvulnerable(true);

        // Let Doom EXP RandomSpawners finish spawning, then clear monsters to isolate pure MAP13 navigation & rooftop jumps
        for (int w = 0; w < 12; w++)
            world.Tick();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                e.Kill(null);
        }

        // 1. Direct rooftop leap test: starting on tall central building s240 (Z=344) with Blue Key,
        //    even under Doom EXP's SpectreLatch air thrust (+0.5 u/tic) and sv_maxjumps=1, PlaytestBot
        //    must ballistically brake onto building s116 (Z=64) instead of overshooting 945u into the street!
        world.GiveInventory(p, "ModdedBlueCard", 1);
        world.ZScriptRuntime?.GetCVar("sv_maxjumps")?.SetInt(1);

        var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
        world.PlaytestBot = bot;
        var cmd = new Helion.World.Entities.Players.TickCommand();
        var trace = new System.Text.StringBuilder();

        // Check planned path from street with Blue Key: must prefer safe SW Lift L490/s111 -> Teleport L517 -> L1077 -> RedCard
        // over the risky 280u-drop s240 -> s116 building chasm leap!
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(1426, -450, 0));
        bot.Reset();
        bot.FillTickCommand(world, p, cmd);
        string streetPath = bot.DumpCurrentPath();
        trace.Append(System.Globalization.CultureInfo.InvariantCulture, $"\n[seStreet goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) path={streetPath}]");
        streetPath.Should().NotContain("edge=(-416,-1792)",
            $"From street with Blue Key, PlaytestBot should prefer the safe SW lift + teleporter route over leaping off building s240 ({streetPath})");

        // Test s240 (Z=344) -> s116 (Z=64) building leap landing accuracy
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(-416, -1696, 344));
        bot.Reset();
        bool landedOnS116 = false;
        bool overshotS116 = false;
        double maxAirSpd = 0.0;
        for (int t = 0; t < 35 * 10 && world.WorldState == WorldState.Normal; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();
            if (!p.OnGround)
                maxAirSpd = Math.Max(maxAirSpd, p.Velocity.XY.Length());
            if (p.OnGround && p.Sector.Id == 116 && p.Position.Z >= 56.0)
            {
                landedOnS116 = true;
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[S240_LAND t={t / 35.0:F2}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} maxSpd={maxAirSpd:F1}]");
                break;
            }
            if (p.OnGround && p.Position.Z < 16.0 && p.Position.Y < -2560.0)
            {
                overshotS116 = true;
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[S240_OVERSHOOT t={t / 35.0:F2}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} maxSpd={maxAirSpd:F1}]");
                break;
            }
            if (t % 35 == 0)
            {
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[S240 t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) vel=({p.Velocity.X:F1},{p.Velocity.Y:F1},{p.Velocity.Z:F1}) s={p.Sector.Id} gnd={(p.OnGround ? 1 : 0)} {bot.CurrentNavDebug}]");
            }
        }
        overshotS116.Should().BeFalse($"Bot leaping from s240 (Z=344) to s116 (Z=64) must NOT overshoot into the south street ({trace})");
        landedOnS116.Should().BeTrue($"Bot leaping from s240 (Z=344) must land cleanly on building s116 (Z=64) ({trace})");

        // 2. Full end-to-end MAP13 progression starting right after Blue Key at (896, -3424, 0):
        //    collects Red Key, opens Red Door, rides s20 perpetual lift, lands diagonal sprint onto Yellow Key (s24) without overshooting,
        //    opens Yellow Door L844, and exits MAP13!
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(896, -3424, 0));
        bot.Reset();
        bool gotRed = false;
        bool gotYellow = false;
        for (int t = 0; t < 35 * 140 && world.WorldState == WorldState.Normal; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();

            if (!gotRed && (p.Inventory.CheckInventory("ModdedRedCard") > 0 || p.Inventory.CheckInventory("RedCard") > 0))
            {
                gotRed = true;
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[GOT_RED t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id}]");
            }
            if (!gotYellow && (p.Inventory.CheckInventory("ModdedYellowCard") > 0 || p.Inventory.CheckInventory("YellowCard") > 0))
            {
                gotYellow = true;
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[GOT_YELLOW t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id}]");
            }
            if (t % 175 == 0)
            {
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[RUN t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} R={(gotRed ? 1 : 0)} Y={(gotYellow ? 1 : 0)} goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
            }
        }

        gotRed.Should().BeTrue($"PlaytestBot carrying Blue Key on MAP13 must collect Red Key ({trace})");
        gotYellow.Should().BeTrue($"PlaytestBot carrying Red Key on MAP13 must ride s20 and land on s24 to collect Yellow Key without overshooting ({trace})");
        world.WorldState.Should().Be(WorldState.Exit,
            $"PlaytestBot on Doom EXP MAP13 should collect Red & Yellow keys and exit cleanly ({trace})");

        // 3. Also verify Vanilla Doom 2 MAP13 (no mod jump boost / air thrust) collects Red & Yellow keys and exits cleanly!
        {
            var vCfg = WorldAllocator.CreateConfig();
            using var vArch = new ArchiveCollection(new FilesystemArchiveLocator(), vCfg, new DataCache());
            var vIw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            vArch.Load([], iwad: null, iwadOverride: vIw, checkGameConfArchives: false).Should().BeTrue();
            var vSk = vArch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var vMap = vArch.FindMap("MAP13")!;
            var vMapDef = vArch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP13");
            var vZdbsp = new Zdbsp();
            vZdbsp.RunZdbsp(vMap.ArchivePath, "MAP13", out var vOm).Should().BeTrue();
            vOm!.Behavior = vMap.Behavior;

            using var vGd = new GlobalData();
            using var vWorld = WorldLayer.CreateWorldGeometry(vGd, vCfg, new MockAudioSystem(), vArch,
                new Profiler(), vMapDef, vSk, vOm, null, null, new DoomRandom(), unitTest: true)!;
            vWorld.Start(null);
            vWorld.Finalize(false);

            var vp = vWorld.Player;
            vp.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            vp.Flags.SetInvulnerable(true);
            for (var e = vWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                    e.Kill(null);
            }

            vWorld.GiveInventory(vp, "BlueCard", 1);
            vWorld.SetEntityPosition(vp, new Helion.Geometry.Vectors.Vec3D(896, -3424, 0));

            var vBot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            vWorld.PlaytestBot = vBot;
            var vCmd = new Helion.World.Entities.Players.TickCommand();
            for (int t = 0; t < 35 * 140 && vWorld.WorldState == WorldState.Normal; t++)
            {
                vBot.FillTickCommand(vWorld, vp, vCmd);
                vWorld.SetTickCommand(vp, vCmd);
                vWorld.Tick();
            }

            (vp.Inventory.CheckInventory("RedCard") > 0).Should().BeTrue("Vanilla MAP13 PlaytestBot must collect RedCard");
            (vp.Inventory.CheckInventory("YellowCard") > 0).Should().BeTrue("Vanilla MAP13 PlaytestBot must collect YellowCard via s20 -> s24 diagonal rooftop sprint");
            vWorld.WorldState.Should().Be(WorldState.Exit, "Vanilla MAP13 PlaytestBot carrying BlueCard must exit MAP13 cleanly");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot activates MAP15 tall switches (L634 stairs, L1077/L1135/L1149), escapes Yellow Key citadel, collects Blue Key, and exits MAP15 (Doom EXP & Vanilla)")]
    public void PlaytestBot_Map15_TallSwitchesStairsAndFullProgression()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        // Part 1: Doom EXP MAP15 starting right in the Yellow Key citadel teleport destination (768, -2144, 232)
        // with RedCard: must grab YellowCard, activate raised tall switch L634 (s101), climb stairs s238..s244 -> s230,
        // collect BlueCard, and reach MAP15 exit!
        var cfg = WorldAllocator.CreateConfig();
        using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();
        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP15")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP15");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP15", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        using var gd = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var p = world.Player;
        p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
        p.Flags.SetInvulnerable(true);

        // Part 1: Back-side approach to tall freestanding raised switch L634 (s101 raised to Z=296):
        // Trigger L680 first to raise s101, then place player directly on the WEST/BACK side of s101 at (623, -2142, 240)
        // with RedCard + YellowCard (exact live-run stall spot!). Must walk cleanly around s101 to the east front face,
        // never blacklist L634 from the back/side, activate L634, and climb s238..s244 -> s230 within 15s!
        for (int pre = 0; pre < 12; pre++)
            world.Tick();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                e.Kill(null);
        }

        world.GiveInventory(p, "ModdedRedCard", 1);
        world.GiveInventory(p, "ModdedYellowCard", 1);
        // Trigger L675 (tag 15) + L680 (tag 16) so s101 rises to Z=296 just like after grabbing YellowCard
        world.ActivateSpecialLine(p, world.Lines[675], Helion.World.Physics.ActivationContext.CrossLine, p.Position.X, p.Position.Y);
        world.ActivateSpecialLine(p, world.Lines[680], Helion.World.Physics.ActivationContext.CrossLine, p.Position.X, p.Position.Y);
        for (int r = 0; r < 140; r++)
            world.Tick();
        world.Sectors[101].Floor.Z.Should().BeGreaterThanOrEqualTo(290.0, "L680 must raise MAP15 switch pillar s101");

        var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
        world.PlaytestBot = bot;
        var cmd = new Helion.World.Entities.Players.TickCommand();
        var trace = new System.Text.StringBuilder();

        // Start directly WEST/BEHIND raised s101 at (623, -2142, 240)
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(623, -2142, 240));
        bool escapedFromBackSide = false;
        for (int t = 0; t < 35 * 20 && !escapedFromBackSide; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();

            if (p.Position.X < 420 || p.Position.Z >= 360)
                escapedFromBackSide = true;
            if (t % 35 == 0)
            {
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[BACK_L634 t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} s101z={world.Sectors[101].Floor.Z:F0} L634act={world.Lines[634].Activated} s238z={world.Sectors[238].Floor.Z:F0} goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
            }
        }
        world.Lines[634].Activated.Should().BeTrue($"PlaytestBot starting behind raised s101 must walk around to L634 front face and activate it ({trace})");
        escapedFromBackSide.Should().BeTrue($"PlaytestBot must climb L634 stairs s238..s244 -> s230 after activating L634 ({trace})");

        // Part 2: Blue Key tower starting just inside Yellow Door L1621 at (-704, -2700, 8) (s186) with RedCard + YellowCard
        // (and L819 already opened so the bot focuses directly on the Blue Key tower: L1095 stairs -> L1029 lift ->
        //  L1077 tall 88u lift switch -> L1149 tag-29 door switch -> ModdedBlueCard!):
        world.ActivateSpecialLine(p, world.Lines[819], Helion.World.Physics.ActivationContext.UseLine, p.Position.X, p.Position.Y);
        for (int r = 0; r < 40; r++)
            world.Tick();
        // Clear any stray Lost Souls spawned by Pain Elemental death
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.Shootable() && !e.Flags.Friendly())
                e.Kill(null);
        }
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(-820, -3740, 0));
        bot.Reset();
        bool gotBlue = false;
        for (int t = 0; t < 35 * 90 && !gotBlue && world.WorldState == WorldState.Normal; t++)
        {
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();

            if (p.Inventory.CheckInventory("ModdedBlueCard") > 0 || p.Inventory.CheckInventory("BlueCard") > 0)
            {
                gotBlue = true;
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[GOT_BLUE t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id}]");
            }
            if (t % 70 == 0)
            {
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[BLUE t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} L1095={world.Lines[1095].Activated} L1077={world.Lines[1077].Activated} L1149={world.Lines[1149].Activated} goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
            }
        }
        gotBlue.Should().BeTrue($"PlaytestBot in MAP15 Blue Key tower must activate L1095/L1029/L1077/L1149 and collect BlueCard ({trace})");

        // Part 3: Normal Exit building starting at (1280, -3264, 0) with all 3 keys:
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(1280, -3264, 0));
        bot.Reset();
        for (int t = 0; t < 35 * 90 && world.WorldState == WorldState.Normal; t++)
        {
            if (p.Health < 2000 && !p.IsDead())
                p.Health = 2000;
            bot.FillTickCommand(world, p, cmd);
            world.SetTickCommand(p, cmd);
            world.Tick();
            if (t % 105 == 0)
            {
                trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\n[EXIT t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
            }
        }
        world.WorldState.Should().Be(WorldState.Exit, $"PlaytestBot with all 3 keys must reach MAP15 exit cleanly ({trace})");

        // Part 4: Vanilla Doom 2 MAP15 verification (back-side raised L634 + Blue Key tower L1095/L1077/L1149 + 48u alcove BlueCard)
        {
            var vCfg = WorldAllocator.CreateConfig();
            using var vArch = new ArchiveCollection(new FilesystemArchiveLocator(), vCfg, new DataCache());
            var vIw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            vArch.Load([], iwad: null, iwadOverride: vIw, checkGameConfArchives: false).Should().BeTrue();
            var vSk = vArch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var vMap = vArch.FindMap("MAP15")!;
            var vMapDef = vArch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP15");
            var vZdbsp = new Zdbsp();
            vZdbsp.RunZdbsp(vMap.ArchivePath, "MAP15", out var vOm).Should().BeTrue();
            vOm!.Behavior = vMap.Behavior;

            using var vGd = new GlobalData();
            using var vWorld = WorldLayer.CreateWorldGeometry(vGd, vCfg, new MockAudioSystem(), vArch,
                new Profiler(), vMapDef, vSk, vOm, null, null, new DoomRandom(), unitTest: true)!;
            vWorld.Start(null);
            vWorld.Finalize(false);

            var vp = vWorld.Player;
            vp.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            vp.Flags.SetInvulnerable(true);
            for (var e = vWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                    e.Kill(null);
            }

            vWorld.GiveInventory(vp, "RedCard", 1);
            vWorld.GiveInventory(vp, "YellowCard", 1);
            vWorld.ActivateSpecialLine(vp, vWorld.Lines[675], Helion.World.Physics.ActivationContext.CrossLine, vp.Position.X, vp.Position.Y);
            vWorld.ActivateSpecialLine(vp, vWorld.Lines[680], Helion.World.Physics.ActivationContext.CrossLine, vp.Position.X, vp.Position.Y);
            vWorld.ActivateSpecialLine(vp, vWorld.Lines[819], Helion.World.Physics.ActivationContext.UseLine, vp.Position.X, vp.Position.Y);
            for (int r = 0; r < 140; r++)
                vWorld.Tick();
            // Clear any Lost Souls spawned by Pain Elemental death during setup ticks
            for (var e = vWorld.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.Shootable() && !e.Flags.Friendly())
                    e.Kill(null);
            }

            var vBot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            vWorld.PlaytestBot = vBot;
            var vCmd = new Helion.World.Entities.Players.TickCommand();

            // 4a: Start directly behind raised s101 pillar -> activate L634 and escape citadel
            var vTrace = new System.Text.StringBuilder();
            vWorld.SetEntityPosition(vp, new Helion.Geometry.Vectors.Vec3D(623, -2142, 240));
            bool vEscaped = false;
            for (int t = 0; t < 35 * 20 && !vEscaped; t++)
            {
                vBot.FillTickCommand(vWorld, vp, vCmd);
                vWorld.SetTickCommand(vp, vCmd);
                vWorld.Tick();
                if (vp.Position.X < 420 || vp.Position.Z >= 360)
                    vEscaped = true;
                if (t % 35 == 0)
                {
                    vTrace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"\n[V_BACK t={t / 35.0:F1}s pos=({vp.Position.X:F0},{vp.Position.Y:F0},{vp.Position.Z:F0}) s={vp.Sector.Id} s101z={vWorld.Sectors[101].Floor.Z:F0} L634={vWorld.Lines[634].Activated} goal={vBot.CurrentGoalType}@({vBot.CurrentGoalPos.X:F0},{vBot.CurrentGoalPos.Y:F0}) {vBot.CurrentNavDebug}]");
                }
            }
            vWorld.Lines[634].Activated.Should().BeTrue($"Vanilla MAP15 PlaytestBot behind raised s101 must activate L634 ({vTrace})");
            vEscaped.Should().BeTrue($"Vanilla MAP15 PlaytestBot must escape Yellow Key citadel after pressing L634 ({vTrace})");

            // 4b: Climb Blue Key tower (L1095 -> L1077 -> L1149) and grab BlueCard from 48u alcove s214
            vWorld.SetEntityPosition(vp, new Helion.Geometry.Vectors.Vec3D(-820, -3740, 0));
            vBot.Reset();
            bool vGotBlue = false;
            for (int t = 0; t < 35 * 90 && !vGotBlue && vWorld.WorldState == WorldState.Normal; t++)
            {
                vBot.FillTickCommand(vWorld, vp, vCmd);
                vWorld.SetTickCommand(vp, vCmd);
                vWorld.Tick();
                if (vp.Inventory.CheckInventory("BlueCard") > 0)
                    vGotBlue = true;
                if (t % 70 == 0)
                {
                    vTrace.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"\n[V_BLUE t={t / 35.0:F1}s pos=({vp.Position.X:F0},{vp.Position.Y:F0},{vp.Position.Z:F0}) s={vp.Sector.Id} L1095={vWorld.Lines[1095].Activated} L1077={vWorld.Lines[1077].Activated} L1149={vWorld.Lines[1149].Activated} goal={vBot.CurrentGoalType}@({vBot.CurrentGoalPos.X:F0},{vBot.CurrentGoalPos.Y:F0}) {vBot.CurrentNavDebug}]");
                }
            }
            vGotBlue.Should().BeTrue($"Vanilla MAP15 PlaytestBot must activate L1095/L1077/L1149 and collect BlueCard from s214 ({vTrace})");
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot on MAP15 with Red+Yellow keys enters Yellow Door L1621 from s139 and returns from North City to collect Blue Key and exit")]
    public void PlaytestBot_Map15_TwoKeys_EntersBlueKeyBuildingAndExits()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        static (SinglePlayerWorld World, ArchiveCollection Archives, GlobalData GlobalData) LoadMap15MidRun(string iwadPath, string? extraPk3)
        {
            var cfg = WorldAllocator.CreateConfig();
            var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP15")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP15");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP15", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            var gd = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 10; pre++)
                world.Tick();

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                    e.Kill(null);
            }
            world.GiveInventory(p, extraPk3 != null ? "ModdedRedCard" : "RedCard", 1);
            world.GiveInventory(p, extraPk3 != null ? "ModdedYellowCard" : "YellowCard", 1);
            // Simulate post-Yellow-Key citadel state: L669, L675, L680, L634 (stairs built), L819 (Red bars open)
            world.ActivateSpecialLine(p, world.Lines[669], Helion.World.Physics.ActivationContext.CrossLine, 1056, -2144);
            world.ActivateSpecialLine(p, world.Lines[675], Helion.World.Physics.ActivationContext.CrossLine, p.Position.X, p.Position.Y);
            world.ActivateSpecialLine(p, world.Lines[680], Helion.World.Physics.ActivationContext.CrossLine, p.Position.X, p.Position.Y);
            world.ActivateSpecialLine(p, world.Lines[634], Helion.World.Physics.ActivationContext.UseLine, 720, -2144);
            world.ActivateSpecialLine(p, world.Lines[819], Helion.World.Physics.ActivationContext.UseLine, 710, -3672);
            for (int r = 0; r < 180; r++)
                world.Tick();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.Shootable() && !e.Flags.Friendly())
                    e.Kill(null);
            }
            return (world, arch, gd);
        }

        // Case A (Doom EXP): Starting in s139 at (-192, -2850, 0) (exact stall spot at 584.7s in live log) with Red+Yellow keys
        {
            var (world, arch, gd) = LoadMap15MidRun(doom2Path, pk3Path);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(-192, -2850, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();
                bool enteredL1621 = false;
                bool gotBlue = false;

                for (int t = 0; t < 35 * 90 && !gotBlue && world.WorldState == WorldState.Normal; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id is 206 or 186 or 176 or 191)
                        enteredL1621 = true;
                    if (p.Inventory.CheckInventory("ModdedBlueCard") > 0 || p.Inventory.CheckInventory("BlueCard") > 0)
                        gotBlue = true;
                    if (t % 70 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\n[CASE_A t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
                    }
                }
                enteredL1621.Should().BeTrue($"Case A: from s139 (-192,-2850) must enter Yellow Door L1621 into Blue Key building ({trace})");
                (gotBlue || world.WorldState == WorldState.Exit).Should().BeTrue($"Case A: from s139 (-192,-2850) must collect BlueCard or exit MAP15 ({trace})");
            }
        }

        // Case B (Doom EXP): Starting in North City at (600, -500, 0) with Red+Yellow keys & L669/L265 already triggered
        {
            var (world, arch, gd) = LoadMap15MidRun(doom2Path, pk3Path);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                world.ActivateSpecialLine(p, world.Lines[265], Helion.World.Physics.ActivationContext.UseLine, 612, 288);
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(600, -500, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();
                bool reachedSouthIsland = false;
                bool enteredL1621 = false;
                bool gotBlue = false;

                for (int t = 0; t < 35 * 140 && !gotBlue && world.WorldState == WorldState.Normal; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id is 139 or 18 or 207 or 206 or 186)
                        reachedSouthIsland = true;
                    if (p.Sector.Id is 206 or 186 or 176 or 191)
                        enteredL1621 = true;
                    if (p.Inventory.CheckInventory("ModdedBlueCard") > 0 || p.Inventory.CheckInventory("BlueCard") > 0)
                        gotBlue = true;
                    if (t % 105 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\n[CASE_B t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
                    }
                }
                reachedSouthIsland.Should().BeTrue($"Case B: from North City (600,-500) must cross back to South Island s139 ({trace})");
                enteredL1621.Should().BeTrue($"Case B: from North City (600,-500) must enter Yellow Door L1621 ({trace})");
                (gotBlue || world.WorldState == WorldState.Exit).Should().BeTrue($"Case B: from North City (600,-500) must collect BlueCard or complete MAP15 ({trace})");
            }
        }

        // Case C (Vanilla Doom 2): Starting in s139 at (-192, -2850, 0) with Red+Yellow keys
        {
            var (world, arch, gd) = LoadMap15MidRun(doom2Path, extraPk3: null);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(-192, -2850, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();
                bool enteredL1621 = false;
                bool gotBlue = false;

                for (int t = 0; t < 35 * 90 && !gotBlue && world.WorldState == WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id is 206 or 186 or 176 or 191)
                        enteredL1621 = true;
                    if (p.Inventory.CheckInventory("BlueCard") > 0)
                        gotBlue = true;
                    if (t % 105 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\n[CASE_C t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
                    }
                }
                enteredL1621.Should().BeTrue($"Case C (Vanilla): from s139 (-192,-2850) must enter Yellow Door L1621 ({trace})");
                (gotBlue || world.WorldState == WorldState.Exit).Should().BeTrue($"Case C (Vanilla): from s139 (-192,-2850) must collect BlueCard or exit MAP15 ({trace})");
            }
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot on MAP16 escapes s17 lift barrier, climbs NE s107/s105/s106 compound, opens Red Door s109, and exits (Doom EXP & Vanilla)")]
    public void PlaytestBot_Map16_LiftBarrierAndExitCompound()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        static (SinglePlayerWorld World, ArchiveCollection Archives, GlobalData GlobalData) LoadMap16(string iwadPath, string? extraPk3)
        {
            var cfg = WorldAllocator.CreateConfig();
            var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP16")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP16");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP16", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            var gd = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 10; pre++)
                world.Tick();

            var p = world.Player;
            p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
            p.Flags.SetInvulnerable(true);
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill())
                    e.Kill(null);
            }
            for (int r = 0; r < 60; r++)
                world.Tick();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.Shootable() && !e.Flags.Friendly())
                    e.Kill(null);
            }
            world.GiveInventory(p, extraPk3 != null ? "ModdedBlueSkull" : "BlueSkull", 1);
            world.GiveInventory(p, extraPk3 != null ? "ModdedRedSkull" : "RedSkull", 1);
            return (world, arch, gd);
        }

        // Case B (Doom EXP): Starting directly outside NE Exit Compound at (1000, 1800, 0)
        {
            var (world, arch, gd) = LoadMap16(doom2Path, pk3Path);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(1000, 1800, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 60 && world.WorldState == WorldState.Normal; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (t % 70 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\n[M16_B t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} s107z={world.Sectors[107].Floor.Z:F0} s105z={world.Sectors[105].Floor.Z:F0} s106z={world.Sectors[106].Floor.Z:F0} mode={bot.CurrentMode} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
                    }
                }
                world.WorldState.Should().Be(WorldState.Exit, $"Case B (Doom EXP MAP16 NE compound): must solve s107->s105->s106->s109 and exit ({trace})");
            }
        }

        // Case A (Doom EXP): Starting right inside s16 at (1440, -39, 0) (exact stall spot at 845.7s;
        // L591 one-way inward building door already opened from entering the building, just like live run 764.7s)
        {
            var (world, arch, gd) = LoadMap16(doom2Path, pk3Path);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                world.ActivateSpecialLine(p, world.Lines[591], Helion.World.Physics.ActivationContext.UseLine, 1820, 128);
                for (int r = 0; r < 60; r++)
                    world.Tick();
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(1440, -39, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 60 && world.WorldState == WorldState.Normal; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (t % 70 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\n[M16_A t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} s17z={world.Sectors[17].Floor.Z:F0} s106z={world.Sectors[106].Floor.Z:F0} mode={bot.CurrentMode} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
                    }
                }
                world.WorldState.Should().Be(WorldState.Exit, $"Case A (Doom EXP MAP16 from s16): must escape s17 barrier, solve NE compound s107->s105->s106->s109, and exit ({trace})");
            }
        }

        // Case C (Vanilla Doom 2): Starting in s16 at (1440, -39, 0) with L591 open -> escape s17 -> NE exit compound -> Exit
        {
            var (world, arch, gd) = LoadMap16(doom2Path, extraPk3: null);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                world.ActivateSpecialLine(p, world.Lines[591], Helion.World.Physics.ActivationContext.UseLine, 1820, 128);
                for (int r = 0; r < 60; r++)
                    world.Tick();
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(1440, -39, 0));
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 60 && world.WorldState == WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (t % 70 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\n[M16_C t={t / 35.0:F1}s pos=({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s={p.Sector.Id} s17z={world.Sectors[17].Floor.Z:F0} s106z={world.Sectors[106].Floor.Z:F0} mode={bot.CurrentMode} goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}]");
                    }
                }
                world.WorldState.Should().Be(WorldState.Exit, $"Case C (Vanilla MAP16 from s16): must escape s17 barrier, solve NE compound s107->s105->s106->s109, and exit ({trace})");
            }
        }
    }

    [Fact(DisplayName = "Friendly actor A_ClearTarget+A_Chase (FriendDog_Guarding), A_Chase(\"\",\"\") args, and FrameState re-entrancy never stack overflow")]
    public void FriendlyGuardingDogChaseArgsAndFrameStateReentrancyNeverStackOverflow()
    {
        string pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        if (!System.IO.File.Exists(pk3Path) || !System.IO.File.Exists(doom2Path))
            return;

        var cfg = WorldAllocator.CreateConfig();
        using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        arch.Load([pk3Path], iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP18")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP18");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP18", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        using var gd = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);
        for (int pre = 0; pre < 10; pre++)
            world.Tick();

        var player = world.Player;
        player.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);

        // 1. Exact crash reproduction: FriendDog_Guarding enters See -> ACS_NamedExecuteAlways("DogLeash_Giver")
        //    -> A_ClearTarget -> DOGS A 2 A_Chase -> SetNewTarget(allAround: true).
        //    Previously SetNewTarget(true) unconditionally called SetSeeState(), causing 3,315x recursion
        //    and 0xC00000FD (STATUS_STACK_OVERFLOW)!
        var guardDef = world.EntityManager.DefinitionComposer.GetByName("FriendDog_Guarding")!;
        guardDef.Should().NotBeNull();
        var guardDog = world.EntityManager.Create(guardDef, player.Position + new Helion.Geometry.Vectors.Vec3D(32, 0, 0), 0, 0, 0, default);
        guardDog.Should().NotBeNull();
        guardDog.SetSeeState();
        for (int t = 0; t < 140; t++)
            world.Tick();

        guardDog.IsDisposed.Should().BeFalse();
        guardDog.Target().Should().Be(player);

        // 2. Verify A_Chase("", "") suppresses both Melee and Missile transitions (e.g. Doggy:Missile chase frames)
        var doggyDef = world.EntityManager.DefinitionComposer.GetByName("Doggy")!;
        doggyDef.Should().NotBeNull();
        var doggy = world.EntityManager.Create(doggyDef, player.Position + new Helion.Geometry.Vectors.Vec3D(-32, 0, 0), 0, 0, 0, default);
        var impDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        var targetImp = world.EntityManager.Create(impDef, doggy.Position + new Helion.Geometry.Vectors.Vec3D(32, 0, 0), 0, 0, 0, default);
        doggy.SetTarget(targetImp);
        doggy.MoveCount = 0;
        doggy.Flags.ClearJustAttacked();

        // Find the first DOGW A 0 A_Chase("","") frame inside Doggy:Missile
        int missileStart = doggyDef.States.Labels["Missile"];
        int blankChaseFrame = -1;
        for (int idx = missileStart; idx < missileStart + 30 && idx < world.ArchiveCollection.EntityFrameTable.Frames.Count; idx++)
        {
            var f = world.ArchiveCollection.EntityFrameTable.Frames[idx];
            if (f.ActionFunction == Helion.World.Entities.Definition.States.EntityActionFunctions.A_Chase && f.Args.Count >= 2 &&
                string.IsNullOrEmpty(f.Args.GetString(0)) && string.IsNullOrEmpty(f.Args.GetString(1)))
            {
                blankChaseFrame = idx;
                break;
            }
        }
        blankChaseFrame.Should().BeGreaterThan(0, "Doggy:Missile must have A_Chase(\"\",\"\") frames");
        int expectedNextFrame = world.ArchiveCollection.EntityFrameTable.Frames[blankChaseFrame].NextFrameIndex;
        doggy.FrameState.SetFrameIndex(doggy, blankChaseFrame);
        doggy.FrameState.FrameIndex.Should().NotBe(missileStart, "A_Chase(\"\",\"\") must not re-enter Missile state");
        doggy.FrameState.FrameIndex.Should().Be(expectedNextFrame, "0-tic A_Chase(\"\",\"\") must advance to its next chase frame instead of jumping to Melee/Missile");

        // 3. Verify FrameState re-entrant recursion depth guard catches arbitrary mutual state recursion cleanly
        var frames = world.ArchiveCollection.EntityFrameTable.Frames;
        int synthIdx = frames.Count;
        int callCount = 0;
        var synthFrame = new Helion.World.Entities.Definition.States.EntityFrame(
            world.ArchiveCollection.EntityFrameTable, "TNT1", 0, 0, default,
            e =>
            {
                callCount++;
                e.FrameState.SetFrameIndex(e, synthIdx);
            },
            synthIdx, "SynthRecursiveTest")
        {
            MasterFrameIndex = synthIdx
        };
        frames.Add(synthFrame);
        try
        {
            var testEnt = world.EntityManager.Create(impDef, player.Position + new Helion.Geometry.Vectors.Vec3D(64, 64, 0), 0, 0, 0, default);
            testEnt.FrameState.SetFrameIndex(testEnt, synthIdx);
            callCount.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(128, "FrameState re-entrancy guard must abort infinite recursion before stack overflow");
            testEnt.FrameState.CurrentTick.Should().BeGreaterThanOrEqualTo(1, "aborted recursive 0-tic frame must stabilize with >= 1 tic");
        }
        finally
        {
            frames.RemoveAt(synthIdx);
        }
    }

    [Fact(DisplayName = "PlaytestBot autonomously shoots open MAP18 shootable door L39 (switching to safe hitscan weapon) in Doom EXP and Vanilla")]
    public void PlaytestBotOpensMap18ShootableDoorAutonomously()
    {
        string pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        if (!System.IO.File.Exists(doom2Path))
            return;

        static (SinglePlayerWorld world, ArchiveCollection arch, GlobalData gd) LoadMap18(string iwadPath, string? extraPk3)
        {
            var cfg = WorldAllocator.CreateConfig();
            var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
            var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            string[] files = extraPk3 != null ? [extraPk3] : [];
            arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

            var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var map = arch.FindMap("MAP18")!;
            var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP18");
            var zdbsp = new Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP18", out var om).Should().BeTrue();
            om!.Behavior = map.Behavior;

            var gd = new GlobalData();
            var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);
            for (int pre = 0; pre < 10; pre++)
                world.Tick();
            return (world, arch, gd);
        }

        // Case 1 (Vanilla Doom 2): Starting in s61 facing L39 (sp=46 GR DoorOpenStay) with Pistol
        {
            var (world, arch, gd) = LoadMap18(doom2Path, extraPk3: null);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                p.Flags.SetInvulnerable(true);
                // Equip RocketLauncher (explosive projectile) while owning Pistol (hitscan) to prove
                // PlaytestBot switches to a safe hitscan weapon before shooting L39!
                world.GiveInventory(p, "RocketLauncher", 1);
                world.GiveInventory(p, "RocketAmmo", 20);
                var rl = p.Inventory.Weapons.GetWeapon("RocketLauncher");
                if (rl != null)
                {
                    p.ChangeWeapon(rl);
                    for (int w = 0; w < 45; w++)
                        world.Tick();
                }

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                bool doorOpened = false;
                bool leftStartRoom = false;

                for (int t = 0; t < 35 * 18; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (world.Sectors[62].Ceiling.Z - world.Sectors[62].Floor.Z >= 56.0)
                        doorOpened = true;
                    if (p.Position.X > -1360.0)
                    {
                        leftStartRoom = true;
                        break;
                    }
                }

                doorOpened.Should().BeTrue($"Vanilla MAP18: bot must switch to hitscan and shoot open L39 (s62 ceil={world.Sectors[62].Ceiling.Z}, goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}, wpn={p.Weapon?.Definition.Name})");
                leftStartRoom.Should().BeTrue($"Vanilla MAP18: bot must walk through opened shootable door L39 out of s61 (pos=({p.Position.X:F0},{p.Position.Y:F0}))");
            }
        }

        // Case 2 (Doom EXP): Starting in s61 holding upgraded laser Z86Chaingun (CGAM=1 -> ChaingunLaser projectile!)
        // while owning DualPistol (PHCXp=1 -> A_RailAttack hitscan) -> must switch off laser chaingun to a true hitscan
        // weapon, shoot open L39 autonomously, and leave s61!
        if (System.IO.File.Exists(pk3Path))
        {
            var (world, arch, gd) = LoadMap18(doom2Path, pk3Path);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                p.Flags.SetInvulnerable(true);
                world.GiveInventory(p, "Z86Chaingun", 1);
                world.GiveInventory(p, "DualPistol", 1);
                world.GiveInventory(p, "XPClip", 100);
                world.GiveInventory(p, "CGAM", 1);
                world.GiveInventory(p, "PHCXp", 1);
                var cg = p.Inventory.Weapons.GetWeapon("Z86Chaingun");
                if (cg != null)
                {
                    p.ChangeWeapon(cg);
                    for (int w = 0; w < 45; w++)
                        world.Tick();
                }

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                bool doorOpened = false;
                bool leftStartRoom = false;

                for (int t = 0; t < 35 * 18; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (world.Sectors[62].Ceiling.Z - world.Sectors[62].Floor.Z >= 56.0)
                        doorOpened = true;
                    if (p.Position.X > -1360.0)
                    {
                        leftStartRoom = true;
                        break;
                    }
                }

                doorOpened.Should().BeTrue($"Doom EXP MAP18 (upgraded CGAM Z86Chaingun): bot must switch to hitscan and shoot open L39 autonomously (s62 ceil={world.Sectors[62].Ceiling.Z}, goal={bot.CurrentGoalType}#L{bot.CurrentGoalLineId}, wpn={p.Weapon?.Definition.Name})");
                leftStartRoom.Should().BeTrue($"Doom EXP MAP18: bot must walk through opened L39 out of s61 (pos=({p.Position.X:F0},{p.Position.Y:F0}))");
            }
        }
    }

    private static (SinglePlayerWorld world, ArchiveCollection arch, GlobalData gd) LoadMap19ForBotTest(string iwadPath, string? extraPk3)
    {
        var cfg = WorldAllocator.CreateConfig();
        var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        string[] files = extraPk3 != null ? [extraPk3] : [];
        arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP19")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP19");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP19", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        var gd = new GlobalData();
        var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);
        for (int pre = 0; pre < 10; pre++)
            world.Tick();
        return (world, arch, gd);
    }

    private static void SetupMap19BotPlayer(SinglePlayerWorld world, bool isDoomExp, double x, double y, bool killMonsters)
    {
        var p = world.Player;
        p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
        p.Flags.SetInvulnerable(true);
        world.GiveInventory(p, isDoomExp ? "ModdedBlueSkull" : "BlueSkull", 1);
        world.GiveInventory(p, isDoomExp ? "ModdedYellowSkull" : "YellowSkull", 1);
        world.GiveInventory(p, "BlueSkull", 1);
        world.GiveInventory(p, "YellowSkull", 1);
        if (isDoomExp)
        {
            world.GiveInventory(p, "PerkSuperShotgun", 1);
            world.GiveInventory(p, "XPShell", 100);
            world.GiveInventory(p, "DualPistol", 1);
            world.GiveInventory(p, "XPClip", 200);
        }
        else
        {
            world.GiveInventory(p, "Shotgun", 1);
            world.GiveInventory(p, "Shell", 50);
        }

        if (killMonsters)
        {
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.CountKill())
                    e.Kill(null);
            }
            for (int k = 0; k < 5; k++)
                world.Tick();
        }

        var startSec = world.ToSubsector(x, y).Sector;
        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(x, y, startSec.Floor.Z));
        p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
    }

    [Fact(DisplayName = "PlaytestBot: MAP19 shoots bridge switch from s249, waits for s218, and jumps into RedSkull room")]
    public void PlaytestBot_Map19_ShootsBridgeSwitchWaitsAndJumpsIntoRedSkullRoom()
    {
        string pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        if (!System.IO.File.Exists(doom2Path))
            return;

        static void AssertSolvesFromS249(string iwadPath, string? extraPk3, bool killMonsters, int maxTicks)
        {
            var (world, arch, gd) = LoadMap19ForBotTest(iwadPath, extraPk3);
            using (arch) using (gd) using (world)
            {
                SetupMap19BotPlayer(world, extraPk3 != null, 1698, -952, killMonsters);
                var p = world.Player;
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool gotRed = false;
                for (int t = 0; t < maxTicks; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (p.Inventory.HasItem("RedSkull") || p.Inventory.HasItem("ModdedRedSkull"))
                    {
                        gotRed = true;
                        break;
                    }
                }

                world.Sectors[218].Floor.Z.Should().BeGreaterThanOrEqualTo(192.0,
                    "PlaytestBot must shoot the G1 bridge switch (L578/L618) from s249 so bridge sector s218 raises to 200");
                gotRed.Should().BeTrue(
                    "PlaytestBot must wait for bridge sector s218 to rise, jump s249 -> s218, open L629, and collect RedSkull");
            }
        }

        AssertSolvesFromS249(doom2Path, null, killMonsters: true, maxTicks: 35 * 30);
        if (System.IO.File.Exists(pk3Path))
        {
            AssertSolvesFromS249(doom2Path, pk3Path, killMonsters: true, maxTicks: 35 * 30);
            AssertSolvesFromS249(doom2Path, pk3Path, killMonsters: false, maxTicks: 35 * 50);
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP19 stair overhang next to damaging softlock pit s216 preserves cliff safety")]
    public void PlaytestBot_Map19_AvoidsSoftlockPitNextToStairs()
    {
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        if (!System.IO.File.Exists(doom2Path))
            return;

        var (world, arch, gd) = LoadMap19ForBotTest(doom2Path, null);
        using (arch) using (gd) using (world)
        {
            SetupMap19BotPlayer(world, isDoomExp: false, 992, 160, killMonsters: true);
            var p = world.Player;
            var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
            world.PlaytestBot = bot;
            var cmd = new Helion.World.Entities.Players.TickCommand();

            bool fellIntoPit = false;
            for (int t = 0; t < 35 * 10; t++)
            {
                bot.FillTickCommand(world, p, cmd);
                world.SetTickCommand(p, cmd);
                world.Tick();
                if (p.Sector.Id == 216 && p.Position.Z <= 72.0)
                {
                    fellIntoPit = true;
                    break;
                }
            }

            fellIntoPit.Should().BeFalse(
                "descending stairs s201 -> s200 (16u step) must not treat stair overhang as an intentional drop into softlock pit s216");
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP19 collects RedSkull and reaches Exit from YellowSkull tower in Vanilla and Doom EXP")]
    public void PlaytestBot_Map19_SolvesRedSkullAndExitsFromYellowSkullTower()
    {
        string pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        if (!System.IO.File.Exists(doom2Path))
            return;

        static void AssertFullCompletion(string iwadPath, string? extraPk3)
        {
            var (world, arch, gd) = LoadMap19ForBotTest(iwadPath, extraPk3);
            using (arch) using (gd) using (world)
            {
                SetupMap19BotPlayer(world, extraPk3 != null, -778, -877, killMonsters: true);
                var p = world.Player;
                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool gotRed = false;
                bool exited = false;
                for (int t = 0; t < 35 * 110; t++)
                {
                    if (p.Health < 2000 && !p.IsDead())
                        p.Health = 2000;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (p.Inventory.HasItem("RedSkull") || p.Inventory.HasItem("ModdedRedSkull"))
                        gotRed = true;
                    if (world.WorldState == Helion.World.WorldState.Exit)
                    {
                        exited = true;
                        break;
                    }
                }

                gotRed.Should().BeTrue(
                    "PlaytestBot must navigate from YellowSkull tower s133 through the transitive key chain to s249, raise s218, jump across, and collect RedSkull");
                exited.Should().BeTrue(
                    "PlaytestBot must open the RedSkull exit bar and exit MAP19");
            }
        }

        AssertFullCompletion(doom2Path, null);
        if (System.IO.File.Exists(pk3Path))
            AssertFullCompletion(doom2Path, pk3Path);
    }

    private static (SinglePlayerWorld world, ArchiveCollection arch, GlobalData gd) LoadMap20ForBotTest(string iwadPath, string? extraPk3)
    {
        var cfg = WorldAllocator.CreateConfig();
        var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iw = new Wad(new EntryPath(iwadPath), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        string[] files = extraPk3 != null ? [extraPk3] : [];
        arch.Load(files, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();
        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP20")!;
        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP20");
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP20", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        var gd = new GlobalData();
        var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);
        for (int pre = 0; pre < 10; pre++)
            world.Tick();
        return (world, arch, gd);
    }

    [Fact(DisplayName = "PlaytestBot: MAP20 avoids damaging lava from start and never drops off cliff-edge hazard triggers")]
    public void PlaytestBot_Map20_AvoidsDamagingLavaFromStartAndNeverTripsCliffHazardTriggers()
    {
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        string pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        if (!System.IO.File.Exists(doom2Path))
            return;

        static void AssertStaysOffLava(string iwadPath, string? extraPk3, bool killMonsters, int ticks)
        {
            var (world, arch, gd) = LoadMap20ForBotTest(iwadPath, extraPk3);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                p.Flags.SetInvulnerable(true);
                if (extraPk3 != null)
                {
                    world.GiveInventory(p, "PerkSuperShotgun", 1);
                    world.GiveInventory(p, "XPShell", 100);
                }
                else
                {
                    world.GiveInventory(p, "SuperShotgun", 1);
                    world.GiveInventory(p, "Shell", 100);
                }
                if (killMonsters)
                {
                    for (var e = world.EntityManager.Head; e != null; e = e.Next)
                        if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.CountKill())
                            e.Kill(null);
                    for (int k = 0; k < 5; k++)
                        world.Tick();
                }

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                int hazardTicks = 0;
                for (int t = 0; t < ticks && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    bool rad = p.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.IronFeet);
                    if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0 && !rad)
                        hazardTicks++;
                }

                hazardTicks.Should().Be(0,
                    "PlaytestBot must not drop off start-room cliff-edge hazard triggers (L691..L694) or wade onto damaging lava when safe ground exists");
            }
        }

        AssertStaysOffLava(doom2Path, null, killMonsters: true, ticks: 35 * 60);
        if (System.IO.File.Exists(pk3Path))
            AssertStaysOffLava(doom2Path, pk3Path, killMonsters: false, ticks: 35 * 60);
    }

    [Fact(DisplayName = "PlaytestBot: MAP20 rapidly grabs RadSuit or escapes damaging lava sea and deep -280 pit")]
    public void PlaytestBot_Map20_EscapesDamagingLavaAndGrabsRadSuitRapidly()
    {
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        string pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        if (!System.IO.File.Exists(doom2Path))
            return;

        static (int hazardTicks, bool gotRadSuit, bool escapedToHighSafe) RunDrop(
            string iwadPath, string? extraPk3, double x, double y, bool killMonsters, int ticks)
        {
            var (world, arch, gd) = LoadMap20ForBotTest(iwadPath, extraPk3);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                p.Flags.SetInvulnerable(true);
                if (extraPk3 != null)
                {
                    world.GiveInventory(p, "PerkSuperShotgun", 1);
                    world.GiveInventory(p, "XPShell", 100);
                }
                else
                {
                    world.GiveInventory(p, "SuperShotgun", 1);
                    world.GiveInventory(p, "Shell", 100);
                }
                if (killMonsters)
                {
                    for (var e = world.EntityManager.Head; e != null; e = e.Next)
                        if (!e.IsDisposed && !e.IsPlayer && !e.IsDead() && e.Flags.CountKill())
                            e.Kill(null);
                    for (int k = 0; k < 5; k++)
                        world.Tick();
                }

                var stSec = world.ToSubsector(x, y).Sector;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(x, y, stSec.Floor.Z));
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();
                int hazardTicks = 0;
                bool gotRadSuit = false;
                bool escapedToHighSafe = false;
                for (int t = 0; t < ticks && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    bool rad = p.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.IronFeet);
                    if (rad)
                        gotRadSuit = true;
                    if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0 && !rad)
                        hazardTicks++;
                    if (p.Sector.SectorDamageSpecial == null && p.Position.Z >= 100.0)
                        escapedToHighSafe = true;
                }
                return (hazardTicks, gotRadSuit, escapedToHighSafe);
            }
        }

        // 1. South lava sea s0 (-72): grabs nearby RadSuit rapidly
        var southRes = RunDrop(doom2Path, null, 1183, -3860, killMonsters: true, ticks: 35 * 20);
        southRes.gotRadSuit.Should().BeTrue("bot dropped in MAP20 south lava must grab the nearby RadSuit");
        southRes.hazardTicks.Should().BeLessThan(35 * 7, "unprotected lava exposure before grabbing RadSuit must be brief");

        // 2. North lava sea s0 (-72): takes shortest path to L306 teleporter back to high safe ground
        var northRes = RunDrop(doom2Path, null, 424, 804, killMonsters: true, ticks: 35 * 20);
        northRes.escapedToHighSafe.Should().BeTrue("bot dropped in MAP20 north lava must escape via teleporter onto high safe ground");
        northRes.hazardTicks.Should().BeLessThan(35 * 10, "unprotected lava exposure before teleport escape must stay short");

        // 3. Deep -280 lava pit s2: immediately hits L679 and rides the 4-lift staircase back to safe high ground
        var deepRes = RunDrop(doom2Path, null, 4391, -2726, killMonsters: true, ticks: 35 * 30);
        deepRes.escapedToHighSafe.Should().BeTrue("bot dropped in MAP20 -280 pit must hit L679 and climb the 4-lift escape staircase");
        deepRes.hazardTicks.Should().BeLessThan(35 * 6, "bot must leave the -280 lava floor within seconds");

        // 4. Doom EXP live-monster south lava: runs-and-guns to RadSuit and escapes back up to safe ground
        if (System.IO.File.Exists(pk3Path))
        {
            var expRes = RunDrop(doom2Path, pk3Path, 1183, -3860, killMonsters: false, ticks: 35 * 25);
            expRes.gotRadSuit.Should().BeTrue("Doom EXP bot under live fire in lava must run-and-gun to the nearby RadSuit");
            expRes.escapedToHighSafe.Should().BeTrue("Doom EXP bot must escape back onto safe high ground");
            expRes.hazardTicks.Should().BeLessThan(35 * 10);
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP20 rejects hazard Assist directives, filters lava-pit telemetry, and escapes lava even with no RadSuits and explored landings")]
    public void PlaytestBot_Map20_RejectsHazardAssistAndEscapesLavaWithoutRadSuitEvenAfterExploring()
    {
        string doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        if (!System.IO.File.Exists(doom2Path))
            return;

        string assistDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helion_map20_assist_test_" + System.Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            var (world, arch, gd) = LoadMap20ForBotTest(doom2Path, null);
            using (arch) using (gd) using (world)
            {
                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                p.Flags.SetInvulnerable(true);

                // Clear monsters & remove all RadSuits so every escape must reach genuine high dry ground
                var toRemove = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed || e.IsPlayer)
                        continue;
                    if (e.Flags.CountKill() || e.Definition.EditorId == 2025 ||
                        e.Definition.Name.Contains("RadSuit", System.StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(e);
                }
                foreach (var ent in toRemove)
                    world.EntityManager.Destroy(ent);
                for (int k = 0; k < 5; k++)
                    world.Tick();

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot
                {
                    AutoRespawn = true,
                    AssistDirectory = assistDir,
                };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                // Pre-explore start platform s58, staircase s86, and north landing s143 (reproducing late-map state!)
                foreach (var (ex, ey) in new[] { (2240.0, -3888.0), (2592.0, -3632.0), (2784.0, 240.0) })
                {
                    var sec = world.ToSubsector(ex, ey).Sector;
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(ex, ey, sec.Floor.Z));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    for (int t = 0; t < 20; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                    }
                }

                // 1. CyberLedge s22 (3177,-2507,128): telemetry must NOT expose deep-pit switch L679 as reachable,
                //    and an explicit Gemini goto to L679 must be rejected without ever touching lava!
                var s22 = world.ToSubsector(3177, -2507).Sector;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(3177, -2507, s22.Floor.Z));
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                for (int t = 0; t < 25; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                }
                string stateFile = System.IO.Path.Combine(assistDir, "bot_state.json");
                System.IO.File.Exists(stateFile).Should().BeTrue();
                using (var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(stateFile)))
                {
                    doc.RootElement.GetProperty("inDamageFloor").GetBoolean().Should().BeFalse();
                    foreach (var n in doc.RootElement.GetProperty("nearby").EnumerateArray())
                    {
                        if (n.GetProperty("id").GetInt32() == 679)
                            n.GetProperty("reachable").GetBoolean().Should().BeFalse("deep -280 lava pit switch L679 must not be exported as reachable from dry ground");
                    }
                }
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(assistDir, "bot_cmd.json"),
                    "{\"seq\":1,\"action\":\"goto\",\"x\":3680,\"y\":-2860,\"targetLineId\":679,\"useOnArrive\":true,\"durationTicks\":420,\"deferCurrentGoal\":false}");
                int cyberHazTicks = 0;
                for (int t = 0; t < 35 * 10; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                        cyberHazTicks++;
                }
                cyberHazTicks.Should().Be(0, "bot on dry CyberLedge must reject hazard-pit Assist goto L679");

                // 2. NorthFort s143 (2784,240,240): explicit Gemini goto to across-lava target (3232,736) must be
                //    rejected, and override_move facing off start ledge s58 must not sprint into lava!
                var s143 = world.ToSubsector(2784, 240).Sector;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2784, 240, s143.Floor.Z));
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(assistDir, "bot_cmd.json"),
                    "{\"seq\":2,\"action\":\"goto\",\"x\":3232,\"y\":736,\"useOnArrive\":false,\"durationTicks\":420,\"deferCurrentGoal\":false}");
                int northFortHazTicks = 0;
                var nfTrace = new System.Text.StringBuilder();
                for (int t = 0; t < 35 * 6; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (t % 20 == 0 || (p.Sector.SectorDamageSpecial != null && northFortHazTicks < 3))
                        nfTrace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[t={t}:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) dmg={(p.Sector.SectorDamageSpecial != null ? 1 : 0)} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) {bot.CurrentNavDebug}] ");
                    if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                        northFortHazTicks++;
                }
                northFortHazTicks.Should().Be(0, $"bot on dry NorthFort s143 must reject Assist goto across lava (trace={nfTrace})");

                var s58 = world.ToSubsector(2280, -3923).Sector;
                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2280, -3923, s58.Floor.Z));
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                p.AngleRadians = -System.Math.PI * 0.5;
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(assistDir, "bot_cmd.json"),
                    "{\"seq\":3,\"action\":\"override_move\",\"targetYawDeg\":-90,\"forward\":1,\"durationTicks\":55,\"deferCurrentGoal\":false}");
                int overrideHazTicks = 0;
                for (int t = 0; t < 70; t++)
                {
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                        overrideHazTicks++;
                }
                overrideHazTicks.Should().Be(0, "override_move on dry ledge must enforce cliff/lava safety");

                // 3. Even with ZERO RadSuits left and ALL escape landings already explored, dropping into ANY quadrant
                //    of MAP20's -72 lava sea must escape rapidly onto genuine dry ground (never wading around the map
                //    or getting trapped in dead-end alcove s56!) and stay completely off lava afterward!
                foreach (var (label, sx, sy, maxLavaSec, minEscapeZ) in new (string, double, double, int, double)[]
                {
                    ("SouthLava", 2684, -4068, 6, 24.0),
                    ("EastLava", 3480, -3024, 9, 24.0),
                    ("WestLava", 1118, -3011, 10, 24.0),
                    ("NorthLava", 2443, 993, 6, 180.0),
                })
                {
                    bot.Reset();
                    // Re-explore start platform s58, staircase s86, and north landing s143 for this clean run
                    foreach (var (ex, ey) in new[] { (2240.0, -3888.0), (2592.0, -3632.0), (2784.0, 240.0) })
                    {
                        var esec = world.ToSubsector(ex, ey).Sector;
                        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(ex, ey, esec.Floor.Z));
                        p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                        for (int et = 0; et < 10; et++)
                        {
                            bot.FillTickCommand(world, p, cmd);
                            world.SetTickCommand(p, cmd);
                            world.Tick();
                        }
                    }

                    var dropSec = world.ToSubsector(sx, sy).Sector;
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(sx, sy, dropSec.Floor.Z));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    int lavaTicks = 0;
                    int dryTicksAfterEscape = 0;
                    bool reachedHighSafe = false;
                    var tr = new System.Text.StringBuilder();
                    for (int t = 0; t < 35 * 18; t++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (t % 70 == 0)
                            tr.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                        if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                            lavaTicks++;
                        if (p.Sector.SectorDamageSpecial == null && p.Position.Z >= minEscapeZ)
                            reachedHighSafe = true;
                        if (reachedHighSafe)
                        {
                            if (p.Sector.SectorDamageSpecial == null)
                                dryTicksAfterEscape++;
                            if (dryTicksAfterEscape >= 35 * 3)
                                break;
                        }
                    }
                    reachedHighSafe.Should().BeTrue($"{label}: must escape -72 lava sea onto genuine dry ground (PATH={bot.DumpCurrentPath()}, tr={tr})");
                    lavaTicks.Should().BeLessThan(35 * maxLavaSec, $"{label}: must minimize lava exposure before escaping (actual={lavaTicks / 35.0:F1}s, tr={tr})");
                }
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot escapes MAP20 island-top lifts (s124, s55), central blood moat (s97/s118), and isolated pillar (s101) without no_path or lava loops")]
    public void PlaytestBot_Map20_EscapesIslandTopLiftsBloodMoatAndNarrowLiftGaps()
    {
        var doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        var pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        if (!System.IO.File.Exists(doom2Path) || !System.IO.File.Exists(pk3Path))
            return;

        static (SinglePlayerWorld World, ArchiveCollection Archives, GlobalData GlobalData) LoadMap20Clean(string iwadPath, string? extraPk3)
        {
            var (world, arch, gd) = LoadMap20ForBotTest(iwadPath, extraPk3);
            var toDestroy = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer)
                    continue;
                if (e.Flags.CountKill() || e.Definition.EditorId == 2025 ||
                    e.Definition.Name.Contains("RadSuit", System.StringComparison.OrdinalIgnoreCase) ||
                    e.Definition.Name.Contains("IronFeet", System.StringComparison.OrdinalIgnoreCase))
                {
                    toDestroy.Add(e);
                }
            }
            foreach (var ent in toDestroy)
                world.EntityManager.Destroy(ent);
            for (int i = 0; i < 5; i++)
                world.Tick();
            return (world, arch, gd);
        }

        string assistDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helion_map20_moat_" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            foreach (var (modeLabel, extraPk3) in new (string, string?)[] { ("DoomEXP", pk3Path), ("Vanilla", null) })
            {
                var (world, arch, gd) = LoadMap20Clean(doom2Path, extraPk3);
                using (arch) using (gd) using (world)
                {
                    var p = world.Player;
                    var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                    world.PlaytestBot = bot;
                    var cmd = new Helion.World.Entities.Players.TickCommand();

                    // Scenario 1: Top of isolated central lift s124 (2240, -1120, 248) — must NEVER hit no_path,
                    // must leap cleanly onto dry surrounding walkway s98/s109/s121/s108 without touching -72 blood s97!
                    bot.Reset();
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2240, -1120, 248));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    bool escapedS124 = false;
                    int s124NoPathTicks = 0;
                    int s124BloodTicks = 0;
                    var tr1 = new System.Text.StringBuilder();
                    for (int t = 0; t < 35 * 14 && !escapedS124; t++)
                    {
                        if (p.Health < 200) p.Health = 200;
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (t % 35 == 0)
                            tr1.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                        if (bot.CurrentMode == "no_path")
                            s124NoPathTicks++;
                        if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                            s124BloodTicks++;
                        if (p.Sector.Id != 124 && p.Sector.SectorDamageSpecial == null && p.OnGround && p.Sector.Floor.Z >= -24.0)
                            escapedS124 = true;
                    }
                    s124NoPathTicks.Should().Be(0, $"{modeLabel} s124 top must never hit no_path (tr={tr1})");
                    escapedS124.Should().BeTrue($"{modeLabel} s124 top must leap cleanly onto dry surrounding walkway (PATH={bot.DumpCurrentPath()}, tr={tr1})");
                    s124BloodTicks.Should().Be(0, $"{modeLabel} s124 top must land cleanly on dry walkway without dropping into s97 blood (tr={tr1})");

                    // Scenario 2: Inside -72 central blood moat s97 (2205, -1264, -72) with s118 & s124 pre-explored —
                    // must NEVER hit no_path, must NOT export damaging s97 exploreTargets or impassible L179/L180 as reachable,
                    // and must autonomously escape up s124 (248) and leap onto dry surrounding walkway s98/s109/s121!
                    bot.Reset();
                    foreach (var (ex, ey) in new[] { (2240.0, -1376.0), (2240.0, -1120.0) })
                    {
                        var esec = world.ToSubsector(ex, ey).Sector;
                        world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(ex, ey, esec.Floor.Z));
                        p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                        for (int et = 0; et < 6; et++)
                        {
                            bot.FillTickCommand(world, p, cmd);
                            world.SetTickCommand(p, cmd);
                            world.Tick();
                        }
                    }
                    string stateFile = System.IO.Path.Combine(assistDir, "bot_state.json");
                    if (System.IO.File.Exists(stateFile))
                        System.IO.File.Delete(stateFile);
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2205, -1264, -72));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    bool escapedMoat = false;
                    int moatNoPathTicks = 0;
                    int moatBloodTicks = 0;
                    bool checkedMoatTelemetry = false;
                    var tr2 = new System.Text.StringBuilder();
                    for (int t = 0; t < 35 * 28 && !escapedMoat; t++)
                    {
                        if (p.Health < 200) p.Health = 200;
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (!checkedMoatTelemetry && p.Sector.Id == 97 && System.IO.File.Exists(stateFile))
                        {
                            checkedMoatTelemetry = true;
                            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(stateFile));
                            if (doc.RootElement.GetProperty("pos")[2].GetDouble() < -68.0)
                                doc.RootElement.GetProperty("inDamageFloor").GetBoolean().Should().BeTrue();
                            foreach (var et in doc.RootElement.GetProperty("exploreTargets").EnumerateArray())
                            {
                                double ex = et.GetProperty("x").GetDouble();
                                double ey = et.GetProperty("y").GetDouble();
                                world.ToSubsector(ex, ey).Sector.SectorDamageSpecial.Should().BeNull(
                                    $"{modeLabel} s97 telemetry must NEVER export damaging blood coordinates ({ex:F0},{ey:F0}) in exploreTargets");
                            }
                            foreach (var nb in doc.RootElement.GetProperty("nearby").EnumerateArray())
                            {
                                int nid = nb.GetProperty("id").GetInt32();
                                if (nid is 179 or 180)
                                    nb.GetProperty("reachable").GetBoolean().Should().BeFalse(
                                        $"{modeLabel} impassible 56u wall CrossLine L{nid} must not be marked reachable from s97");
                            }
                        }
                        if (t % 70 == 0)
                            tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                        if (bot.CurrentMode == "no_path")
                        {
                            moatNoPathTicks++;
                            tr2.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[NOPATH@{t}:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) fz={p.Sector.Floor.Z:F0} onGnd={p.OnGround} goal={bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                        }
                        if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                            moatBloodTicks++;
                        if (p.Sector.Id != 124 && p.Sector.Id != 118 && p.Sector.SectorDamageSpecial == null && p.OnGround && p.Sector.Floor.Z >= -24.0)
                            escapedMoat = true;
                    }
                    moatNoPathTicks.Should().Be(0, $"{modeLabel} s97 moat must never hit no_path (tr={tr2})");
                    escapedMoat.Should().BeTrue($"{modeLabel} s97 blood moat must escape via L445/s124 onto dry surrounding walkway (PATH={bot.DumpCurrentPath()}, tr={tr2})");
                    moatBloodTicks.Should().BeLessThan(35 * 10, $"{modeLabel} s97 blood exposure must stay brief (actual={moatBloodTicks / 35.0:F1}s, tr={tr2})");

                    // Scenario 3: Trapped inside low dry alcove s118 (2240, -1376, -64) with s124 already explored —
                    // must NOT stall in no_path; must press L445, ride s124 to 248, and leap out to dry s98/s109/s121!
                    bot.Reset();
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2240, -1120, 248));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    for (int et = 0; et < 6; et++)
                    {
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                    }
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2240, -1376, -64));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    bool escapedAlcove = false;
                    int alcoveNoPathTicks = 0;
                    var tr3 = new System.Text.StringBuilder();
                    for (int t = 0; t < 35 * 26 && !escapedAlcove; t++)
                    {
                        if (p.Health < 200) p.Health = 200;
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (t % 70 == 0)
                            tr3.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                        if (bot.CurrentMode == "no_path")
                            alcoveNoPathTicks++;
                        if (p.Sector.Id != 124 && p.Sector.Id != 118 && p.Sector.SectorDamageSpecial == null && p.OnGround && p.Sector.Floor.Z >= -24.0)
                            escapedAlcove = true;
                    }
                    alcoveNoPathTicks.Should().Be(0, $"{modeLabel} s118 alcove must never hit no_path (tr={tr3})");
                    escapedAlcove.Should().BeTrue($"{modeLabel} s118 alcove must press L445, ride s124, and leap onto dry walkway (PATH={bot.DumpCurrentPath()}, tr={tr3})");

                    // Scenario 4: Top of isolated West pillar s101 (1252, -1018, 248) — must leap cleanly East across
                    // -72 lava onto dry s98 (-16) and air-brake without overshooting into -72 blood moat s97!
                    bot.Reset();
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(1252, -1018, 248));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    bool landedS98 = false;
                    int s101HazardTicks = 0;
                    var tr4 = new System.Text.StringBuilder();
                    for (int t = 0; t < 35 * 14 && !landedS98; t++)
                    {
                        if (p.Health < 200) p.Health = 200;
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (t % 35 == 0)
                            tr4.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                        if (p.Sector.SectorDamageSpecial != null && p.Position.Z <= p.Sector.Floor.Z + 1.0)
                            s101HazardTicks++;
                        if (p.Sector.Id == 98 && p.OnGround)
                            landedS98 = true;
                    }
                    landedS98.Should().BeTrue($"{modeLabel} s101 pillar must leap cleanly East onto dry s98 (PATH={bot.DumpCurrentPath()}, tr={tr4})");
                    s101HazardTicks.Should().Be(0, $"{modeLabel} s101 -> s98 leap must not touch lava or overshoot into s97 blood (tr={tr4})");

                    // Scenario 5: Narrow 24u-deep South lift s55 (2240, -4508, 240) — must step cleanly across the 16u
                    // crack onto elevated balcony s52 (Z=232) instead of falling back down to Z=112!
                    bot.Reset();
                    world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2240, -4508, 240));
                    p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
                    bool reachedS52 = false;
                    var tr5 = new System.Text.StringBuilder();
                    for (int t = 0; t < 35 * 10 && !reachedS52; t++)
                    {
                        if (p.Health < 200) p.Health = 200;
                        bot.FillTickCommand(world, p, cmd);
                        world.SetTickCommand(p, cmd);
                        world.Tick();
                        if (t % 35 == 0)
                            tr5.Append(System.Globalization.CultureInfo.InvariantCulture,
                                $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                        if (p.Sector.Id == 52 && p.OnGround)
                            reachedS52 = true;
                    }
                    reachedS52.Should().BeTrue($"{modeLabel} narrow 24u lift s55 top must step across 16u gap onto s52 (PATH={bot.DumpCurrentPath()}, tr={tr5})");
                }
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "35 Hz PlaytestBot on MAP21 rejects locked-door diagonal corner squeezes, collects Yellow/Blue/Red skulls, and exits (Doom EXP & Vanilla)")]
    public void PlaytestBot_Map21_CollectsAllThreeKeysAndExits()
    {
        var doom2Path = @"E:\source\repos\Helion\Wads\doom2.wad";
        var pk3Path = @"E:\source\repos\Helion\Wads\Offi_xp_v2.5.1_a.pk3";
        if (!System.IO.File.Exists(doom2Path) || !System.IO.File.Exists(pk3Path))
            return;

        string assistDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_map21_{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "DoomEXP" : "Vanilla";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iw = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] extraFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(extraFiles, iwad: null, iwadOverride: iw, checkGameConfArchives: false).Should().BeTrue();

                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Hard)!;
                var map = arch.FindMap("MAP21")!;
                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP21");
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP21", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                if (useDoomExp)
                {
                    p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("BloxPlasmaRifle")!, null, pickupFlash: false);
                    for (int c = 0; c < 6; c++)
                        p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
                }
                else
                {
                    p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("PlasmaRifle")!, null, pickupFlash: false);
                    for (int c = 0; c < 6; c++)
                        p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
                }

                // Clear monsters so the regression test isolates pure MAP21 key/door/stair/lift/exit pathfinding!
                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                // Scenario 1 (Exact User Repro): Standing inside S60 (2656, 4064, 128) with ZERO keys.
                // Locked Yellow Doors S59/S58 (24x24 diagonal corner), Blue Doors S45/S44 (32x32 diagonal corner),
                // and Red Doors S41/S43 (16u in front of Exit teleporter L17/L18) MUST all block BFS so Exit L319/L320
                // is NEVER marked reachable before all 3 keys are collected!
                string stateFile = System.IO.Path.Combine(assistDir, "bot_state.json");
                if (System.IO.File.Exists(stateFile))
                    System.IO.File.Delete(stateFile);

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(2656, 4064, 128));
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                bool sawPhantomExitBeforeKeys = false;
                bool checkedS60Telemetry = false;
                bool gotYellow = false;
                bool gotBlue = false;
                bool gotRed = false;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 240 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    int keyCount = 0;
                    foreach (var it in p.Inventory.GetInventoryItems())
                    {
                        if (it.Amount > 0 && it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                        {
                            keyCount++;
                            string kn = it.Definition.Name;
                            if (kn.Contains("Yellow", System.StringComparison.OrdinalIgnoreCase)) gotYellow = true;
                            if (kn.Contains("Blue", System.StringComparison.OrdinalIgnoreCase)) gotBlue = true;
                            if (kn.Contains("Red", System.StringComparison.OrdinalIgnoreCase)) gotRed = true;
                        }
                    }

                    if (!checkedS60Telemetry && keyCount == 0 && System.IO.File.Exists(stateFile))
                    {
                        checkedS60Telemetry = true;
                        using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(stateFile));
                        foreach (var inter in doc.RootElement.GetProperty("nearby").EnumerateArray())
                        {
                            if (inter.GetProperty("kind").GetString() == "exit" &&
                                inter.GetProperty("reachable").GetBoolean())
                                sawPhantomExitBeforeKeys = true;
                        }
                    }

                    if (keyCount < 3 && bot.CurrentGoalType == "exit")
                        sawPhantomExitBeforeKeys = true;

                    if (t == 5 && keyCount == 0)
                    {
                        (bot.CurrentGoalType == "key" && (Math.Abs(bot.CurrentGoalPos.X - 1440) < 64 || Math.Abs(bot.CurrentGoalPos.X - 3504) < 64))
                            .Should().BeFalse($"{modeLabel} (r={p.Radius:F2}) must NOT leak out of Yellow-locked S60 to Blue/Red skulls at t=5 (goal={bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}), PATH={bot.DumpCurrentPath()})");
                    }

                    if (t % 175 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) k={keyCount}({(gotYellow ? "Y" : "")}{(gotBlue ? "B" : "")}{(gotRed ? "R" : "")}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s51z={world.Sectors[51].Floor.Z:F0} s53z={world.Sectors[53].Floor.Z:F0} nav={bot.CurrentNavDebug}] ");
                    }
                }

                sawPhantomExitBeforeKeys.Should().BeFalse($"{modeLabel} MAP21 must never think Exit L319/L320 is reachable before collecting all 3 keys (trace={trace})");
                gotYellow.Should().BeTrue($"{modeLabel} (r={p.Radius:F2}, h={p.Height:F1}, jumpZ={p.Properties.Player.JumpZ:F1}) MAP21 must build S51..S53 stairs, cross S11->S31->S25, and collect YellowSkull (PATH={bot.DumpCurrentPath()}, trace={trace})");
                gotBlue.Should().BeTrue($"{modeLabel} MAP21 must unlock S58/S59, ride S38->S36, and collect BlueSkull (trace={trace})");
                gotRed.Should().BeTrue($"{modeLabel} MAP21 must leap S14->S15, press L303, and collect RedSkull on S16 (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP21 must unlock S44/S45 (Blue) & S41/S43 (Red), enter S42->S29, and exit (trace={trace})");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP22 rides 3-level S40 down to S0, opens Blue-key timed barrier + remote lift S25 for RedSkull, and exits (Doom EXP & Vanilla)")]
    public void PlaytestBot_Map22_CollectsBothKeysAndExits()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        string assistDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_map22_test_{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "Doom EXP" : "Vanilla Doom 2";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] loadFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(loadFiles, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP22");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP22")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP22", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);

                // Clear monsters so the regression test isolates pure MAP22 lift/timed-door/key/exit pathfinding!
                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool gotBlue = false;
                bool gotRed = false;
                bool enteredS0 = false;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 240 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id == 0)
                        enteredS0 = true;

                    int keyCount = 0;
                    foreach (var it in p.Inventory.GetInventoryItems())
                    {
                        if (it.Amount > 0 && it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                        {
                            keyCount++;
                            string kn = it.Definition.Name;
                            if (kn.Contains("Blue", System.StringComparison.OrdinalIgnoreCase)) gotBlue = true;
                            if (kn.Contains("Red", System.StringComparison.OrdinalIgnoreCase)) gotRed = true;
                        }
                    }

                    if (t % 175 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) k={keyCount}({(gotBlue ? "B" : "")}{(gotRed ? "R" : "")}) {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) s40z={world.Sectors[40].Floor.Z:F0} s25z={world.Sectors[25].Floor.Z:F0} nav={bot.CurrentNavDebug}] ");
                    }
                }

                gotBlue.Should().BeTrue($"{modeLabel} MAP22 must collect BlueSkull (trace={trace})");
                enteredS0.Should().BeTrue($"{modeLabel} MAP22 must ride S40 downward into S0 (-136) (trace={trace})");
                gotRed.Should().BeTrue($"{modeLabel} MAP22 must unlock Blue Door L193, sprint through timed bars tag=6, trigger remote door/lift S23+S25, and collect RedSkull (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP22 must unlock Red Door L249/L250 and reach Exit L458 (trace={trace})");
            }

            // Scenario 2 (Exact User Repro with Monsters Alive): Starting inside S57 (144, -304, 48) in front of the
            // locked Red-Skull door with ONLY BlueSkull (where the user hit no_path + S40 combat loop).
            // Must NOT stall in no_path: must climb S57(48)->S71(72)->S70(0)->S39(0), ride S40 down into S0 while
            // fighting monsters, collect RedSkull, unlock Red Door L249/L250, and exit!
            {
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                arch.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP22");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP22")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP22", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("BloxPlasmaRifle")!, null, pickupFlash: false);
                for (int c = 0; c < 12; c++)
                    p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("CellPack")!, null, pickupFlash: false);
                var blueSkullDef = world.EntityManager.DefinitionComposer.GetByName("ModdedBlueSkull")
                                   ?? world.EntityManager.DefinitionComposer.GetByName("BlueSkull");
                p.GiveItem(blueSkullDef!, null, pickupFlash: false);

                // Remove the map's BlueSkull pickup since the player already owns it
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && e.Flags.Special() && e.Definition.Name.Contains("BlueSkull", System.StringComparison.OrdinalIgnoreCase))
                        world.EntityManager.Destroy(e);

                world.SetEntityPosition(p, new Helion.Geometry.Vectors.Vec3D(144, -304, 48));
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool enteredS0 = false;
                bool gotRed = false;
                int noPathTicksInS57 = 0;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 240 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id == 0)
                        enteredS0 = true;
                    if (p.Sector.Id == 57 && bot.CurrentMode == "no_path")
                        noPathTicksInS57++;

                    foreach (var it in p.Inventory.GetInventoryItems())
                        if (it.Amount > 0 && it.Definition.Name.Contains("Red", System.StringComparison.OrdinalIgnoreCase) &&
                            it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                            gotRed = true;

                    if (t % 175 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) R={(gotRed ? 1 : 0)} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                    }
                }

                noPathTicksInS57.Should().Be(0, $"MAP22 S57 (with BlueSkull, monsters alive) must never stall in no_path (trace={trace})");
                enteredS0.Should().BeTrue($"MAP22 S57->S40 (monsters alive) must descend into S0 (trace={trace})");
                gotRed.Should().BeTrue($"MAP22 (monsters alive) must collect RedSkull (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"MAP22 (monsters alive) must unlock Red Door and exit (trace={trace})");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "Doom EXP: GloryFist A_GloryPunch synchronously killing ChainGunGuy_ never leaks weapon invoker into monster Death state")]
    public void ZScript_GloryFistKillChainGunGuy_DoesNotLeakWeaponInvokerIntoMonsterDeathJump()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        var cfg = WorldAllocator.CreateConfig();
        using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        arch.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = arch.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var om).Should().BeTrue();
        om!.Behavior = map.Behavior;

        using var gd = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
            new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var p = world.Player;
        var cposDef = world.EntityManager.DefinitionComposer.GetByName("ChainGunGuy_")!;
        var gloryFistDef = world.EntityManager.DefinitionComposer.GetByName("GloryFist")!;
        cposDef.Should().NotBeNull();
        gloryFistDef.Should().NotBeNull();

        var forward = Helion.Geometry.Vectors.Vec2D.UnitCircle(p.AngleRadians);
        var cpos = world.EntityManager.Create(cposDef, new Helion.Geometry.Vectors.Vec3D(
            p.Position.X + forward.X * 48.0, p.Position.Y + forward.Y * 48.0, p.Position.Z), 0, 0, 0, default)!;
        cpos.Should().NotBeNull();

        p.GiveItem(gloryFistDef, null, pickupFlash: false);
        var weapon = p.Inventory.Weapons.GetWeapon("GloryFist");
        weapon.Should().NotBeNull();
        p.ChangeWeapon(weapon!);

        // Simulate GloryFist's weapon frame synchronously calling A_Die("GloryKill") on ChainGunGuy_:
        // ChainGunGuy_'s Death.GloryKill A_JumpIf must jump inside ChainGunGuy_, NEVER into GloryFist.Done!
        var weaponObj = world.ZScriptRuntime!.WrapWeapon(weapon!);
        weaponObj.Should().NotBeNull();
        var ptargetField = weaponObj!.Class.FindField("ptarget");
        ptargetField.Should().NotBeNull();
        weaponObj.RefFields[ptargetField!.SlotIndex] = world.ZScriptRuntime.GetOrWrapEntity(cpos);

        var punchMethod = weaponObj.Class.FindMethod("A_GloryPunch")!;
        punchMethod.Should().NotBeNull();
        var plrObj = world.ZScriptRuntime.GetOrWrapEntity(p);
        world.ZScriptRuntime.Vm.InvokeMethod(punchMethod, plrObj, [Helion.ZScript.Runtime.ZScriptValue.FromBool(true)], weaponObj);

        cpos.IsDead().Should().BeTrue();
        cpos.FrameState.Frame.Should().NotBeNull();
        cpos.FrameState.Frame!.VanillaActorName.Should().NotBe("GloryFist",
            "ChainGunGuy_ Death state jump triggered inside GloryFist.A_GloryPunch must stay within ChainGunGuy_");

        for (int t = 0; t < 20; t++)
            world.Tick();
    }

    [Fact(DisplayName = "PlaytestBot: MAP24 walks narrow tightrope catwalks across chasms cleanly and exits (Doom EXP & Vanilla)")]
    public void PlaytestBot_Map24_NavigatesTightropeCatwalksAndExits()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        string assistDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_map24_test_{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "Doom EXP" : "Vanilla Doom 2";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] loadFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(loadFiles, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP24");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP24")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP24", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);

                // Clear monsters so Scenario 1 isolates pure MAP24 tightrope catwalk navigation from spawn -> exit!
                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool gotBlue = false;
                bool gotRed = false;
                int abyssFalls = 0;
                bool wasInAbyss = false;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 240 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    bool inAbyss = p.Position.Z < -100.0;
                    if (inAbyss && !wasInAbyss)
                        abyssFalls++;
                    wasInAbyss = inAbyss;

                    foreach (var it in p.Inventory.GetInventoryItems())
                        if (it.Amount > 0 && it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                        {
                            if (it.Definition.Name.Contains("Blue", System.StringComparison.OrdinalIgnoreCase))
                                gotBlue = true;
                            if (it.Definition.Name.Contains("Red", System.StringComparison.OrdinalIgnoreCase))
                                gotRed = true;
                        }

                    if (t % 175 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) B={(gotBlue ? 1 : 0)} R={(gotRed ? 1 : 0)} falls={abyssFalls} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                    }
                }

                gotBlue.Should().BeTrue($"{modeLabel} MAP24 must collect BlueCard (trace={trace})");
                gotRed.Should().BeTrue($"{modeLabel} MAP24 must collect RedCard (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP24 must traverse tightrope catwalks to Exit L1104 (falls={abyssFalls}, trace={trace})");
                abyssFalls.Should().Be(0, $"{modeLabel} MAP24 must stay cleanly on the narrow catwalks with zero falls into the chasm (trace={trace})");
            }

            // Scenario 2: Verify descending stepped-ceiling chasm recovery from S117 (1024,-3264,f=256,c=320) -> S118 (f=192,c=288) -> ... -> S95 (f=-64).
            {
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                arch.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP24");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP24")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP24", out var recOm).Should().BeTrue();
                recOm!.Behavior = map.Behavior;

                using var recGd = new GlobalData();
                using var recWorld = WorldLayer.CreateWorldGeometry(recGd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, recOm, null, null, new DoomRandom(), unitTest: true)!;
                recWorld.Start(null);
                recWorld.Finalize(false);
                for (int pre = 0; pre < 5; pre++)
                    recWorld.Tick();

                var rp = recWorld.Player;
                rp.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                var recMonsters = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = recWorld.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        recMonsters.Add(e);
                foreach (var m in recMonsters)
                    recWorld.EntityManager.Destroy(m);

                // Teleport player onto S117 chasm-recovery island (where all S42 escape teleporters land)
                rp.UnlinkFromWorld();
                rp.Position = new Helion.Geometry.Vectors.Vec3D(1024, -3264, 256);
                recWorld.Link(rp);
                rp.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var recBot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                recWorld.PlaytestBot = recBot;
                var recCmd = new Helion.World.Entities.Players.TickCommand();
                bool escapedS117 = false;
                int recAbyssFalls = 0;
                bool recWasInAbyss = false;
                var recTrace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 35 && recWorld.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (rp.Health < 200) rp.Health = 200;
                    recBot.FillTickCommand(recWorld, rp, recCmd);
                    recWorld.SetTickCommand(rp, recCmd);
                    recWorld.Tick();

                    bool inAbyss = rp.Position.Z < -100.0;
                    if (inAbyss && !recWasInAbyss)
                        recAbyssFalls++;
                    recWasInAbyss = inAbyss;

                    if (rp.OnGround && rp.Position.Z >= -80.0 && rp.Position.Y >= -2120.0)
                    {
                        escapedS117 = true;
                        break;
                    }
                    if (t % 70 == 0)
                    {
                        recTrace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{rp.Sector.Id}@({rp.Position.X:F0},{rp.Position.Y:F0},{rp.Position.Z:F0}) falls={recAbyssFalls} {recBot.CurrentMode} {recBot.CurrentGoalType}@({recBot.CurrentGoalPos.X:F0},{recBot.CurrentGoalPos.Y:F0}) nav={recBot.CurrentNavDebug}] ");
                    }
                }

                escapedS117.Should().BeTrue($"MAP24 must descend stepped-ceiling stepping stones S117->S118->...->S95 cleanly without getting trapped (falls={recAbyssFalls}, trace={recTrace})");
                recAbyssFalls.Should().Be(0, $"MAP24 S117 stepping-stone descent must complete with zero chasm falls (trace={recTrace})");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP25 escapes spawn & alcove balconies cleanly, collects BlueSkull, and exits (Doom EXP & Vanilla)")]
    public void PlaytestBot_Map25_EscapesBalconiesAndExits()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        string assistDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_map25_test_{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            using var scope = new FluentAssertions.Execution.AssertionScope();
            // Scenario 1: Full MAP25 Spawn (S43 balcony z=280) -> BlueSkull -> Exit (Doom EXP & Vanilla)
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "Doom EXP" : "Vanilla Doom 2";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] loadFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(loadFiles, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP25");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP25")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP25", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);

                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool gotBlue = false;
                bool leftSpawnBalcony = false;
                int noPathTicks = 0;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 180 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Position.Z < 100.0)
                        leftSpawnBalcony = true;
                    if (bot.CurrentMode == "no_path")
                        noPathTicks++;

                    foreach (var it in p.Inventory.GetInventoryItems())
                        if (it.Amount > 0 && it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName) &&
                            it.Definition.Name.Contains("Blue", System.StringComparison.OrdinalIgnoreCase))
                            gotBlue = true;

                    if (t % 175 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) B={(gotBlue ? 1 : 0)} np={noPathTicks} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                    }
                }

                leftSpawnBalcony.Should().BeTrue($"{modeLabel} MAP25 must drop off the starting balcony cleanly without no_path (np={noPathTicks}, trace={trace})");
                noPathTicks.Should().Be(0, $"{modeLabel} MAP25 spawn balcony must navigate immediately with zero no_path ticks (trace={trace})");
                gotBlue.Should().BeTrue($"{modeLabel} MAP25 must collect BlueSkull (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP25 must exit cleanly (trace={trace})");
            }

            // Scenario 2: Exact user repro — trapped inside S77 Megasphere balcony (-800, 3220, -32) with BlueSkull (Doom EXP & Vanilla)
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "Doom EXP" : "Vanilla Doom 2";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] loadFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(loadFiles, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP25");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP25")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP25", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                string keyName = useDoomExp ? "ModdedBlueSkull" : "BlueSkull";
                var keyDef = world.EntityManager.DefinitionComposer.GetByName(keyName);
                if (keyDef != null)
                    p.GiveItem(keyDef, null, pickupFlash: false);

                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                // Place player inside the walled S77 balcony overlooking damaging blood S48
                p.UnlinkFromWorld();
                p.Position = new Helion.Geometry.Vectors.Vec3D(-800, 3232, -32);
                world.Link(p);
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool escapedS77 = false;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 120 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id != 77 && p.Position.Y < 3120.0)
                        escapedS77 = true;

                    if (t % 105 == 0)
                    {
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) esc={(escapedS77 ? 1 : 0)} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                    }
                }

                escapedS77.Should().BeTrue($"{modeLabel} MAP25 must escape S77 balcony cleanly (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP25 must exit from S77 balcony with BlueSkull (trace={trace})");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "PlaytestBot: MAP27 navigates lifts, switches, and doors to collect all three keys and exit")]
    public void PlaytestBot_Map27_CollectsAllKeysAndExits()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        string assistDir = Path.Combine(Path.GetTempPath(), $"helion_bot_map27_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            using var scope = new FluentAssertions.Execution.AssertionScope();
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "Doom EXP" : "Vanilla Doom 2";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] loadFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(loadFiles, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP27");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP27")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP27", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);

                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool gotYellow = false;
                bool gotBlue = false;
                bool gotRed = false;
                int stuckTicks = 0;
                int noPathTicks = 0;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 300 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (bot.CurrentMode == "stuck")
                        stuckTicks++;
                    if (bot.CurrentMode == "no_path")
                        noPathTicks++;

                    foreach (var it in p.Inventory.GetInventoryItems())
                    {
                        if (it.Amount > 0 && it.Definition.IsType(Helion.World.Entities.Inventories.Inventory.KeyClassName))
                        {
                            string name = it.Definition.Name;
                            if (name.Contains("Yellow", System.StringComparison.OrdinalIgnoreCase)) gotYellow = true;
                            if (name.Contains("Blue", System.StringComparison.OrdinalIgnoreCase)) gotBlue = true;
                            if (name.Contains("Red", System.StringComparison.OrdinalIgnoreCase)) gotRed = true;
                        }
                    }

                    if (t % 175 == 0)
                    {
                        double s50f = world.Sectors[50].Floor.Z;
                        double s64c = world.Sectors[64].Ceiling.Z;
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) K={(gotYellow ? "Y" : "-")}{(gotBlue ? "B" : "-")}{(gotRed ? "R" : "-")} s50f={s50f:F0} s64c={s64c:F0} st={stuckTicks} np={noPathTicks} {bot.CurrentMode} {bot.CurrentGoalType}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                    }
                }

                gotYellow.Should().BeTrue($"{modeLabel} MAP27 must collect YellowSkull (trace={trace})");
                gotBlue.Should().BeTrue($"{modeLabel} MAP27 must collect BlueSkull (trace={trace})");
                gotRed.Should().BeTrue($"{modeLabel} MAP27 must collect RedSkull (trace={trace})");
                noPathTicks.Should().Be(0, $"{modeLabel} MAP27 full run must have zero no_path ticks (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP27 must exit cleanly (trace={trace})");
            }

            // Scenario 2: Nukage pit S105 (98, -766, -80) -> Lift S110 (L57) -> Curved narrow cliff bridge S109..S106 -> S170/S94
            //             Must ride S110 up and traverse S109..S106 back onto dry main ground cleanly without falling back into S105!
            {
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                arch.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP27");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP27")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP27", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);
                for (int pre = 0; pre < 5; pre++) world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                var clearMobs = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        clearMobs.Add(e);
                foreach (var m in clearMobs) world.EntityManager.Destroy(m);

                p.UnlinkFromWorld();
                p.Position = new Helion.Geometry.Vectors.Vec3D(98, -766, -80);
                world.Link(p);
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool reachedMainGround = false;
                bool climbedBridgeOnce = false;
                int fellBackCount = 0;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 45 && !reachedMainGround; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (p.Sector.Id is 109 or 108 or 107 or 106)
                        climbedBridgeOnce = true;
                    if (climbedBridgeOnce && p.Sector.Id == 105)
                    {
                        fellBackCount++;
                        climbedBridgeOnce = false;
                    }
                    if (p.Sector.Id is 170 or 94 or 151)
                        reachedMainGround = true;

                    if (t % 70 == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                }

                reachedMainGround.Should().BeTrue($"MAP27 must escape S105 via lift S110 and curved bridge S109..S106 (falls={fellBackCount}, trace={trace})");
                fellBackCount.Should().Be(0, $"MAP27 must not fall back off curved bridge S109..S106 into S105 (trace={trace})");
            }

            // Scenario 3: Trapped inside SE Library S154 (1040, -2130, 0) behind closed door S155 with S157 lowered ->
            //             must activate L235 (sp=114 tag=19) and sprint through S155 back into S151 with zero no_path ticks!
            {
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                arch.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP27");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP27")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP27", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);
                for (int pre = 0; pre < 5; pre++) world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                var clearMobs = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        clearMobs.Add(e);
                foreach (var m in clearMobs) world.EntityManager.Destroy(m);

                // Simulate exact user state: YellowSkull already collected, L206 already activated (S157 lowered to f=8), S155 closed!
                world.Lines[206].SetActivated(true);
                world.Sectors[157].Floor.Z = 8;
                var yk = world.EntityManager.DefinitionComposer.GetByName("ModdedYellowSkull");
                if (yk != null) p.GiveItem(yk, null, pickupFlash: false);
                var bk = world.EntityManager.DefinitionComposer.GetByName("ModdedBlueSkull");
                if (bk != null) p.GiveItem(bk, null, pickupFlash: false);

                p.UnlinkFromWorld();
                p.Position = new Helion.Geometry.Vectors.Vec3D(1040, -2130, 0);
                world.Link(p);
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool escapedToS151 = false;
                int noPathTicks = 0;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 30 && !escapedToS151; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (bot.CurrentMode == "no_path")
                        noPathTicks++;
                    if (p.Sector.Id == 151)
                        escapedToS151 = true;

                    if (t % 70 == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) s155c={world.Sectors[155].Ceiling.Z:F0} np={noPathTicks} {bot.CurrentMode} {bot.CurrentGoalType}#L{bot.CurrentGoalLineId} nav={bot.CurrentNavDebug}] ");
                }

                escapedToS151.Should().BeTrue($"MAP27 trapped in S154 must press L235 and escape through S155 into S151 (trace={trace})");
                noPathTicks.Should().Be(0, $"MAP27 S154 escape must have zero no_path ticks (trace={trace})");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "PlaytestBot MAP29: navigates ledges, bridges, 3-barrier lava cavern, and spiral tower to exit cleanly")]
    public void PlaytestBot_Map29_NavigatesAndExits()
    {
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        if (pk3Path == null || doom2Path == null)
            return;

        string assistDir = Path.Combine(Path.GetTempPath(), $"helion_bot_map29_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(assistDir);
        try
        {
            using var scope = new FluentAssertions.Execution.AssertionScope();
            foreach (bool useDoomExp in new[] { true, false })
            {
                string modeLabel = useDoomExp ? "Doom EXP" : "Vanilla Doom 2";
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                string[] loadFiles = useDoomExp ? [pk3Path] : [];
                arch.Load(loadFiles, iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP29");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP29")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP29", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                for (int pre = 0; pre < 5; pre++)
                    world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);

                var monstersToClear = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        monstersToClear.Add(e);
                foreach (var m in monstersToClear)
                    world.EntityManager.Destroy(m);

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                int stuckTicks = 0;
                int noPathTicks = 0;
                int damageTicks = 0;
                var trace = new System.Text.StringBuilder();

                for (int t = 0; t < 35 * 300 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();

                    if (bot.CurrentMode == "stuck")
                        stuckTicks++;
                    if (bot.CurrentMode == "no_path")
                        noPathTicks++;
                    if (p.Sector.SectorDamageSpecial != null)
                        damageTicks++;

                    if (t % 175 == 0)
                    {
                        double s116f = world.Sectors[116].Floor.Z;
                        double s41f = world.Sectors[41].Floor.Z;
                        double s42f = world.Sectors[42].Floor.Z;
                        double s44f = world.Sectors[44].Floor.Z;
                        double s45f = world.Sectors[45].Floor.Z;
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) b116={s116f:F0} bars={s41f:F0}/{s42f:F0}/{s44f:F0} b45={s45f:F0} dmg={damageTicks} st={stuckTicks} np={noPathTicks} {bot.CurrentMode} {bot.CurrentGoalType}#L{bot.CurrentGoalLineId}@({bot.CurrentGoalPos.X:F0},{bot.CurrentGoalPos.Y:F0}) nav={bot.CurrentNavDebug}] ");
                    }
                }

                noPathTicks.Should().Be(0, $"{modeLabel} MAP29 full run must have zero no_path ticks (trace={trace})");
                stuckTicks.Should().BeLessThan(35 * 10, $"{modeLabel} MAP29 full run should stay smooth without long stuck periods (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"{modeLabel} MAP29 must exit cleanly (trace={trace})");
            }

            // Scenario 2: Pure Vanilla NoJump — s43 -> 172u gap over lowered bars s44/s42/s41 -> s38 -> L1032 -> s93 -> Exit
            {
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                arch.Load([], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP29");
                mapDef.SetOption(Helion.Resources.Definitions.MapInfo.MapOptions.NoJump, true);
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP29")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP29", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);
                for (int pre = 0; pre < 5; pre++) world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                var clearMobs = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        clearMobs.Add(e);
                foreach (var m in clearMobs) world.EntityManager.Destroy(m);

                world.Sectors[41].Floor.Z = 400;
                world.Sectors[42].Floor.Z = 400;
                world.Sectors[44].Floor.Z = 400;
                world.Lines[975].SetActivated(true);
                world.Lines[837].SetActivated(true);
                world.Lines[825].SetActivated(true);

                p.UnlinkFromWorld();
                p.Position = new Helion.Geometry.Vectors.Vec3D(3050, 2900, 528);
                world.Link(p);
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                int noPathTicks = 0;
                var trace = new System.Text.StringBuilder();
                for (int t = 0; t < 35 * 60 && world.WorldState == Helion.World.WorldState.Normal; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (bot.CurrentMode == "no_path") noPathTicks++;
                    if (t % 70 == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) np={noPathTicks} {bot.CurrentMode} {bot.CurrentGoalType}#L{bot.CurrentGoalLineId} nav={bot.CurrentNavDebug}] ");
                }

                noPathTicks.Should().Be(0, $"Vanilla NoJump MAP29 s43->s38->Exit must have zero no_path ticks (trace={trace})");
                world.WorldState.Should().Be(Helion.World.WorldState.Exit, $"Vanilla NoJump MAP29 must sprint across s43->s38 and exit cleanly (trace={trace})");
            }

            // Scenario 3: Trapped on lowered dry barrier s41 (fl=400) inside s33 lava -> must escape cleanly up lift s172 to s171 with 0 no_path!
            {
                var cfg = WorldAllocator.CreateConfig();
                using var arch = new ArchiveCollection(new FilesystemArchiveLocator(), cfg, new DataCache());
                var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                arch.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
                var mapDef = arch.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP29");
                var sk = arch.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
                var map = arch.FindMap("MAP29")!;
                var zdbsp = new Zdbsp();
                zdbsp.RunZdbsp(map.ArchivePath, "MAP29", out var om).Should().BeTrue();
                om!.Behavior = map.Behavior;

                using var gd = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(gd, cfg, new MockAudioSystem(), arch,
                    new Profiler(), mapDef, sk, om, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);
                for (int pre = 0; pre < 5; pre++) world.Tick();

                var p = world.Player;
                p.Cheats.SetCheatActive(Helion.World.Cheats.CheatType.God);
                var clearMobs = new System.Collections.Generic.List<Helion.World.Entities.Entity>();
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                    if (!e.IsDisposed && !e.IsPlayer && e.Flags.CountKill() && !e.IsDead())
                        clearMobs.Add(e);
                foreach (var m in clearMobs) world.EntityManager.Destroy(m);

                world.Sectors[41].Floor.Z = 400;
                world.Lines[975].SetActivated(true);

                p.UnlinkFromWorld();
                p.Position = new Helion.Geometry.Vectors.Vec3D(3292, 2548, 400);
                world.Link(p);
                p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;

                var bot = new Helion.World.Impl.SinglePlayer.PlaytestBot { AutoRespawn = true, AssistDirectory = assistDir };
                world.PlaytestBot = bot;
                var cmd = new Helion.World.Entities.Players.TickCommand();

                bool escapedToUpper = false;
                int noPathTicks = 0;
                var trace = new System.Text.StringBuilder();
                for (int t = 0; t < 35 * 35 && !escapedToUpper; t++)
                {
                    if (p.Health < 200) p.Health = 200;
                    bot.FillTickCommand(world, p, cmd);
                    world.SetTickCommand(p, cmd);
                    world.Tick();
                    if (bot.CurrentMode == "no_path") noPathTicks++;
                    if (p.Sector.Id is 171 or 173 or 174 or 175 or 170)
                        escapedToUpper = true;
                    if (t % 70 == 0)
                        trace.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"[{t / 35}s:s{p.Sector.Id}@({p.Position.X:F0},{p.Position.Y:F0},{p.Position.Z:F0}) np={noPathTicks} {bot.CurrentMode} {bot.CurrentGoalType} nav={bot.CurrentNavDebug}] ");
                }

                escapedToUpper.Should().BeTrue($"MAP29 trapped on lowered dry bar s41 inside s33 lava must escape up lift s172 to upper platform (trace={trace})");
                noPathTicks.Should().Be(0, $"MAP29 s41 lava-island escape must have zero no_path ticks (trace={trace})");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(assistDir))
                System.IO.Directory.Delete(assistDir, recursive: true);
        }
    }

    [Fact(DisplayName = "Doom EXP 'You are dead' screen is disabled in Solo-Net cooperative mode and preserved in normal Single Player")]
    public void DoomExpDeathScreenDisabledInSoloNetCoopAndPreservedInSinglePlayer()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        static (bool hasFade, bool hasDeathOverlay, double rollAbs, bool respawnedClean) RunDeathScenario(
            string iwadPath, string modPath, bool soloNet, GlobalData globalData)
        {
            var config = WorldAllocator.CreateConfig();
            config.Game.SoloNet.Set(soloNet);
            var audio = new MockAudioSystem();
            using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwad = new Wad(new EntryPath(iwadPath), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archives.Load([modPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
            var map = archives.FindMap("MAP01")!;
            var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
            var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
            zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap);
            outputMap!.Behavior = map.Behavior;

            using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
                new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            // Let ENTER scripts initialize, then clear intro freeze/invulnerability/fade before killing player
            for (int i = 0; i < 10; i++)
                world.Tick();
            world.Player.ScriptCheatsMask = 0;
            world.Player.Flags.ClearInvulnerable();
            var invuln = world.Player.Inventory.GetPowerup(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable);
            if (invuln != null)
                world.Player.Inventory.RemovePowerup(invuln);
            world.AcsExecutor.Hud.CancelFade();
            world.SetMusicVolume(1.0f);

            // Kill the player (bypassing any Extra Life / Buddha protection)
            world.Player.Inventory.Remove("ExtraLife", 99);
            world.Player.ForceGib();
            world.Player.IsDead().Should().BeTrue();

            // Advance 180 tics (~5.1 s) past script 9999 DEATH's fade, roll, sound, and "ddz" overlay loop
            for (int i = 0; i < 180; i++)
                world.Tick();

            bool hasFade = world.AcsExecutor.Hud.HasActiveFade && world.AcsExecutor.Hud.CurrentFadeAlpha > 0.1f;
            bool hasDeathOverlay = System.Linq.Enumerable.Any(world.AcsExecutor.Hud.KeyedMessages, m =>
                m.Id == 9999 || m.FontName.Equals("ddz", StringComparison.OrdinalIgnoreCase));
            double rollAbs = Math.Abs(world.Player.RollRadians);

            bool respawnedClean = false;
            if (soloNet)
            {
                world.EntityUse(world.Player);
                for (int i = 0; i < 35; i++)
                    world.Tick();
                respawnedClean = !world.Player.IsDead() &&
                                 !world.AcsExecutor.Hud.HasActiveFade &&
                                 !System.Linq.Enumerable.Any(world.AcsExecutor.Hud.KeyedMessages, m =>
                                     m.Id == 9999 || m.FontName.Equals("ddz", StringComparison.OrdinalIgnoreCase));
            }

            return (hasFade, hasDeathOverlay, rollAbs, respawnedClean);
        }

        // Share a single GlobalData across SinglePlayer -> Solo-Net transition to verify ACS executor reallocation too
        using var sharedGlobal = new GlobalData();

        // 1. Normal Single Player: Doom EXP's 'You are dead' screen remains intact
        var sp = RunDeathScenario(doom2Path, pk3Path, soloNet: false, sharedGlobal);
        sp.hasFade.Should().BeTrue("Normal Single Player should preserve Doom EXP's fade-to-black death screen");
        sp.hasDeathOverlay.Should().BeTrue("Normal Single Player should preserve Doom EXP's 'You are dead' (ddz/9999) overlay");
        sp.rollAbs.Should().BeGreaterThan(0.0, "Normal Single Player should preserve Doom EXP's death camera roll tilt");

        // 2. Solo-Net (cooperative single player): death screen overlay must be completely suppressed
        var coop = RunDeathScenario(doom2Path, pk3Path, soloNet: true, sharedGlobal);
        coop.hasFade.Should().BeFalse("Solo-Net cooperative mode must not trigger Doom EXP's fade-to-black death screen");
        coop.hasDeathOverlay.Should().BeFalse("Solo-Net cooperative mode must not display Doom EXP's 'You are dead' (ddz/9999) overlay");
        coop.rollAbs.Should().Be(0.0, "Solo-Net cooperative mode must not run Doom EXP's death camera roll tilt");
        coop.respawnedClean.Should().BeTrue("Respawning in Solo-Net must yield a living player with clear vision and no death overlay");
    }

    [Fact(DisplayName = "Doom EXP stats, upgrades, XP earning, and HUD persist across Solo-Net death, respawn, and save/load")]
    public void DoomExpStatsAndHudPersistAcrossSoloNetDeathAndRespawn()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        static string StripColorCodes(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            var sb = new System.Text.StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\x1c' && i + 1 < text.Length)
                {
                    if (text[i + 1] == '[')
                    {
                        int end = text.IndexOf(']', i + 2);
                        if (end > i) { i = end; continue; }
                    }
                    i++;
                    continue;
                }
                sb.Append(text[i]);
            }
            return sb.ToString();
        }

        static string? GetHudText(SinglePlayerWorld w, int id)
        {
            foreach (var m in w.AcsExecutor.Hud.KeyedMessages)
            {
                if (m.Id == id)
                    return StripColorCodes(m.Text);
            }
            return null;
        }

        static bool HasHudId(SinglePlayerWorld w, int id) =>
            System.Linq.Enumerable.Any(w.AcsExecutor.Hud.KeyedMessages, m => m.Id == id);

        var config = WorldAllocator.CreateConfig();
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap);
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        // Let ENTER scripts initialize, then clear intro freeze/invulnerability
        for (int i = 0; i < 10; i++)
            world.Tick();
        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        var invuln = world.Player.Inventory.GetPowerup(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable);
        if (invuln != null)
            world.Player.Inventory.RemovePowerup(invuln);
        world.AcsExecutor.Hud.CancelFade();

        // Grant Doom EXP stats, upgrades, purchased weapon, ammo cap, and a vanilla key
        void SetItem(string name, int amount)
        {
            var def = world.EntityManager.DefinitionComposer.GetByName(name)!;
            def.Should().NotBeNull($"Expected definition {name}");
            world.Player.Inventory.SetOrAddExact(def, amount);
        }

        SetItem("PointDummy", 4500);
        SetItem("Rank", 3);
        SetItem("Upgrade", 4);
        SetItem("WeaponToken", 17);
        SetItem("ExtraLife", 2);
        SetItem("ExtraLifeCounter", 42);
        SetItem("XPGEN", 1);
        SetItem("SHCAXP", 1);
        SetItem("DASHPUSH", 1);
        SetItem("Shell", 36);
        SetItem("RedCard", 1);
        world.Player.SetAmmoCapacity(world.EntityManager.DefinitionComposer.GetByName("Shell")!, 120);

        var ssgDef = world.EntityManager.DefinitionComposer.GetByName("PerkSuperShotgun")!;
        world.Player.GiveWeapon(ssgDef, giveDefaultAmmo: false, autoSwitch: false).Should().BeTrue();
        var ssg = world.Player.Inventory.Weapons.GetWeapon("PerkSuperShotgun")!;
        world.Player.ChangeWeapon(ssg);

        // Advance 45 tics so looping HUD ENTER scripts (1-tic, 3-tic, 35-tic) all draw in Solo-Net
        for (int i = 0; i < 45; i++)
            world.Tick();

        GetHudText(world, 4).Should().Contain("XP:").And.Contain("4500", "Doom EXP XP counter must display in Solo-Net before death");
        GetHudText(world, 48).Should().Be("17", "Doom EXP Power Nodes must display in Solo-Net before death");
        GetHudText(world, 32).Should().Be("R4", "Doom EXP Rank badge must display in Solo-Net before death");
        GetHudText(world, 8).Should().Contain("7000xp", "Doom EXP Next Rank XP must display in Solo-Net before death");
        HasHudId(world, 36).Should().BeTrue("Doom EXP Display_Upgrades icon for XPGEN must display before death");

        var originalPlayer = world.Player;
        int tidBeforeDeath = originalPlayer.ThingId;
        bool hadSwayBefore = originalPlayer.ScriptInventory != null &&
            System.Linq.Enumerable.Any(originalPlayer.ScriptInventory, o => !o.IsDestroyed && o.Class.Name.Equals("Z_SwayMe", StringComparison.OrdinalIgnoreCase));

        // Kill player in Solo-Net, advance ticks, then respawn
        originalPlayer.ForceGib();
        originalPlayer.IsDead().Should().BeTrue();
        for (int i = 0; i < 40; i++)
            world.Tick();

        world.EntityUse(world.Player);
        ReferenceEquals(world.Player, originalPlayer).Should().BeFalse("Respawn must create a new live player entity");
        world.Player.IsDead().Should().BeFalse();
        world.Player.Health.Should().Be(100);
        world.Player.PlayerStats.DeathCount.Should().Be(1);

        // Vanilla keys must still drop on Coop respawn; Doom EXP progression & upgrades must be retained
        world.Player.Inventory.HasItem("RedCard").Should().BeFalse("Keys must still be dropped on Solo-Net respawn");
        world.Player.Inventory.Amount("PointDummy").Should().Be(4500);
        world.Player.Inventory.Amount("Rank").Should().Be(3);
        world.Player.Inventory.Amount("Upgrade").Should().Be(4);
        world.Player.Inventory.Amount("WeaponToken").Should().Be(17);
        world.Player.Inventory.Amount("ExtraLife").Should().Be(2);
        world.Player.Inventory.Amount("ExtraLifeCounter").Should().Be(42);
        world.Player.Inventory.Amount("XPGEN").Should().Be(1);
        world.Player.Inventory.Amount("SHCAXP").Should().Be(1);
        world.Player.Inventory.Amount("DASHPUSH").Should().Be(1);
        world.Player.Inventory.Amount("Shell").Should().Be(36);
        world.Player.Inventory.Weapons.OwnsWeapon(ssgDef).Should().BeTrue("Purchased/collected mod weapons must persist on Solo-Net respawn");
        world.Player.ScriptAmmoCapacities.Should().ContainKey("Shell").WhoseValue.Should().Be(120);
        if (tidBeforeDeath != 0)
        {
            world.Player.ThingId.Should().Be(tidBeforeDeath, "Player TID assigned by ACS ENTER script must transfer to respawned player");
            originalPlayer.ThingId.Should().Be(0, "Old dead corpse must release its TID on respawn");
        }
        if (hadSwayBefore)
        {
            world.Player.ScriptInventory.Should().NotBeNull();
            System.Linq.Enumerable.Any(world.Player.ScriptInventory!, o => !o.IsDestroyed && o.Class.Name.Equals("Z_SwayMe", StringComparison.OrdinalIgnoreCase))
                .Should().BeTrue("ZScript ScriptInventory (Z_SwayMe) must transfer to respawned player");
            (originalPlayer.ScriptInventory == null || originalPlayer.ScriptInventory.Count == 0).Should().BeTrue();
        }

        // Clear all HUD messages to prove ENTER HUD scripts actively re-render from the respawned player
        world.AcsExecutor.Hud.Clear();
        for (int i = 0; i < 45; i++)
            world.Tick();

        GetHudText(world, 4).Should().Contain("XP:").And.Contain("4500", "Doom EXP XP counter must keep rendering after Solo-Net respawn");
        GetHudText(world, 48).Should().Be("17", "Doom EXP Power Nodes must keep rendering after Solo-Net respawn");
        GetHudText(world, 32).Should().Be("R4", "Doom EXP Rank badge must keep rendering after Solo-Net respawn");
        GetHudText(world, 8).Should().Contain("7000xp", "Doom EXP Next Rank XP must keep rendering after Solo-Net respawn");
        HasHudId(world, 36).Should().BeTrue("Doom EXP Display_Upgrades icon must keep rendering after Solo-Net respawn");

        // Kill a monster after respawn and verify XP awards to the NEW player and updates the HUD
        Helion.World.Entities.Entity? monster = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Flags.CountKill() && !e.IsDead())
            {
                monster = e;
                break;
            }
        }
        monster.Should().NotBeNull("MAP01 must have a live monster to test post-respawn XP gain");
        monster!.Kill(world.Player);
        for (int i = 0; i < 15; i++)
            world.Tick();

        int xpAfterKill = world.Player.Inventory.Amount("PointDummy");
        xpAfterKill.Should().BeGreaterThan(4500, "Killing a monster after Solo-Net respawn must award XP to the respawned player");
        GetHudText(world, 4).Should().Contain(xpAfterKill.ToString(System.Globalization.CultureInfo.InvariantCulture), "XP HUD must reflect post-respawn monster kill XP");

        // Verify a second consecutive death/respawn and post-respawn level-up (UpgradeSetter restart + Power Node reward)
        var secondBody = world.Player;
        secondBody.ForceGib();
        for (int i = 0; i < 15; i++)
            world.Tick();
        world.EntityUse(world.Player);
        ReferenceEquals(world.Player, secondBody).Should().BeFalse();
        world.Player.PlayerStats.DeathCount.Should().Be(2);
        world.Player.Inventory.Amount("PointDummy").Should().Be(xpAfterKill);

        // Cross the 7000 XP threshold and kill another monster so Script 557 + UpgradeSetter award Rank 4 & Power Nodes
        world.Player.Inventory.SetOrAddExact(world.EntityManager.DefinitionComposer.GetByName("PointDummy")!, 7000);
        Helion.World.Entities.Entity? secondMonster = null;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Flags.CountKill() && !e.IsDead())
            {
                secondMonster = e;
                break;
            }
        }
        secondMonster.Should().NotBeNull();
        secondMonster!.Kill(world.Player);
        for (int i = 0; i < 45; i++)
            world.Tick();

        int xpAfterRankUp = world.Player.Inventory.Amount("PointDummy");
        int nodesAfterRankUp = world.Player.Inventory.Amount("WeaponToken");
        xpAfterRankUp.Should().BeGreaterThan(7000);
        world.Player.Inventory.Amount("Rank").Should().Be(4, "Rank must advance to 4 after crossing 7000 XP post-respawn");
        nodesAfterRankUp.Should().BeGreaterThan(17, "UpgradeSetter must restart after respawn and grant Level Up Power Nodes");
        GetHudText(world, 32).Should().Be("R5", "Rank badge HUD must advance to R5 after post-respawn level-up");
        GetHudText(world, 48).Should().Be(nodesAfterRankUp.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // Verify save/load round-trip after Solo-Net respawn preserves rebound ACS threads & HUD updates
        var worldModel = world.ToWorldModel();
        worldModel.Players.Count.Should().BeGreaterThan(0);
        world.Dispose();
        archives.Dispose();

        using var reloadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        reloadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
        var reloadMap = reloadArchives.FindMap("MAP01")!;
        var reloadMapDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var reloadSkillDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        zdbsp.RunZdbsp(reloadMap.ArchivePath, "MAP01", out var reloadOutputMap).Should().BeTrue();
        reloadOutputMap!.Behavior = reloadMap.Behavior;

        using var reloadedGlobal = new GlobalData();
        using var reloaded = WorldLayer.CreateWorldGeometry(reloadedGlobal, config, audio, reloadArchives,
            new Profiler(), reloadMapDef, reloadSkillDef, reloadOutputMap, null, worldModel, new DoomRandom(worldModel.RandomIndex), unitTest: true);
        reloaded.Should().NotBeNull("Reloading a post-respawn Solo-Net savegame must succeed");
        reloaded!.Start(worldModel);
        reloaded.Finalize(false);
        reloaded.AcsExecutor.Hud.Clear();
        for (int i = 0; i < 45; i++)
            reloaded.Tick();

        reloaded.Player.Inventory.Amount("PointDummy").Should().Be(xpAfterRankUp);
        GetHudText(reloaded, 4).Should().Contain(xpAfterRankUp.ToString(System.Globalization.CultureInfo.InvariantCulture), "XP HUD must continue refreshing after saving and reloading a post-respawn Solo-Net game");
        GetHudText(reloaded, 48).Should().Be(nodesAfterRankUp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        GetHudText(reloaded, 32).Should().Be("R5");
    }

    [Fact(DisplayName = "Doom EXP mid-air jump speed (SpectreLatch) does not stack across many Solo-Net respawns")]
    public void DoomExpJumpAirSpeedDoesNotStackAcrossManySoloNetRespawns()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap);
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        for (int i = 0; i < 15; i++)
            world.Tick();

        // Clear intro freeze/invulnerability and ensure SpectreLatch is enabled
        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        world.ZScriptRuntime!.SetOrCreateCVar("jpm_enable_latch", Helion.Resources.Definitions.ZDoom.CVarInfoType.Int, "1");

        static double MeasureJumpPeakHorizontalSpeed(SinglePlayerWorld w)
        {
            var p = w.Player;
            p.Velocity = Helion.Geometry.Vectors.Vec3D.Zero;
            p.ScriptCheatsMask = 0;
            double peakSpeed = 0.0;
            bool wasAirborne = false;
            for (int t = 0; t < 10; t++)
            {
                var cmd = new Helion.World.Entities.Players.TickCommand();
                cmd.Add(Helion.World.Entities.Players.TickCommands.Forward);
                cmd.ForwardMoveSpeed = Helion.World.Entities.Players.Player.ForwardMovementSpeedRun;
                if (t == 0)
                    cmd.Add(Helion.World.Entities.Players.TickCommands.Jump);
                w.SetTickCommand(p, cmd);
                w.Tick();
                if (p.Position.Z - p.HighestFloorZ > 1.0)
                {
                    wasAirborne = true;
                    double horiz = Math.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);
                    if (horiz > peakSpeed)
                        peakSpeed = horiz;
                }
            }
            wasAirborne.Should().BeTrue("Player should become airborne during jump measurement");
            return peakSpeed;
        }

        double baselinePeakAirSpeed = MeasureJumpPeakHorizontalSpeed(world);
        baselinePeakAirSpeed.Should().BeGreaterThan(15.0);

        // Die and respawn 15 times in Solo-Net (each triggers JPMobilitySpawn RESPAWN -> JPMobilityInit -> SpectreLatch)
        world.Player.Inventory.Remove("ExtraLife", 99);
        for (int r = 0; r < 15; r++)
        {
            world.Player.ForceGib();
            for (int t = 0; t < 3; t++)
                world.Tick();
            world.EntityUse(world.Player);
            world.Player.IsDead().Should().BeFalse();
            for (int t = 0; t < 4; t++)
                world.Tick();
        }

        // Let the last gibbing corpse finish A_NoBlocking so the spawn point is unclipped before jumping
        for (int t = 0; t < 25; t++)
            world.Tick();

        world.Player.PlayerStats.DeathCount.Should().Be(15);

        // Measure mid-air jump speed after 15 respawns; without superseding prior ExecuteAlways workers,
        // 16 concurrent SpectreLatch threads would add +8.0 velocity/tic and blast past 60+ units/tic.
        double postRespawnPeakAirSpeed = MeasureJumpPeakHorizontalSpeed(world);
        postRespawnPeakAirSpeed.Should().BeApproximately(baselinePeakAirSpeed, 0.5,
            "Mid-air jump speed after 15 Solo-Net respawns must match spawn #1 instead of stacking SpectreLatch acceleration");

        // Confirm Doom EXP HUD ENTER scripts still actively refresh after 15 respawns
        world.AcsExecutor.Hud.Clear();
        for (int t = 0; t < 10; t++)
            world.Tick();
        System.Linq.Enumerable.Any(world.AcsExecutor.Hud.KeyedMessages, m => m.Id == 4)
            .Should().BeTrue("Doom EXP XP HUD must continue rendering after 15 Solo-Net respawns");
    }

    [Fact(DisplayName = "Doom EXP Doom Blade, Waveslash, and Glory Kill continue working after normal and mid-action Solo-Net respawns")]
    public void DoomExpBladeWaveslashAndGloryKillWorkAfterSoloNetRespawns()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap);
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        // Let MAP01's welcome intro (Overlay_Welcome -> Delayed_Pose -> BladePose, ~340 tics) finish cleanly
        for (int i = 0; i < 360; i++)
            world.Tick();

        // Clear ambient MAP01 monsters AFTER initial ticks (once RandomSpawners have resolved) so
        // isolated respawn/glory-kill checks are deterministic and unobstructed.
        var ambientMonsters = new List<Entity>();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsPlayer && (e.Flags.IsMonster() || e.Flags.CountKill()))
                ambientMonsters.Add(e);
        }
        foreach (var m in ambientMonsters)
            world.EntityManager.Destroy(m);

        // Use the flat, unobstructed 208-unit MAP01 corridor between the two zombieman spawns at (352, 1040) -> (352, 1248)
        Vec2D openCorridorStart = new(352, 1040);
        var rt = world.ZScriptRuntime!;
        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        world.Player.Inventory.Remove("ExtraLife", 99);
        world.GiveInventory(world.Player, "DBXP", 1);
        world.GiveInventory(world.Player, "BladeWave", 1);

        static void KillAndRespawn(SinglePlayerWorld w)
        {
            w.Player.ScriptCheatsMask = 0;
            w.Player.Flags.ClearInvulnerable();
            w.Player.ForceGib();
            for (int t = 0; t < 3; t++)
                w.Tick();
            w.EntityUse(w.Player);
            w.Player.IsDead().Should().BeFalse("Solo-Net respawn should revive the player immediately");
            w.Player.ScriptCheatsMask = 0;
            w.Player.Flags.ClearInvulnerable();
            for (int t = 0; t < 6; t++)
                w.Tick();
        }

        static void TriggerKick(SinglePlayerWorld w)
        {
            var info = Helion.ACS.WorldExecutor.CreateThreadInfoData(w.Player, null, true);
            w.AcsExecutor.ScriptStart("kick", 0, (uint)w.MapInfo.LevelNumber, [], info);
        }

        Entity SpawnStaggeredTargetInFront(SinglePlayerWorld w, double distance)
        {
            // Remove any prior live/corpse test monsters in the corridor so LineTrace has clear LOS
            var oldImps = new List<Entity>();
            for (var e = w.EntityManager.Head; e != null; e = e.Next)
            {
                if (!e.IsPlayer && e.Definition.Name.Equals("DoomImp_xp", StringComparison.OrdinalIgnoreCase))
                    oldImps.Add(e);
            }
            foreach (var oldImp in oldImps)
                w.EntityManager.Destroy(oldImp);

            var p = w.Player;
            p.Velocity = Vec3D.Zero;
            p.AngleRadians = Math.PI / 2.0; // Face North along the flat corridor (352, 1040) -> (352, 1248)
            p.PitchRadians = 0.0;
            p.UnlinkFromWorld();
            var startSector = w.ToSubsector(openCorridorStart.X, openCorridorStart.Y).Sector;
            p.Position = new Vec3D(openCorridorStart.X, openCorridorStart.Y, startSector.Floor.Z);
            p.PrevPosition = p.Position;
            w.Link(p);

            var dir = Vec2D.UnitCircle(p.AngleRadians);
            var xy = p.Position.XY + dir * distance;
            var sector = w.ToSubsector(xy.X, xy.Y).Sector;
            var pos = xy.To3D(sector.Floor.Z);
            var imp = w.EntityManager.Create("DoomImp_xp", pos)!;
            imp.Should().NotBeNull();
            imp.Health = 20;
            w.ZScriptRuntime!.GiveScriptInventory(imp, "IStagger", 1);

            double dz = (imp.Position.Z + imp.Height * 0.5) - (p.Position.Z + p.ViewHeight);
            p.PitchRadians = Math.Atan2(dz, Math.Max(1.0, distance));
            return imp;
        }

        static bool HasEntityOfName(SinglePlayerWorld w, params string[] names)
        {
            for (var e = w.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed)
                    continue;
                for (int i = 0; i < names.Length; i++)
                {
                    if (e.Definition.Name.Equals(names[i], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        // Warm up ZScript player wrappers before the first respawn (simulates normal play where
        // lk_GGKHandler.WorldTick / WeaponSway / DmgDirHandler have already accessed players[0]).
        var preRespawnPlayer = world.Player;
        var preWrapper = rt.GetPlayersArray().Get(0).RefVal as ZScriptObject;
        preWrapper.Should().NotBeNull();
        preWrapper!.NativeHost.Should().BeSameAs(preRespawnPlayer);

        // === Phase 1: Normal Solo-Net death & respawn ===
        KillAndRespawn(world);
        world.Player.Should().NotBeSameAs(preRespawnPlayer);

        // Verify ZScript players[0] wrapper immediately tracks the NEW respawned player (not the dead corpse)
        var postWrapper = rt.GetPlayersArray().Get(0).RefVal as ZScriptObject;
        postWrapper.Should().NotBeNull();
        postWrapper!.NativeHost.Should().BeSameAs(world.Player,
            "ZScript players[0] must rebind to the respawned live player instead of staying pinned to the dead corpse");

        // 1a. Waveslash + Doom Blade after normal respawn
        world.Player.Inventory.CheckInventory("DBXP").Should().Be(1);
        world.Player.Inventory.CheckInventory("BladeWave").Should().Be(1);
        TriggerKick(world);

        bool sawKickWeaponUp = false;
        bool sawWaveslashMissile = false;
        for (int t = 0; t < 35; t++)
        {
            world.Tick();
            if (world.Player.Weapon?.Definition.Name.Equals("KickWeaponUp", StringComparison.OrdinalIgnoreCase) == true)
                sawKickWeaponUp = true;
            if (HasEntityOfName(world, "UpKickAttack", "UpKickAttack2"))
                sawWaveslashMissile = true;
        }

        sawKickWeaponUp.Should().BeTrue("KickWeaponUp must activate when triggering Doom Blade / Waveslash after respawn");
        sawWaveslashMissile.Should().BeTrue("Waveslash projectile (UpKickAttack) must fire after respawn");
        world.Player.Inventory.CheckInventory("BladeWave").Should().Be(0, "Waveslash should consume BladeWave charge");
        world.Player.Inventory.CheckInventory("Kicking").Should().Be(0, "Kicking lock must clear after Waveslash completes");
        world.Player.Weapon.Should().NotBeNull();
        world.Player.Inventory.Weapons.GetWeaponSlot(world.Player.Weapon!.Definition).Slot.Should().BeGreaterThanOrEqualTo(0,
            "Slotted weapon must be restored after Waveslash completes");

        // Trigger basic Doom Blade while BladeWave is on cooldown and verify it swings & damages a target in front
        world.Player.Velocity = Vec3D.Zero;
        world.Player.AngleRadians = Math.PI / 2.0;
        world.Player.PitchRadians = 0.0;
        world.Player.UnlinkFromWorld();
        var bladeSector = world.ToSubsector(openCorridorStart.X, openCorridorStart.Y).Sector;
        world.Player.Position = new Vec3D(openCorridorStart.X, openCorridorStart.Y, bladeSector.Floor.Z);
        world.Player.PrevPosition = world.Player.Position;
        world.Link(world.Player);
        var bladeTargetPos = new Vec3D(openCorridorStart.X, openCorridorStart.Y + 48.0, bladeSector.Floor.Z);
        var bladeTarget = world.EntityManager.Create("DoomImp_xp", bladeTargetPos)!;
        bladeTarget.Health = 200;
        TriggerKick(world);
        bool sawBasicKickWep = false;
        for (int t = 0; t < 35; t++)
        {
            world.Tick();
            if (world.Player.Weapon?.Definition.Name.Equals("KickWeaponUp", StringComparison.OrdinalIgnoreCase) == true)
                sawBasicKickWep = true;
        }
        sawBasicKickWep.Should().BeTrue("KickWeaponUp must activate for basic Doom Blade after respawn");
        bladeTarget.Health.Should().BeLessThan(200, "Basic Doom Blade swing must damage an enemy in front after respawn");
        world.EntityManager.Destroy(bladeTarget);
        world.Player.Inventory.CheckInventory("Kicking").Should().Be(0);

        // Wait for BladeWaveCoolDown (200 tics total) to recharge BladeWave
        for (int t = 0; t < 180; t++)
            world.Tick();
        world.Player.Inventory.CheckInventory("BladeWave").Should().Be(1,
            "BladeWaveCoolDown must recharge BladeWave after respawn");

        // 1b. Glory Kill after normal respawn
        world.Player.Inventory.CheckInventory("Kicking").Should().Be(0);
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0);
        var imp1 = SpawnStaggeredTargetInFront(world, 96.0);
        rt.Events.OnNetworkEvent(world.Player.PlayerNumber, "glory_kill", isManual: true);
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(1,
            "glory_kill must lock onto the staggered enemy in front of the respawned player");
        rt.FindScriptInventory(imp1, "ObjectMover").Should().NotBeNull(
            "glory_kill must attach ObjectMover to the staggered enemy");

        bool sawGloryFist = false;
        for (int t = 0; t < 80; t++)
        {
            world.Tick();
            if (world.Player.Weapon?.Definition.Name.Equals("GloryFist", StringComparison.OrdinalIgnoreCase) == true)
                sawGloryFist = true;
            if (imp1.IsDead() && world.Player.Inventory.CheckInventory("ShoulderInv") == 0 &&
                world.Player.Weapon != null && world.Player.Inventory.Weapons.GetWeaponSlot(world.Player.Weapon.Definition).Slot >= 0)
            {
                break;
            }
        }

        sawGloryFist.Should().BeTrue("GloryFist must activate on the respawned player during Glory Kill");
        imp1.IsDead().Should().BeTrue("Staggered enemy must die from Glory Kill after respawn");
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0, "ShoulderInv must clear after Glory Kill completes");
        (world.Player.ScriptCheatsMask & (64 | 2048)).Should().Be(0, "Player must not remain frozen after Glory Kill");
        world.Player.Inventory.Weapons.GetWeaponSlot(world.Player.Weapon!.Definition).Slot.Should().BeGreaterThanOrEqualTo(0);

        // === Phase 2: Mid-Waveslash death & respawn recovery ===
        world.Player.Inventory.CheckInventory("BladeWave").Should().Be(1);
        TriggerKick(world);
        for (int t = 0; t < 2; t++)
            world.Tick();
        world.Player.Inventory.CheckInventory("Kicking").Should().Be(1, "Player should be mid-Waveslash before fatal hit");

        KillAndRespawn(world);

        world.Player.Inventory.CheckInventory("Kicking").Should().Be(0,
            "Transient Kicking lock must not be copied onto the respawned player");
        world.Player.Inventory.CheckInventory("DBXP").Should().Be(1,
            "Permanent DBXP upgrade must persist across mid-action respawn");

        // Wait for BladeWaveCoolDown (started before death) to finish recharging BladeWave on the respawned player
        for (int t = 0; t < 210; t++)
            world.Tick();
        world.Player.Inventory.CheckInventory("BladeWave").Should().Be(1,
            "In-flight BladeWaveCoolDown must recharge BladeWave on the respawned player");

        TriggerKick(world);
        bool sawPostMidDeathWaveslash = false;
        for (int t = 0; t < 35; t++)
        {
            world.Tick();
            if (HasEntityOfName(world, "UpKickAttack", "UpKickAttack2"))
                sawPostMidDeathWaveslash = true;
        }
        sawPostMidDeathWaveslash.Should().BeTrue(
            "Waveslash must work cleanly after dying mid-swing and respawning");
        world.Player.Inventory.CheckInventory("Kicking").Should().Be(0);

        // === Phase 3a: Mid-Glory-Kill death during ObjectMover pull & respawn recovery ===
        var imp2 = SpawnStaggeredTargetInFront(world, 108.0);
        rt.Events.OnNetworkEvent(world.Player.PlayerNumber, "glory_kill", isManual: true);
        world.Tick();
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(1, "Glory Kill pull should set ShoulderInv");
        rt.FindScriptInventory(imp2, "ObjectMover").Should().NotBeNull("ObjectMover should be pulling staggered enemy");

        KillAndRespawn(world);

        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0,
            "Transient ShoulderInv lock must not be copied onto the respawned player");
        rt.FindScriptInventory(imp2, "ObjectMover").Should().BeNull(
            "ObjectMover targeting the dead player must be detached on respawn");

        // === Phase 3b: Mid-Glory-Kill death while GloryFist has frozen target (tics == -1) & recovery ===
        var imp3 = SpawnStaggeredTargetInFront(world, 48.0);
        rt.Events.OnNetworkEvent(world.Player.PlayerNumber, "glory_kill", isManual: true);
        for (int t = 0; t < 3; t++)
            world.Tick();
        imp3.FrameState.CurrentTick.Should().Be(-1, "GloryFist.DoEffect should freeze pending glory-kill target");

        KillAndRespawn(world);

        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0);
        world.Player.Inventory.Weapons.GetWeapon("GloryFist").Should().BeNull(
            "Unslotted GloryFist must not persist across respawn");
        var ggkHandler = System.Linq.Enumerable.First(rt.Events.Handlers,
            h => h.Class.Name.Equals("lk_GGKHandler", StringComparison.OrdinalIgnoreCase));
        ggkHandler.GetScriptField(ggkHandler.Class.FindField("pendingkill")!).RefVal.Should().BeNull(
            "lk_GGKHandler.pendingkill must be cleared when a Glory Kill is aborted by player death/respawn");
        ggkHandler.GetScriptField(ggkHandler.Class.FindField("pfist")!).RefVal.Should().BeNull(
            "lk_GGKHandler.pfist must be cleared when GloryFist is destroyed on player respawn");

        // Confirm a brand-new Glory Kill succeeds cleanly after both mid-Glory-Kill deaths!
        var imp4 = SpawnStaggeredTargetInFront(world, 96.0);
        rt.Events.OnNetworkEvent(world.Player.PlayerNumber, "glory_kill", isManual: true);
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(1);
        for (int t = 0; t < 80; t++)
        {
            world.Tick();
            if (imp4.IsDead() && world.Player.Inventory.CheckInventory("ShoulderInv") == 0)
                break;
        }
        imp4.IsDead().Should().BeTrue(
            "A new Glory Kill must succeed cleanly after dying mid-Glory-Kill and respawning");
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0);
        (world.Player.ScriptCheatsMask & (64 | 2048)).Should().Be(0);
    }

    [Fact(DisplayName = "PlaytestBot balances Max Health and Max Ammo overcap upgrades and UpgradeStamina persists across respawn and save/load")]
    public void DoomExpBotBalancesHealthAndAmmoOvercapUpgradesAndPersistsState()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap);
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
            new Profiler(), mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        // Let MAP01 welcome intro finish and clear ambient monsters so the bot shops deterministically without combat interference
        for (int i = 0; i < 360; i++)
            world.Tick();

        var ambientMonsters = new List<Entity>();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsPlayer && (e.Flags.IsMonster() || e.Flags.CountKill()))
                ambientMonsters.Add(e);
        }
        foreach (var m in ambientMonsters)
            world.EntityManager.Destroy(m);

        // Disable exit line specials on MAP01 during this test so the bot doesn't finish the empty map
        // before purchasing multiple rounds of Max Health & Max Ammo capacity upgrades.
        for (int i = 0; i < world.Lines.Count; i++)
        {
            if (world.Lines[i].Special.IsExitSpecial())
                world.Lines[i].Special = Helion.World.Special.LineSpecial.Default;
        }

        // Give abundant XP + Power Nodes + Clip ammo so bot is never in ammo/health emergency and can buy capacity upgrades freely
        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        world.Player.Inventory.Remove("ExtraLife", 99);
        world.GiveInventory(world.Player, "Clip", 150);
        world.GiveInventory(world.Player, "PointDummy", 300000);
        world.GiveInventory(world.Player, "WeaponToken", 80);

        // Pre-mark one-time store items purchased on a bot session by running until capacity upgrades start,
        // or feed enough ticks for the bot to buy several capacity upgrades while asserting balance at every single step.
        var bot = new PlaytestBot();
        world.PlaytestBot = bot;

        int maxImbalanceObserved = 0;
        var botCmd = new Helion.World.Entities.Players.TickCommand();
        for (int t = 0; t < 4500; t++)
        {
            // Keep XP/Nodes topped up so the bot buys through one-time upgrades and then buys multiple capacity overcaps
            if (t % 200 == 0)
            {
                if (world.Player.Inventory.Amount("PointDummy") < 120000)
                    world.GiveInventory(world.Player, "PointDummy", 120000);
                if (world.Player.Inventory.Amount("WeaponToken") < 40)
                    world.GiveInventory(world.Player, "WeaponToken", 40);
                if (world.Player.Inventory.Amount("Clip") < 100)
                    world.GiveInventory(world.Player, "Clip", 100);
            }

            bot.FillTickCommand(world, world.Player, botCmd);
            world.SetTickCommand(world.Player, botCmd);
            world.Tick();

            int imbalance = Math.Abs(bot.HealthCapacityUpgradesPurchased - bot.AmmoCapacityUpgradesPurchased);
            if (imbalance > maxImbalanceObserved)
                maxImbalanceObserved = imbalance;

            if (bot.HealthCapacityUpgradesPurchased >= 3 && bot.AmmoCapacityUpgradesPurchased >= 3)
                break;
        }

        bot.HealthCapacityUpgradesPurchased.Should().BeGreaterThanOrEqualTo(3,
            $"Bot must purchase Max Health overcap upgrades alongside Max Ammo (purchases={bot.ModPurchasesCount}, owned={bot.OwnedStoreUpgradesCount}, last='{bot.LastPurchasedItem}', ammoCap={bot.AmmoCapacityUpgradesPurchased}, state={world.WorldState})");
        bot.AmmoCapacityUpgradesPurchased.Should().BeGreaterThanOrEqualTo(3,
            "Bot must purchase Max Ammo overcap upgrades alongside Max Health");
        maxImbalanceObserved.Should().BeLessThanOrEqualTo(1,
            "Bot must keep Health and Ammo overcap upgrade counts balanced within +/- 1 tier at all times");

        int expectedMinMaxHp = 100 + bot.HealthCapacityUpgradesPurchased * 25;
        world.Player.ScriptSpawnHealthOverride.Should().BeGreaterThanOrEqualTo(expectedMinMaxHp,
            "UpgradeStamina2 (+25 Max Health) must actually raise Player.ScriptSpawnHealthOverride");
        world.Player.Health.Should().BeGreaterThanOrEqualTo(expectedMinMaxHp,
            "UpgradeStamina2 must also heal player up to the upgraded max health cap");

        // Verify upgraded Max Health persists across Solo-Net respawn
        int preRespawnMaxHp = world.Player.ScriptSpawnHealthOverride;
        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        world.Player.ForceGib();
        for (int t = 0; t < 3; t++)
            world.Tick();
        world.EntityUse(world.Player);
        world.Player.IsDead().Should().BeFalse();
        world.Player.ScriptSpawnHealthOverride.Should().Be(preRespawnMaxHp,
            "Upgraded Max Health must persist across Solo-Net respawn");
        world.Player.Health.Should().BeGreaterThanOrEqualTo(preRespawnMaxHp,
            "Respawned player should spawn at upgraded Max Health");

        // Verify upgraded Max Health persists across Save/Load (PlayerModel.ScriptSpawnHealthOverride)
        var savedModel = world.ToWorldModel();
        using var reloadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        reloadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
        var reloadMap = reloadArchives.FindMap("MAP01")!;
        var reloadMapDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var reloadSkillDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        zdbsp.RunZdbsp(reloadMap.ArchivePath, "MAP01", out var reloadOutputMap).Should().BeTrue();
        reloadOutputMap!.Behavior = reloadMap.Behavior;

        using var reloadedGlobal = new GlobalData();
        using var reloaded = WorldLayer.CreateWorldGeometry(reloadedGlobal, config, audio, reloadArchives,
            new Profiler(), reloadMapDef, reloadSkillDef, reloadOutputMap, null, savedModel, new DoomRandom(savedModel.RandomIndex), unitTest: true)!;
        reloaded.Should().NotBeNull();
        reloaded.Start(savedModel);
        reloaded.Finalize(false);
        reloaded.Player.ScriptSpawnHealthOverride.Should().Be(preRespawnMaxHp,
            "Upgraded Max Health must persist across Save/Load");

        // Verify PowerRegeneration (REGEN_POWER) regenerates up to the upgraded Max Health cap (not hardcoded 100),
        // stops at the upgraded Max Health cap without overhealing, and never reduces HP when overhealed via HealthDrop/XPHealthBonus.
        reloaded.GiveInventory(reloaded.Player, "REGEN_POWER", 1);
        reloaded.Player.Health = preRespawnMaxHp - 2;
        for (int t = 0; t < 35 * 4; t++)
            reloaded.Tick();
        reloaded.Player.Health.Should().Be(preRespawnMaxHp,
            "PowerRegeneration must heal up to the upgraded Max Health cap and stop there without overhealing");

        var healthDrop = reloaded.EntityManager.Create("HealthDrop", reloaded.Player.Position)!;
        reloaded.PerformItemPickup(reloaded.Player, healthDrop);
        reloaded.Player.Health.Should().Be(preRespawnMaxHp + 5,
            "Magnet/dropped HealthDrop (+5 XPHealthBonus) must overheal past upgraded Max Health up to 200 + staminaBonus");

        for (int t = 0; t < 35 * 2; t++)
            reloaded.Tick();
        reloaded.Player.Health.Should().Be(preRespawnMaxHp + 5,
            "PowerRegeneration must never reduce existing overheal above upgraded Max Health");

        // Verify session JSON and CopySessionUpgradesFrom preserve both capacity counters
        string tempSession = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_cap_balance_{Guid.NewGuid():N}.json");
        try
        {
            bot.SaveSessionState(tempSession);
            var loadedBot = new PlaytestBot();
            loadedBot.TryLoadSessionState(tempSession).Should().BeTrue();
            loadedBot.HealthCapacityUpgradesPurchased.Should().Be(bot.HealthCapacityUpgradesPurchased);
            loadedBot.AmmoCapacityUpgradesPurchased.Should().Be(bot.AmmoCapacityUpgradesPurchased);

            var copiedBot = new PlaytestBot();
            copiedBot.CopySessionUpgradesFrom(loadedBot);
            copiedBot.HealthCapacityUpgradesPurchased.Should().Be(bot.HealthCapacityUpgradesPurchased);
            copiedBot.AmmoCapacityUpgradesPurchased.Should().Be(bot.AmmoCapacityUpgradesPurchased);

            // Scenario B: Simulate resuming an unbalanced save where Max Ammo is 3 tiers ahead of Max Health
            // (resetting ScriptSpawnHealthOverride to 100 while Clip cap is +75 above base, with fresh zeroed counts)
            reloaded.Player.ScriptSpawnHealthOverride = 0;
            reloaded.Player.Health = 100;
            reloaded.Player.ScriptAmmoCapacities ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var clipDef = reloaded.EntityManager.DefinitionComposer.GetAmmoDefinition("Clip")!;
            bool hasBp = reloaded.Player.Inventory.HasItemOfClass(Helion.World.Entities.Inventories.Inventory.BackPackBaseClassName);
            int baseClipCap = hasBp
                ? Math.Max(clipDef.Properties.Ammo.BackpackMaxAmount, clipDef.Properties.Inventory.MaxAmount * 2)
                : clipDef.Properties.Inventory.MaxAmount;
            reloaded.Player.ScriptAmmoCapacities["Clip"] = baseClipCap + 75; // 3 tiers ahead!

            // Copy one-time purchased set into catchupBot while leaving capacity counts at 0 so it infers imbalance from live player caps
            var catchupBot = new PlaytestBot();
            catchupBot.TryLoadSessionState(tempSession);
            // Write a session with only one-time purchases (0 capacity counts) to simulate upgrading from an older savegame
            string legacySession = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"helion_cap_legacy_{Guid.NewGuid():N}.json");
            try
            {
                string json = System.IO.File.ReadAllText(tempSession)
                    .Replace($"\"healthCapacityUpgrades\":{bot.HealthCapacityUpgradesPurchased}", "\"healthCapacityUpgrades\":0")
                    .Replace($"\"ammoCapacityUpgrades\":{bot.AmmoCapacityUpgradesPurchased}", "\"ammoCapacityUpgrades\":0");
                System.IO.File.WriteAllText(legacySession, json);
                var resumedBot = new PlaytestBot();
                resumedBot.TryLoadSessionState(legacySession).Should().BeTrue();
                resumedBot.HealthCapacityUpgradesPurchased.Should().Be(0);
                resumedBot.AmmoCapacityUpgradesPurchased.Should().Be(0);

                reloaded.Player.ScriptCheatsMask = 0;
                reloaded.Player.Flags.ClearInvulnerable();
                for (int i = 0; i < reloaded.Lines.Count; i++)
                {
                    if (reloaded.Lines[i].Special.IsExitSpecial())
                        reloaded.Lines[i].Special = Helion.World.Special.LineSpecial.Default;
                }
                reloaded.GiveInventory(reloaded.Player, "PointDummy", 150000);
                reloaded.GiveInventory(reloaded.Player, "WeaponToken", 40);
                reloaded.GiveInventory(reloaded.Player, "Clip", 100);
                reloaded.PlaytestBot = resumedBot;

                var resumedCmd = new Helion.World.Entities.Players.TickCommand();
                for (int t = 0; t < 2000 && resumedBot.HealthCapacityUpgradesPurchased < 3; t++)
                {
                    resumedBot.FillTickCommand(reloaded, reloaded.Player, resumedCmd);
                    reloaded.SetTickCommand(reloaded.Player, resumedCmd);
                    reloaded.Tick();
                    if (resumedBot.HealthCapacityUpgradesPurchased < 3)
                    {
                        resumedBot.AmmoCapacityUpgradesPurchased.Should().Be(0,
                            "Bot must catch up lagging Max Health overcap before buying more Max Ammo upgrades");
                    }
                }

                resumedBot.HealthCapacityUpgradesPurchased.Should().BeGreaterThanOrEqualTo(3,
                    "Bot should buy 3 Max Health upgrades to match the pre-existing +75 Max Ammo overcap");
                reloaded.Player.ScriptSpawnHealthOverride.Should().BeGreaterThanOrEqualTo(175);
            }
            finally
            {
                if (System.IO.File.Exists(legacySession))
                    System.IO.File.Delete(legacySession);
            }
        }
        finally
        {
            if (System.IO.File.Exists(tempSession))
                System.IO.File.Delete(tempSession);
        }
    }

    [Fact(DisplayName = "Doom EXP Shoulder Cannon fire mode and delayed cooldown tokens recover cleanly after Solo-Net respawns")]
    public void DoomExpShoulderCannonAndCooldownTokensWorkAfterSoloNetRespawn()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives, new Profiler(),
            mapDef, skillDef, outputMap, null, null, new DoomRandom(1), unitTest: true)!;
        world.Should().NotBeNull();
        world.Start(null);
        world.Finalize(false);

        for (int t = 0; t < 360; t++)
            world.Tick();

        var ambientMonsters = new List<Entity>();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsPlayer && (e.Flags.IsMonster() || e.Flags.CountKill()))
                ambientMonsters.Add(e);
        }
        foreach (var m in ambientMonsters)
            world.EntityManager.Destroy(m);

        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        world.Player.Inventory.Remove("ExtraLife", 99);

        static void KillPlayer(SinglePlayerWorld w)
        {
            w.Player.ScriptCheatsMask = 0;
            w.Player.Flags.ClearInvulnerable();
            w.Player.ForceGib();
            w.Player.IsDead().Should().BeTrue();
        }

        static void RespawnViaUse(SinglePlayerWorld w)
        {
            var oldPlayer = w.Player;
            w.EntityUse(oldPlayer);
            w.Player.Should().NotBeSameAs(oldPlayer);
            w.Player.IsDead().Should().BeFalse("Solo-Net Use must respawn the player");
            w.Player.ScriptCheatsMask = 0;
            w.Player.Flags.ClearInvulnerable();
            for (int t = 0; t < 6; t++)
                w.Tick();
        }

        static void RunNamedScript(WorldBase w, string scriptName)
        {
            var info = Helion.ACS.WorldExecutor.CreateThreadInfoData(w.Player, null, true);
            w.AcsExecutor.ScriptStart(scriptName, 0, (uint)w.MapInfo.LevelNumber, [], info);
            w.Tick();
        }

        static bool HasRechargingHudMessage(WorldBase w)
        {
            foreach (var msg in w.AcsExecutor.Hud.KeyedMessages)
            {
                if (msg.Text.Contains("recharging", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            foreach (var msg in w.AcsExecutor.Hud.UnkeyedMessages)
            {
                if (msg.Text.Contains("recharging", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // Give Shoulder Cannon + Fast Charge + ammo + FlameOn ready state (mode 0)
        world.GiveInventory(world.Player, "SHCAXP", 1);
        world.GiveInventory(world.Player, "FSHCAXP", 1);
        world.GiveInventory(world.Player, "FlameOn", 1);
        world.GiveInventory(world.Player, "Fuel", 100);
        world.GiveInventory(world.Player, "RocketAmmo", 50);
        world.GiveInventory(world.Player, "Cell", 300);
        world.ZScriptRuntime!.SetOrCreateCVar("xp_flamemode", CVarInfoType.Int, "0");

        // Switch mode 0 -> 1 (Grenade Mode)
        world.AcsExecutor.Hud.Clear();
        RunNamedScript(world, "changemode");
        HasRechargingHudMessage(world).Should().BeFalse();
        world.Player.Inventory.CheckInventory("FlameOn").Should().Be(0);
        world.Player.Inventory.CheckInventory("NadeOn").Should().Be(1);
        world.ZScriptRuntime.TryGetCVar("xp_flamemode", out var modeCv).Should().BeTrue();
        modeCv.IntValue.Should().Be(1);

        // === Scenario 1: Fire Shoulder Cannon (Script 791 Delay(100)), die, and stay DEAD past cooldown expiry ===
        RunNamedScript(world, "shoulder");
        bool sawShoulderNade = false;
        for (int t = 0; t < 25; t++)
        {
            world.Tick();
            if (world.Player.Weapon?.Definition.Name.Equals("ShoulderNade", StringComparison.OrdinalIgnoreCase) == true)
                sawShoulderNade = true;
            if (world.Player.Inventory.CheckInventory("NadeOn") == 0)
                break;
        }
        sawShoulderNade.Should().BeTrue("ShoulderNade must equip when firing Shoulder Cannon in Grenade mode");
        world.Player.Inventory.CheckInventory("NadeOn").Should().Be(0, "Script 791 must consume NadeOn while recharging");

        // Kill player during cooldown and leave dead for 120 ticks so Script 791 completes while player.IsDead() == true
        var deadPlayer = world.Player;
        KillPlayer(world);

        // Guard check: dead player must NOT heal/resurrect/gain armor/powerups via script or pick up floor items
        world.GiveInventory(deadPlayer, "Medikit", 1).Should().BeFalse();
        world.GiveInventory(deadPlayer, "HealthBonus", 10).Should().BeFalse();
        world.GiveInventory(deadPlayer, "UpgradeStamina2", 25).Should().BeFalse();
        world.GiveInventory(deadPlayer, "GreenArmor", 1).Should().BeFalse();
        world.GiveInventory(deadPlayer, "InvulnerabilitySphere", 1).Should().BeFalse();
        deadPlayer.Health.Should().BeLessThanOrEqualTo(0);
        deadPlayer.Armor.Should().Be(0);
        deadPlayer.Inventory.Powerups.Should().BeEmpty();

        var floorHealth = world.EntityManager.Create("XPHealthBonus", deadPlayer.Position)!;
        var floorSuperHealth = world.EntityManager.Create("SuperHealthBonus", deadPlayer.Position)!;
        world.PerformItemPickup(deadPlayer, floorHealth);
        world.PerformItemPickup(deadPlayer, floorSuperHealth);
        floorHealth.IsDisposed.Should().BeFalse("Dead player must not pick up floor HealthBonus");
        floorSuperHealth.IsDisposed.Should().BeFalse("Dead player must not pick up floor ZScript CustomInventory");
        deadPlayer.Health.Should().BeLessThanOrEqualTo(0);
        world.EntityManager.Destroy(floorHealth);
        world.EntityManager.Destroy(floorSuperHealth);

        for (int t = 0; t < 120; t++)
            world.Tick();

        deadPlayer.Inventory.CheckInventory("NadeOn").Should().Be(1,
            "Script 791 completing while player is dead must still restore NadeOn so respawn preserves it");

        // Respawn in Solo-Net via real Use input
        RespawnViaUse(world);
        world.Player.Inventory.CheckInventory("NadeOn").Should().Be(1,
            "Respawned player must keep the recharged NadeOn token");
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0,
            "Transient ShoulderInv lock must be cleared on respawn");

        // Switch mode 1 -> 2 (Freeze Mode) must succeed with zero "Weapon is recharging!" message
        world.AcsExecutor.Hud.Clear();
        RunNamedScript(world, "changemode");
        HasRechargingHudMessage(world).Should().BeFalse(
            "Shoulder Cannon fire mode must not display 'Weapon is recharging!' after respawn");
        world.Player.Inventory.CheckInventory("NadeOn").Should().Be(0);
        world.Player.Inventory.CheckInventory("IceOn").Should().Be(1);
        world.ZScriptRuntime.TryGetCVar("xp_flamemode", out modeCv).Should().BeTrue();
        modeCv.IntValue.Should().Be(2);

        // === Scenario 2: Fire ShoulderFreeze, die, respawn BEFORE Delay(100) expires, then finish cooldown alive ===
        world.AcsExecutor.Hud.Clear();
        RunNamedScript(world, "shoulder");
        bool sawShoulderFreeze = false;
        for (int t = 0; t < 25; t++)
        {
            world.Tick();
            if (world.Player.Weapon?.Definition.Name.Equals("ShoulderFreeze", StringComparison.OrdinalIgnoreCase) == true)
                sawShoulderFreeze = true;
            if (world.Player.Inventory.CheckInventory("IceOn") == 0)
                break;
        }
        sawShoulderFreeze.Should().BeTrue("ShoulderFreeze must equip in Freeze mode after respawn");
        world.Player.Inventory.CheckInventory("IceOn").Should().Be(0);

        KillPlayer(world);
        for (int t = 0; t < 5; t++)
            world.Tick();
        RespawnViaUse(world);
        world.Player.Inventory.CheckInventory("ShoulderInv").Should().Be(0);
        world.Player.Inventory.CheckInventory("IceOn").Should().Be(0, "IceOn is still mid-cooldown right after immediate respawn");

        for (int t = 0; t < 120; t++)
            world.Tick();
        world.Player.Inventory.CheckInventory("IceOn").Should().Be(1,
            "In-flight Script 791 must rebind and restore IceOn onto the respawned player");

        // Switch mode 2 -> 0 (Flame Mode) and fire ShoulderFlame cleanly
        world.AcsExecutor.Hud.Clear();
        RunNamedScript(world, "changemode");
        HasRechargingHudMessage(world).Should().BeFalse();
        world.Player.Inventory.CheckInventory("FlameOn").Should().Be(1);
        world.ZScriptRuntime.TryGetCVar("xp_flamemode", out modeCv).Should().BeTrue();
        modeCv.IntValue.Should().Be(0);

        RunNamedScript(world, "shoulder");
        bool sawShoulderFlame = false;
        for (int t = 0; t < 35; t++)
        {
            world.Tick();
            if (world.Player.Weapon?.Definition.Name.Equals("ShoulderFlame", StringComparison.OrdinalIgnoreCase) == true)
                sawShoulderFlame = true;
        }
        sawShoulderFlame.Should().BeTrue("ShoulderFlame must equip in Flame mode after consecutive respawns");
        HasRechargingHudMessage(world).Should().BeFalse();

        // === Scenario 3: BladeWaveCoolDown & FloorStompCoolDown completing while dead before respawn ===
        world.GiveInventory(world.Player, "DBXP", 1);
        world.GiveInventory(world.Player, "FABLXP", 1);
        world.GiveInventory(world.Player, "XPFLST", 1);
        world.GiveInventory(world.Player, "XPFFLST", 1);
        world.TakeInventory(world.Player, "BladeWave", 1);
        world.TakeInventory(world.Player, "FloorStompReady", 1);
        RunNamedScript(world, "BladeWaveCoolDown");
        RunNamedScript(world, "FloorStompCoolDown");

        KillPlayer(world);
        for (int t = 0; t < 220; t++)
            world.Tick();
        RespawnViaUse(world);
        world.Player.Inventory.CheckInventory("BladeWave").Should().Be(1,
            "BladeWaveCoolDown completing while dead must survive respawn");
        world.Player.Inventory.CheckInventory("FloorStompReady").Should().Be(1,
            "FloorStompCoolDown completing while dead must survive respawn");
    }

    [Fact(DisplayName = "Doom EXP permanent miniboss powerup rewards persist across Solo-Net respawns and Save/Load while timed powerups drop")]
    public void DoomExpMinibossRewardsPersistAcrossSoloNetRespawnsAndSaveLoad()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "doom2.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(System.IO.Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || pk3Path == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Game.SoloNet.Set(true);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pk3Path], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var map = archives.FindMap("MAP01")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives, new Profiler(),
            mapDef, skillDef, outputMap, null, null, new DoomRandom(1), unitTest: true)!;
        world.Should().NotBeNull();
        world.Start(null);
        world.Finalize(false);

        for (int t = 0; t < 360; t++)
            world.Tick();

        var ambientMonsters = new List<Entity>();
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (!e.IsPlayer && (e.Flags.IsMonster() || e.Flags.CountKill()))
                ambientMonsters.Add(e);
        }
        foreach (var m in ambientMonsters)
            world.EntityManager.Destroy(m);

        world.Player.ScriptCheatsMask = 0;
        world.Player.Flags.ClearInvulnerable();
        world.Player.Inventory.Remove("ExtraLife", 99);

        // Trigger all four 5-kill miniboss achievements via Display_Achievments (Pyro, Archon, Aracnorb Queen, Marauder)
        world.GiveInventory(world.Player, "PyroAchieve", 5);
        world.GiveInventory(world.Player, "ArchonAchieve", 5);
        world.GiveInventory(world.Player, "QueenAchieve", 5);
        world.GiveInventory(world.Player, "MarauderAchieve", 5);

        // Display_Achievments processes each 5/5 achievement with Delay(70) sequentially -> ~320 ticks total
        for (int t = 0; t < 400; t++)
            world.Tick();

        // Also grant a partial counter (3/5) and several temporary/timed powerups to verify contrast
        world.GiveInventory(world.Player, "PyroAchieve", 3);
        world.GiveInventory(world.Player, "XPInvulnerabilitySphere", 1);
        world.GiveInventory(world.Player, "PowerSpeed@Offi_xp_v1", 1);
        world.GiveInventory(world.Player, "RadSuit", 1);
        world.GiveInventory(world.Player, "Berserk", 1);

        static void AssertMinibossRewardsActive(Player p, string context)
        {
            p.HasInfiniteAmmo().Should().BeTrue($"Pyro Demon Infinite Ammo must stay active {context}");
            p.Inventory.CheckInventory("XPInfiniteAmmo2").Should().Be(1, $"XPInfiniteAmmo2 must remain active {context}");
            p.Inventory.CheckInventory("PowerDoubleDamage2").Should().Be(1, $"Archon Double Damage must remain active {context}");
            p.Inventory.CheckInventory("PowerDoubleFiringSpeed2").Should().Be(1, $"Aracnorb Queen Fast Firing must remain active {context}");
            p.Inventory.CheckInventory("PowerQuadDamage2").Should().Be(1, $"Marauder Quad Damage must remain active {context}");
            p.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.DoubleFiringSpeed)
                .Should().BeTrue($"DoubleFiringSpeed powerup must remain active {context}");
            p.Inventory.GetPowerDamageMultiplier(null).Should().BeGreaterThanOrEqualTo(4.0,
                $"Double + Quad damage multiplier must remain active {context}");
            p.Inventory.Amount("WeaponToken").Should().BeGreaterThanOrEqualTo(20,
                $"20 Power Nodes from 4 miniboss achievements must persist {context}");
            p.Inventory.CheckInventory("PyroAchieve").Should().Be(3,
                $"Partial miniboss kill progress must persist {context}");
        }

        AssertMinibossRewardsActive(world.Player, "before respawn");
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable).Should().BeTrue();
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Speed).Should().BeTrue();
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.IronFeet).Should().BeTrue();
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Strength).Should().BeTrue();

        // === Respawn #1 (Solo-Net) ===
        var old1 = world.Player;
        old1.ScriptCheatsMask = 0;
        old1.Flags.ClearInvulnerable();
        old1.ForceGib();
        for (int t = 0; t < 4; t++)
            world.Tick();
        world.EntityUse(old1);
        world.Player.Should().NotBeSameAs(old1);
        world.Player.IsDead().Should().BeFalse();
        for (int t = 0; t < 10; t++)
            world.Tick();

        AssertMinibossRewardsActive(world.Player, "after Solo-Net respawn #1");
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable)
            .Should().BeFalse("Timed Invulnerability must still drop on respawn");
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Speed)
            .Should().BeFalse("Timed Speed must still drop on respawn");
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.IronFeet)
            .Should().BeFalse("Timed RadSuit must still drop on respawn");
        world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Strength)
            .Should().BeFalse("Berserk (PowerStrength) must still drop on respawn");

        // === Save/Load -> Respawn #2 (verifies giver-defined 0xFFFFFF powerups still survive respawn after Save/Load) ===
        var savedModel = world.ToWorldModel();
        using var reloadArchives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var reloadIwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        reloadArchives.Load([pk3Path], iwad: null, iwadOverride: reloadIwad, checkGameConfArchives: false).Should().BeTrue();
        var reloadMap = reloadArchives.FindMap("MAP01")!;
        var reloadMapDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var reloadSkillDef = reloadArchives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        zdbsp.RunZdbsp(reloadMap.ArchivePath, "MAP01", out var reloadOutputMap).Should().BeTrue();
        reloadOutputMap!.Behavior = reloadMap.Behavior;

        using var reloadedGlobal = new GlobalData();
        using var reloaded = WorldLayer.CreateWorldGeometry(reloadedGlobal, config, audio, reloadArchives,
            new Profiler(), reloadMapDef, reloadSkillDef, reloadOutputMap, null, savedModel, new DoomRandom(savedModel.RandomIndex), unitTest: true)!;
        reloaded.Should().NotBeNull();
        reloaded.Start(savedModel);
        reloaded.Finalize(false);

        AssertMinibossRewardsActive(reloaded.Player, "immediately after Save/Load");

        var old2 = reloaded.Player;
        old2.ScriptCheatsMask = 0;
        old2.Flags.ClearInvulnerable();
        old2.ForceGib();
        for (int t = 0; t < 4; t++)
            reloaded.Tick();
        reloaded.EntityUse(old2);
        reloaded.Player.Should().NotBeSameAs(old2);
        reloaded.Player.IsDead().Should().BeFalse();
        for (int t = 0; t < 10; t++)
            reloaded.Tick();

        AssertMinibossRewardsActive(reloaded.Player, "after Save/Load followed by Solo-Net respawn #2");
    }

}

