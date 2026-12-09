using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Geometry.Vectors;
using Helion.Layer.Worlds;
using Helion.Maps.Bsp.Zdbsp;
using Helion.Maps.Shared;
using Helion.Resources;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Definitions.Animdefs;
using Helion.Resources.Definitions.Zdoom;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Util;
using Helion.Util.Extensions;
using Helion.Util.Loggers;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler;
using Helion.ZScript.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class VoxelDoomCompatibilityTests(ITestOutputHelper output)
{
    private sealed class CapturingScreenDrawer : IZScriptScreenDrawer
    {
        private bool m_hasClip;
        private int m_cx, m_cy, m_cw, m_ch;
        public int Width => 1280;
        public int Height => 720;
        public int DrawTextureCalls { get; private set; }
        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height) { }
        public void DrawText(string fontName, int translationColor, double x, double y, string text) { }
        public void DrawTexture(int textureIndex, double x, double y) => DrawTextureCalls++;
        public void DrawTexture(int textureIndex, double x, double y, in ZScriptDrawOptions options) => DrawTextureCalls++;
        public void SetClipRect(int x, int y, int width, int height) { m_hasClip = true; m_cx = x; m_cy = y; m_cw = width; m_ch = height; }
        public void ClearClipRect() => m_hasClip = false;
        public void GetClipRect(out int x, out int y, out int width, out int height)
        {
            if (m_hasClip) { x = m_cx; y = m_cy; width = m_cw; height = m_ch; }
            else { x = 0; y = 0; width = Width; height = Height; }
        }
    }

    [Fact(DisplayName = "ANIMDEFS CanvasTexture parses dimensions and optional fit/worldpanning without errors")]
    public void AnimdefsCanvasTextureParsesCleanly()
    {
        var animdefs = new AnimatedDefinitions();
        animdefs.Parse("""
            CanvasTexture "CanvasTextures/fParallaxEnabled.canvastexture" 4 4
            CanvasTexture "CanvasTextures/Fitted.canvastexture" 128 64 fit 64 32 worldpanning
            """);

        animdefs.CanvasTextures.Should().HaveCount(2);
        animdefs.CanvasTextures[0].Name.Should().Be("CanvasTextures/fParallaxEnabled.canvastexture");
        animdefs.CanvasTextures[0].Width.Should().Be(4);
        animdefs.CanvasTextures[0].Height.Should().Be(4);
        animdefs.CanvasTextures[0].FitWidth.Should().BeNull();
        animdefs.CanvasTextures[0].WorldPanning.Should().BeFalse();

        animdefs.CanvasTextures[1].Name.Should().Be("CanvasTextures/Fitted.canvastexture");
        animdefs.CanvasTextures[1].Width.Should().Be(128);
        animdefs.CanvasTextures[1].Height.Should().Be(64);
        animdefs.CanvasTextures[1].FitWidth.Should().Be(64);
        animdefs.CanvasTextures[1].FitHeight.Should().Be(32);
        animdefs.CanvasTextures[1].WorldPanning.Should().BeTrue();
    }

    [Fact(DisplayName = "ZScript VoxelDoom API bindings (Canvas, Wads, SphericalCoords, NextLowestFloorAt, Vec3Offset, GetRenderStyle, GetClipRect, OptionFont, ThrowAbortException) work cleanly")]
    public void ZScriptVoxelDoomApiBindingsWorkAtRuntime()
    {
        using var world = WorldAllocator.LoadMap("Resources/box.zip", "box.WAD", "MAP01", Guid.NewGuid().ToString(),
            _ => { }, IWadType.Doom2, cacheWorld: false);
        world.ArchiveCollection.Definitions.Animdefs.Parse("""
            CanvasTexture "CanvasTextures/fParallaxEnabled.canvastexture" 4 4
            """);

        string script = """
            version "4.11.3"
            class VoxProbeHandler : EventHandler
            {
                ui Canvas cvtx;
                int lastStyle;
                bool localOk;
                double sphYaw;
                double sphPitch;
                double sphDist;
                double floorZ;
                double ceilZ;
                int lumpFound;
                int lumpMissing;
                ui int clipX;
                ui int clipY;
                ui int clipW;
                ui int clipH;
                double offZ;
                ui bool fontOk;
                ui bool canvasOk;

                void RunPlayChecks(Actor pmo)
                {
                    pmo.A_SetRenderStyle(0.5, STYLE_Shadow);
                    lastStyle = pmo.GetRenderStyle();
                    localOk = pmo.CheckLocalView();

                    Vector3 o = pmo.Vec3Offset(1.0, 2.0, 41.0);
                    offZ = o.Z - pmo.Pos.Z;

                    // From (0,0,0) looking East (0 deg), target at (0,100,0) is North (+90 deg):
                    // Angle - sCoords.X must equal +90 deg -> sCoords.X = -90 deg, dist = 100.
                    Vector3 sc = LevelLocals.SphericalCoords((0, 0, 0), (0, 100, 0), (0, 0));
                    sphYaw = sc.X;
                    sphPitch = sc.Y;
                    sphDist = sc.Z;

                    Sector fs, cs;
                    F3DFloor f3d, c3d;
                    double fh, ch;
                    [fh, fs, f3d] = pmo.CurSector.NextLowestFloorAt(pmo.Pos.X, pmo.Pos.Y, pmo.Pos.Z + 0.001);
                    [ch, cs, c3d] = pmo.CurSector.NextHighestCeilingAt(pmo.Pos.X, pmo.Pos.Y, pmo.Pos.Z - 0.001, pmo.Pos.Z + pmo.Height - 0.001);
                    floorZ = fh;
                    ceilZ = ch;

                    lumpFound = Wads.FindLump("MAP01");
                    lumpMissing = Wads.FindLump("DEFINITELY_NOT_SIGILTEX_XYZ");
                }

                override void RenderOverlay(RenderEvent e)
                {
                    if (!cvtx)
                        cvtx = TexMan.GetCanvas("CanvasTextures/fParallaxEnabled.canvastexture");
                    if (!cvtx)
                        ThrowAbortException("Missing canvas!");
                    cvtx.Clear(0, 0, 4, 4, Color(255, 255, 255));
                    canvasOk = (cvtx.GetWidth() == 4 && cvtx.GetHeight() == 4);

                    Screen.SetClipRect(10, 20, 300, 200);
                    int cx, cy, cw, ch;
                    [cx, cy, cw, ch] = Screen.GetClipRect();
                    clipX = cx; clipY = cy; clipW = cw; clipH = ch;
                    Screen.ClearClipRect();

                    Font f = OptionMenu.OptionFont();
                    fontOk = (f != null);
                }

                static void TriggerAbort()
                {
                    ThrowAbortException("Test abort %d", 42);
                }
            }
            """;

        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(script, "voxprobe.zc");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));
        prog.Diagnostics.Should().BeEmpty(string.Join("\n", prog.Diagnostics));

        var runtime = new ZScriptWorldRuntime(world, prog);
        var handler = runtime.Events.RegisterHandler("VoxProbeHandler")!;
        handler.Should().NotBeNull();

        var runPlay = handler.Class.FindMethod("RunPlayChecks")!;
        var playerObj = runtime.GetOrWrapEntity(world.Player)!;
        runtime.Vm.InvokeMethod(runPlay, handler, [ZScriptValue.FromRef(playerObj)]);

        var drawer = new CapturingScreenDrawer();
        runtime.RenderOverlay(drawer, new ZScriptVec3(), 0, 0, 0, 0, world.Player);

        int GetInt(string field) => handler.GetScriptField(handler.Class.FindField(field)!).AsInt();
        double GetDouble(string field) => handler.GetScriptField(handler.Class.FindField(field)!).AsDouble();
        bool GetBool(string field) => handler.GetScriptField(handler.Class.FindField(field)!).AsBool();

        GetInt("lastStyle").Should().Be(prog.GlobalConstants["STYLE_Shadow"].AsInt());
        GetBool("localOk").Should().BeTrue();
        GetDouble("offZ").Should().BeApproximately(41.0, 1e-6);
        GetDouble("sphYaw").Should().BeApproximately(-90.0, 1e-6);
        GetDouble("sphPitch").Should().BeApproximately(0.0, 1e-6);
        GetDouble("sphDist").Should().BeApproximately(100.0, 1e-6);
        GetDouble("floorZ").Should().BeApproximately(world.Player.Sector.Floor.Z, 1e-6);
        GetDouble("ceilZ").Should().BeApproximately(world.Player.Sector.Ceiling.Z, 1e-6);
        GetInt("lumpFound").Should().BeGreaterThanOrEqualTo(0);
        GetInt("lumpMissing").Should().Be(-1);
        GetBool("canvasOk").Should().BeTrue();
        GetInt("clipX").Should().Be(10);
        GetInt("clipY").Should().Be(20);
        GetInt("clipW").Should().Be(300);
        GetInt("clipH").Should().Be(200);
        GetBool("fontOk").Should().BeTrue();

        var triggerAbort = handler.Class.FindMethod("TriggerAbort")!;
        Action act = () => runtime.Vm.InvokeMethod(triggerAbort, null, ReadOnlySpan<ZScriptValue>.Empty);
        act.Should().Throw<ZScriptVmAbortException>().WithMessage("*Test abort 42*");
    }

    [Fact(DisplayName = "VoxelDoom 2.4 + DoomXP Voxels Addon + Cosmogenesis + Doom EXP load, compile, and tick cleanly")]
    public void VoxelDoomAndDoomExpStackLoadsAndTicksCleanly()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? voxelDoomPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "VoxelDoom_v2.4.pk3"));
        string? doomXpVoxelsPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "DoomXP_Voxels_Addon_v1.1.pk3"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        string? doomExpPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));

        if (doom2Path == null || voxelDoomPath == null)
            return;

        var files = new List<string> { voxelDoomPath };
        if (doomXpVoxelsPath != null) files.Add(doomXpVoxelsPath);
        if (cosmoPath != null) files.Add(cosmoPath);
        if (doomExpPath != null) files.Add(doomExpPath);

        var logs = new List<(MessageLevel Level, string Message)>();
        void OnLog(object? sender, MessageLogEvent e) => logs.Add((e.Level, e.Message));
        HelionLog.Message += OnLog;

        try
        {
            var config = WorldAllocator.CreateConfig();
            using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
            var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
            {
                ArchiveType = ArchiveType.IWAD,
                IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
            };
            archiveCollection.Load(files, iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false);

            var zsProg = archiveCollection.Definitions.ZScriptProgram;
            output.WriteLine($"ZScript diagnostics: {zsProg?.Diagnostics.Count ?? 0}");
            if (zsProg != null)
            {
                foreach (var d in zsProg.Diagnostics)
                    output.WriteLine($"  ZS: {d}");
            }

            output.WriteLine($"HelionLog warnings/errors during load: {logs.Count(l => l.Level >= MessageLevel.Warning)}");
            foreach (var l in logs.Where(l => l.Level >= MessageLevel.Warning))
                output.WriteLine($"  LOG[{l.Level}]: {l.Message}");

            var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
            var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Medium)!;
            var map = archiveCollection.FindMap("MAP01")!;
            if (!string.IsNullOrEmpty(map.ArchivePath))
            {
                var zdbsp = new Zdbsp();
                if (zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var builtMap) && builtMap != null)
                {
                    builtMap.Behavior = map.Behavior;
                    map = builtMap;
                }
            }

            var profiler = new Profiler();
            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                profiler, mapDef, skillDef, map, null, null, new DoomRandom(), unitTest: true)!;
            world.Should().NotBeNull();
            world.Start(null);
            world.Finalize(false);

            int preTickLogs = logs.Count;
            var drawer = new CapturingScreenDrawer();
            for (int i = 0; i < 70; i++)
            {
                world.Tick();
                world.ZScriptRuntime?.RenderOverlay(drawer, new ZScriptVec3(world.Player.Position.X, world.Player.Position.Y, world.Player.Position.Z), 0, 0, 0, 0, world.Player);
            }

            var runtimeIssues = logs.Skip(preTickLogs).Where(l => l.Level >= MessageLevel.Warning).ToList();
            output.WriteLine($"Runtime warnings/errors (70 ticks + RenderOverlay): {runtimeIssues.Count}");
            foreach (var l in runtimeIssues)
                output.WriteLine($"  RUN[{l.Level}]: {l.Message}");

            output.WriteLine($"Loaded voxels: {archiveCollection.Voxels.Voxels.Count}");
            output.WriteLine($"CanvasTextures parsed: {archiveCollection.Definitions.Animdefs.CanvasTextures.Count}");

            archiveCollection.Definitions.Animdefs.CanvasTextures.Should().Contain(c =>
                c.Name.Equals("CanvasTextures/fParallaxEnabled.canvastexture", StringComparison.OrdinalIgnoreCase));
            zsProg!.HasErrors.Should().BeFalse(string.Join("\n", zsProg.Diagnostics));
            zsProg.Diagnostics.Should().BeEmpty(string.Join("\n", zsProg.Diagnostics));
            logs.Where(l => l.Level >= MessageLevel.Warning).Should().BeEmpty();
        }
        finally
        {
            HelionLog.Message -= OnLog;
        }
    }

    [Fact(DisplayName = "WorldLoaded uses raised one-time VM instruction budget and Wads.FindLump caches repeated lookups")]
    public void ZScriptWorldLoadedBudgetAndCachedWadsFindLump()
    {
        using var world = WorldAllocator.LoadMap("Resources/box.zip", "box.WAD", "MAP01", Guid.NewGuid().ToString(),
            _ => { }, IWadType.Doom2, cacheWorld: false);

        string script = """
            version "4.11.3"
            class LargeMapLoadedHandler : EventHandler
            {
                int iterations;
                int firstFound;
                int secondFound;
                int firstMissing;
                int secondMissing;
                int firstFullFound;
                int secondFullFound;

                override void WorldLoaded(WorldEvent e)
                {
                    // Exceeds DefaultInstructionLimit (2,000,000) to simulate scanning ~50k linedefs on huge maps
                    int sum = 0;
                    for (int i = 0; i < 600000; i++)
                        sum++;
                    iterations = sum;

                    firstFound = Wads.FindLump("MAP01");
                    secondFound = Wads.FindLump("MAP01");
                    firstMissing = Wads.FindLump("SIGILTEX_NOT_PRESENT_TEST");
                    secondMissing = Wads.FindLump("SIGILTEX_NOT_PRESENT_TEST");
                    firstFullFound = Wads.FindLumpFullName("MAP01");
                    secondFullFound = Wads.FindLumpFullName("MAP01");
                }
            }
            """;

        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(script, "large_map_loaded.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var logs = new List<(MessageLevel Level, string Message)>();
        void OnLog(object? sender, MessageLogEvent e) => logs.Add((e.Level, e.Message));
        HelionLog.Message += OnLog;
        try
        {
            var runtime = new ZScriptWorldRuntime(world, prog);
            var handler = runtime.Events.RegisterHandler("LargeMapLoadedHandler")!;
            handler.Should().NotBeNull();
            runtime.Events.OnWorldLoaded(false);

            runtime.Vm.InstructionLimit.Should().Be(ZScriptVm.DefaultInstructionLimit,
                "WorldLoaded must restore the default per-tick instruction limit after completing");
            logs.Where(l => l.Level >= MessageLevel.Warning).Should().BeEmpty();

            int GetInt(string field) => handler.GetScriptField(handler.Class.FindField(field)!).AsInt();
            GetInt("iterations").Should().Be(600000);
            int found1 = GetInt("firstFound");
            int found2 = GetInt("secondFound");
            found1.Should().BeGreaterThanOrEqualTo(0);
            found2.Should().Be(found1);
            GetInt("firstMissing").Should().Be(-1);
            GetInt("secondMissing").Should().Be(-1);
            GetInt("firstFullFound").Should().Be(GetInt("secondFullFound"));
        }
        finally
        {
            HelionLog.Message -= OnLog;
        }
    }

    [Fact(DisplayName = "PK3 materials/shaders/models stay isolated from flats/walls and GLDEFS captures parallax toggle canvas")]
    public void MaterialNamespaceIsolationAndGldefsParallaxToggleCanvas()
    {
        string tempPk3 = Path.Combine(Path.GetTempPath(), $"helion_mat_iso_{Guid.NewGuid():N}.pk3");
        try
        {
            using (var zip = ZipFile.Open(tempPk3, ZipArchiveMode.Create))
            {
                static void AddText(ZipArchive z, string path, string text)
                {
                    var e = z.CreateEntry(path);
                    using var sw = new StreamWriter(e.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    sw.Write(text);
                }

                AddText(zip, "flats/LAVA1.raw", "REAL_LAVA_FLAT");
                AddText(zip, "materials/heightTex/flats/LAVA1.png", "HEIGHTMAP_LAVA");
                AddText(zip, "materials/heightTex/walls/BIGDOOR1.png", "HEIGHTMAP_BIGDOOR1");
                AddText(zip, "materials/brightmaps/PLAYA1.png", "BRIGHTMAP_PLAYA1");
                AddText(zip, "shaders/CheelloVoxelShader.fp", "void main() {}");
                AddText(zip, "models/prop/SKIN1.png", "MODEL_SKIN");
                AddText(zip, "GLDEFS.txt", """
                    material texture "LAVA1"
                    {
                        shader "shaders/CheelloVoxelShader.fp"
                        texture fParallaxEnabled "CanvasTextures/fParallaxEnabled.canvastexture"
                        texture heightTex "materials/heightTex/flats/LAVA1.png"
                    }
                    material texture "BIGDOOR1"
                    {
                        shader "shaders/CheelloVoxelShader.fp"
                        texture fParallaxEnabled "CanvasTextures/fParallaxEnabled.canvastexture"
                        texture heightTex "materials/heightTex/walls/BIGDOOR1.png"
                    }
                    """);
            }

            using var pk3 = new PK3(new EntryPath(tempPk3), new IndexGenerator());
            var flatLava = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("flats/LAVA1.raw"));
            var matLava = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("materials/heightTex/flats/LAVA1.png"));
            var matDoor = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("materials/heightTex/walls/BIGDOOR1.png"));
            var matBm = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("materials/brightmaps/PLAYA1.png"));
            var shaderEntry = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("shaders/CheelloVoxelShader.fp"));
            var modelEntry = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("models/prop/SKIN1.png"));
            var gldefsEntry = pk3.Entries.Single(e => e.Path.FullPath.EqualsIgnoreCase("GLDEFS.txt"));

            flatLava.Namespace.Should().Be(ResourceNamespace.Flats);
            matLava.Namespace.Should().Be(ResourceNamespace.Materials);
            matDoor.Namespace.Should().Be(ResourceNamespace.Materials);
            matBm.Namespace.Should().Be(ResourceNamespace.Brightmaps, "brightmaps under materials/ must stay in Brightmaps");
            shaderEntry.Namespace.Should().Be(ResourceNamespace.Materials);
            modelEntry.Namespace.Should().Be(ResourceNamespace.Materials);

            var entries = new ArchiveCollectionEntries();
            entries.Track(flatLava);
            entries.Track(matLava);
            entries.Track(matDoor);
            entries.Track(shaderEntry);
            entries.Track(modelEntry);

            entries.FindByNamespace("LAVA1", ResourceNamespace.Flats).Should().BeSameAs(flatLava,
                "heightmaps in materials/ must never overwrite real flats");
            entries.FindByNamespace("BIGDOOR1", ResourceNamespace.Textures).Should().BeNull(
                "heightmaps in materials/ must never shadow TEXTURE1 wall textures via the name fallback table");
            entries.FindByName("BIGDOOR1").Should().BeNull();
            entries.FindByPath("materials/heightTex/flats/LAVA1.png").Should().BeSameAs(matLava);
            entries.FindByPath("materials/heightTex/walls/BIGDOOR1.png").Should().BeSameAs(matDoor);

            var gldefs = new GldefsDefinition();
            gldefs.Parse(gldefsEntry, IWadBaseType.Doom2);
            gldefs.HasParallaxMaterials.Should().BeTrue();
            gldefs.ParallaxToggleCanvasPath.Should().Be("CanvasTextures/fParallaxEnabled.canvastexture");
            gldefs.FindParallaxMaterial("LAVA1", ResourceNamespace.Flats)?.HeightmapPath
                .Should().Be("materials/heightTex/flats/LAVA1.png");
            gldefs.FindParallaxMaterial("BIGDOOR1", ResourceNamespace.Textures)?.HeightmapPath
                .Should().Be("materials/heightTex/walls/BIGDOOR1.png");
        }
        finally
        {
            if (File.Exists(tempPk3))
                File.Delete(tempPk3);
        }
    }

    [Fact(DisplayName = "ZScript Canvas.Clear updates red channel, CHF_NODIRECTIONTURN preserves angle, and #### preserves ScriptSpriteIndex")]
    public void ZScriptCanvasToggleChaseFlagsAndKeepSpriteWork()
    {
        using var world = WorldAllocator.LoadMap("Resources/box.zip", "box.WAD", "MAP01", Guid.NewGuid().ToString(),
            _ => { }, IWadType.Doom2, cacheWorld: false);
        world.ArchiveCollection.Definitions.Animdefs.Parse("""
            CanvasTexture "CanvasTextures/fParallaxEnabled.canvastexture" 4 4
            """);

        string script = """
            version "4.11.3"
            class ParallaxAndChaseProbe : EventHandler
            {
                ui Canvas cvtx;
                ui bool enableFlag;

                override void RenderOverlay(RenderEvent e)
                {
                    if (!cvtx)
                        cvtx = TexMan.GetCanvas("CanvasTextures/fParallaxEnabled.canvastexture");
                    Color c = enableFlag ? Color(255, 255, 255) : Color(0, 0, 0);
                    cvtx.Clear(0, 0, 4, 4, c);
                }

                static int GetChfNoDirTurn() { return CHF_NODIRECTIONTURN; }
                static int GetChfDontMove() { return CHF_DONTMOVE; }

                static void CallChaseNoTurn(Actor a)
                {
                    a.A_Chase('Melee', 'Missile', CHF_NODIRECTIONTURN | CHF_DONTMOVE);
                }

                static void CallChaseAllowTurn(Actor a)
                {
                    a.A_Chase('Melee', 'Missile', CHF_DONTMOVE);
                }
            }
            """;

        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(script, "probe_fixes.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var runtime = new ZScriptWorldRuntime(world, prog);
        var handler = runtime.Events.RegisterHandler("ParallaxAndChaseProbe")!;
        handler.Should().NotBeNull();

        // 1. CHF_* bitmask values
        int chfNoDir = runtime.Vm.InvokeMethod(handler.Class.FindMethod("GetChfNoDirTurn")!, null, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
        int chfDontMove = runtime.Vm.InvokeMethod(handler.Class.FindMethod("GetChfDontMove")!, null, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
        chfNoDir.Should().Be(64);
        chfDontMove.Should().Be(16);

        // 2. Canvas red-channel toggle
        const string canvasName = "CanvasTextures/fParallaxEnabled.canvastexture";
        runtime.TryGetCanvasClearRedChannel(canvasName, out _).Should().BeFalse("canvas has not been cleared yet");
        var enableField = handler.Class.FindField("enableFlag")!;
        var drawer = new CapturingScreenDrawer();

        handler.SetScriptField(enableField, ZScriptValue.FromBool(true));
        runtime.RenderOverlay(drawer, new ZScriptVec3(), 0, 0, 0, 0, world.Player);
        runtime.TryGetCanvasClearRedChannel(canvasName, out byte redOn).Should().BeTrue();
        redOn.Should().Be(255);

        handler.SetScriptField(enableField, ZScriptValue.FromBool(false));
        runtime.RenderOverlay(drawer, new ZScriptVec3(), 0, 0, 0, 0, world.Player);
        runtime.TryGetCanvasClearRedChannel(canvasName, out byte redOff).Should().BeTrue();
        redOff.Should().Be(0);

        // 3. A_Chase with CHF_NODIRECTIONTURN does NOT snap angle, while without it DOES turn toward movedir
        var zombie = GameActions.CreateEntity(world, "ZombieMan", new Vec3D(128, 0, 0));
        zombie.SetTarget(world.Player);
        zombie.SetMoveDirection(Entity.MoveDir.North); // 90 deg
        double initialAngle = MathHelper.ToRadians(9.0);
        zombie.AngleRadians = initialAngle;
        zombie.PrevAngleRadians = initialAngle;
        var zombieObj = runtime.GetOrWrapEntity(zombie)!;

        runtime.Vm.InvokeMethod(handler.Class.FindMethod("CallChaseNoTurn")!, null, [ZScriptValue.FromRef(zombieObj)]);
        (zombie.AngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(9.0, 1e-4,
            "CHF_NODIRECTIONTURN must suppress TurnTowardsMovementDirection in A_Chase");

        runtime.Vm.InvokeMethod(handler.Class.FindMethod("CallChaseAllowTurn")!, null, [ZScriptValue.FromRef(zombieObj)]);
        (zombie.AngleRadians * ZScriptMath.RadToDeg).Should().BeApproximately(45.0, 1e-4,
            "Without CHF_NODIRECTIONTURN, A_Chase snaps/turns in 45-degree increments toward MoveDir.North");

        // 4. KeepSprite (####) preserves an already-set ScriptSpriteIndex across consecutive #### frames
        var frameTable = world.ArchiveCollection.EntityFrameTable;
        var frames = frameTable.Frames;
        int keepFrameIdx = frames.Count;
        var keepFrameA = new EntityFrame(frameTable, "####", 1, 8, EntityFrameProperties.Default, null, keepFrameIdx + 1, "TEST")
        {
            MasterFrameIndex = keepFrameIdx,
            KeepSprite = true
        };
        var keepFrameB = new EntityFrame(frameTable, "####", 2, 6, EntityFrameProperties.Default, null, keepFrameIdx + 1, "TEST")
        {
            MasterFrameIndex = keepFrameIdx + 1,
            KeepSprite = true
        };
        frames.Add(keepFrameA);
        frames.Add(keepFrameB);
        try
        {
            int customSpriteIdx = frameTable.GetSpriteIndex("TROO");
            zombie.ScriptSpriteIndex = customSpriteIdx;
            zombie.FrameState.SetFrameIndex(zombie, keepFrameIdx);
            zombie.ScriptSpriteIndex.Should().Be(customSpriteIdx, "first #### frame must preserve existing ScriptSpriteIndex");
            zombie.FrameState.SetFrameIndex(zombie, keepFrameIdx + 1);
            zombie.ScriptSpriteIndex.Should().Be(customSpriteIdx, "consecutive #### frames must preserve ScriptSpriteIndex");
        }
        finally
        {
            frames.RemoveRange(keepFrameIdx, 2);
        }
    }

    [Fact(DisplayName = "VoxelDoom menu settings (smooth rotation, rocket explosion voxel, parallax toggle) and Cosmogenesis flats all work")]
    public void VoxelDoomMenuSettingsAndCosmogenesisFlatsWork()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? voxelDoomPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "VoxelDoom_v2.4.pk3"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));

        if (doom2Path == null || voxelDoomPath == null)
            return;

        var files = new List<string> { voxelDoomPath };
        if (cosmoPath != null) files.Add(cosmoPath);

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load(files, iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false);

        // 1. Cosmogenesis / Doom 2 damaging floors & walls must NOT be overwritten by VoxelDoom heightmaps
        foreach (string flatName in new[] { "LAVA1", "SLIME01", "BLOOD1", "NUKAGE1", "FWATER1" })
        {
            var flatEntry = archiveCollection.Entries.FindByNamespace(flatName, ResourceNamespace.Flats);
            flatEntry.Should().NotBeNull();
            flatEntry!.Parent.FullPath.Should().EndWith("doom2.wad",
                $"{flatName} must resolve to the real Doom 2 flat, not VoxelDoom's materials/ heightmap");
        }

        archiveCollection.Entries.FindByNamespace("BIGDOOR1", ResourceNamespace.Textures).Should().BeNull(
            "BIGDOOR1 heightmap must not shadow Doom 2 TEXTURE1 BIGDOOR1");
        archiveCollection.Definitions.Textures.Get("BIGDOOR1", ResourceNamespace.Textures).Should().NotBeNull();

        // Heightmaps themselves remain loadable by full path in true color for parallax rendering
        var lavaHeightmap = archiveCollection.ImageRetriever.GetByFullPath("materials/heightTex/flats/LAVA1.png", ResourceNamespace.Undefined);
        lavaHeightmap.Should().NotBeNull();
        var doorHeightmap = archiveCollection.ImageRetriever.GetByFullPath("materials/heightTex/walls/BIGDOOR1.png", ResourceNamespace.Undefined);
        doorHeightmap.Should().NotBeNull();

        var gldefs = archiveCollection.Definitions.GldefsDefinition;
        gldefs.HasParallaxMaterials.Should().BeTrue();
        gldefs.ParallaxToggleCanvasPath.Should().Be("CanvasTextures/fParallaxEnabled.canvastexture");

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Medium)!;
        var map = archiveCollection.FindMap("MAP01")!;
        if (!string.IsNullOrEmpty(map.ArchivePath))
        {
            var zdbsp = new Zdbsp();
            if (zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var builtMap) && builtMap != null)
            {
                builtMap.Behavior = map.Behavior;
                map = builtMap;
            }
        }

        var profiler = new Profiler();
        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            profiler, mapDef, skillDef, map, null, null, new DoomRandom(), unitTest: true)!;
        world.Should().NotBeNull();
        world.Start(null);
        world.Finalize(false);

        var zs = world.ZScriptRuntime!;
        var drawer = new CapturingScreenDrawer();

        // 2. Parallax textures CVar toggles canvas red channel (255 vs 0)
        zs.GetCVar("cheello_parallaxtextures")!.SetBool(true);
        zs.RenderOverlay(drawer, new ZScriptVec3(), 0, 0, 0, 0, world.Player);
        zs.TryGetCanvasClearRedChannel(gldefs.ParallaxToggleCanvasPath, out byte pOn).Should().BeTrue();
        pOn.Should().Be(255);

        zs.GetCVar("cheello_parallaxtextures")!.SetBool(false);
        zs.RenderOverlay(drawer, new ZScriptVec3(), 0, 0, 0, 0, world.Player);
        zs.TryGetCanvasClearRedChannel(gldefs.ParallaxToggleCanvasPath, out byte pOff).Should().BeTrue();
        pOff.Should().Be(0);

        // 3. Smooth monster rotation turns smoothly by 9 deg/tick across A_CheelloChase without 90-deg snap
        zs.GetCVar("cheello_smoothmonsterrotation")!.SetBool(true);
        var zman = world.EntityManager.Create("CheelloZombieMan", world.Player.Position + new Vec3D(256, 0, 0))!;
        zman.Should().NotBeNull();
        zman.SetTarget(world.Player);
        zman.SetSeeState();
        zman.SetMoveDirection(Entity.MoveDir.North); // target = 90 deg
        zman.AngleRadians = 0;
        zman.PrevAngleRadians = 0;

        var angles = new List<double>();
        for (int t = 0; t < 6; t++)
        {
            zman.SetMoveDirection(Entity.MoveDir.North);
            zman.Tick();
            angles.Add(Math.Round(zman.AngleRadians * ZScriptMath.RadToDeg, 1));
        }
        output.WriteLine($"CheelloZombieMan smooth rotation angles: {string.Join(", ", angles)}");
        angles.Should().Equal([9.0, 18.0, 27.0, 36.0, 45.0, 54.0]);

        // 4. Voxelized rocket explosion preserves VISL (voxel) when ON and MISL (2D sprite) when OFF across #### frames
        int vislIdx = archiveCollection.EntityFrameTable.GetSpriteIndex("VISL");
        int mislIdx = archiveCollection.EntityFrameTable.GetSpriteIndex("MISL");
        vislIdx.Should().NotBe(mislIdx);

        zs.GetCVar("cheello_explosionvoxel")!.SetBool(true);
        var rocketOn = world.EntityManager.Create("CheelloRocket", world.Player.Position + new Vec3D(128, 0, 32))!;
        rocketOn.SetDeathState(null, default);
        rocketOn.ScriptSpriteIndex.Should().Be(vislIdx, "Death #### B frame must retain VISL when cheello_explosionvoxel is ON");
        archiveCollection.Voxels.GetVoxel(vislIdx, rocketOn.FrameState.Frame.Frame).Should().NotBeNull();
        for (int t = 0; t < 10; t++)
            rocketOn.Tick();
        rocketOn.ScriptSpriteIndex.Should().Be(vislIdx, "Death #### C frame must still retain VISL");

        zs.GetCVar("cheello_explosionvoxel")!.SetBool(false);
        var rocketOff = world.EntityManager.Create("CheelloRocket", world.Player.Position + new Vec3D(128, 0, 32))!;
        rocketOff.SetDeathState(null, default);
        rocketOff.ScriptSpriteIndex.Should().Be(mislIdx, "Death #### B frame must retain MISL when cheello_explosionvoxel is OFF");
        archiveCollection.Voxels.GetVoxel(mislIdx, rocketOff.FrameState.Frame.Frame).Should().BeNull();
    }

    [Fact(DisplayName = "Weapon PlayerSprite A_JumpIf resolves weapon labels and DECORATE pickups resist DeHackEd/RandomSpawner hijacking")]
    public void DecorateWeaponJumpIfAndRandomSpawnerPickupResolution()
    {
        string tempDehPk3 = Path.Combine(Path.GetTempPath(), $"helion_wep_deh_{Guid.NewGuid():N}.pk3");
        string tempDecPk3 = Path.Combine(Path.GetTempPath(), $"helion_wep_dec_{Guid.NewGuid():N}.pk3");
        try
        {
            static void AddText(ZipArchive z, string path, string text)
            {
                var e = z.CreateEntry(path);
                using var sw = new StreamWriter(e.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                sw.Write(text);
            }

            // Separate DEHACKED archive (like Cosmogenesis.wad) + DECORATE archive (like Doom EXP),
            // since a single archive containing both obeys ConfigCompatibility.PreferDehacked.
            using (var zip = ZipFile.Open(tempDehPk3, ZipArchiveMode.Create))
            {
                AddText(zip, "DEHACKED", """
                    Patch File for DeHackEd v3.0
                    Doom version = 19
                    Patch format = 6

                    [STRINGS]
                    HUSTR_1 = Test Map 1
                    """);
            }

            using (var zip = ZipFile.Open(tempDecPk3, ZipArchiveMode.Create))
            {
                AddText(zip, "DECORATE", """
                    ACTOR TestUpgradeToken : Ammo
                    {
                        Inventory.Amount 1
                        Inventory.MaxAmount 1
                    }

                    ACTOR TestAltFiredMarker : Ammo
                    {
                        Inventory.Amount 1
                        Inventory.MaxAmount 10
                    }

                    ACTOR TestRocketAmmo : RocketAmmo replaces RocketAmmo
                    {
                        Inventory.Amount 2
                        Inventory.MaxAmount 100
                        Ammo.BackpackAmount 10
                        Ammo.BackpackMaxAmount 200
                        States
                        {
                        Spawn:
                            ROCK A -1
                            Stop
                        }
                    }

                    ACTOR TestFuelSpawner : RandomSpawner replaces RocketAmmo
                    {
                        DropItem "TestRocketAmmo"
                    }

                    ACTOR TestAltWeapon : SuperShotgun
                    {
                        Weapon.AmmoType "Shell"
                        Weapon.AmmoUse 2
                        Weapon.AmmoType2 "Shell"
                        Weapon.AmmoUse2 4
                        States
                        {
                        Ready:
                            SHT2 A 1 A_WeaponReady
                            Loop
                        AltFire:
                            TNT1 A 0 A_JumpIf(CountInv("TestUpgradeToken") == 1, "AltFire.Up")
                            SHT2 A 4
                            Goto Ready
                        AltFire.Up:
                            TNT1 A 0 A_GiveInventory("TestAltFiredMarker", 1)
                            SHT2 B 4
                            Goto Ready
                        }
                    }
                    """);
            }

            string tempDir = Path.Combine(Path.GetTempPath(), $"helion_wep_box_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                ZipFile.ExtractToDirectory("Resources/box.zip", tempDir, true);
                string boxWadPath = Path.Combine(tempDir, "box.WAD");

                var config = WorldAllocator.CreateConfig();
                using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
                var dummyIwad = new Wad(new EntryPath("Resources/dummy.wad"), new IndexGenerator())
                {
                    ArchiveType = ArchiveType.IWAD,
                    IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
                };
                archiveCollection.Load([boxWadPath, tempDehPk3, tempDecPk3], iwad: null, iwadOverride: dummyIwad, checkGameConfArchives: false).Should().BeTrue();

                var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
                var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Medium)!;
                var map = archiveCollection.FindMap("MAP01")!;
                var zdbsp = new Zdbsp();
                if (zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var builtMap) && builtMap != null)
                {
                    builtMap.Behavior = map.Behavior;
                    map = builtMap;
                }
                var profiler = new Profiler();
                using var globalData = new GlobalData();
                using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
                    profiler, mapDef, skillDef, map, null, null, new DoomRandom(), unitTest: true)!;
                world.Start(null);
                world.Finalize(false);

                var player = world.Player;
                var composer = world.EntityManager.DefinitionComposer;

                // 1. Mod DECORATE pickups set IgnoreVanillaSpriteLookup while built-in actors keep vanilla DeHackEd lookup
                composer.GetByExactName("TestRocketAmmo")!.IgnoreVanillaSpriteLookup.Should().BeTrue();
                composer.GetByExactName("Clip")!.IgnoreVanillaSpriteLookup.Should().BeFalse();
                archiveCollection.Definitions.DehackedDefinition.Should().NotBeNull();

                // 2. Walking over floor TestRocketAmmo picks it up (not hijacked into TestFuelSpawner)
                var floorRocket = world.EntityManager.Create("TestRocketAmmo", player.Position + new Vec3D(64, 0, 0))!;
                floorRocket.Should().NotBeNull();
                world.Tick(); // settle Spawn state to ROCK A -1
                int beforeRockets = player.Inventory.Amount("RocketAmmo");
                world.SetEntityPosition(player, floorRocket.Position - new Vec3D(10, 0, 0));
                world.PhysicsManager.TryMoveXY(player, floorRocket.Position.X, floorRocket.Position.Y);
                floorRocket.IsDisposed.Should().BeTrue("walking onto floor TestRocketAmmo must pick it up");
                player.Inventory.Amount("RocketAmmo").Should().Be(beforeRockets + 2);
                player.Inventory.Amount("TestFuelSpawner").Should().Be(0);

                // 3. GiveInventory("RocketAmmo", 3) must give real ammo, never RandomSpawner
                world.GiveInventory(player, "RocketAmmo", 3).Should().BeTrue();
                player.Inventory.Amount("RocketAmmo").Should().Be(beforeRockets + 5);
                player.Inventory.Amount("TestFuelSpawner").Should().Be(0);

                // 4. Weapon PlayerSprite A_JumpIf resolves target labels on the active weapon, not DoomPlayer
                world.GiveInventory(player, "Shell", 20);
                var wepDef = composer.GetByExactName("TestAltWeapon")!;
                player.GiveWeapon(wepDef, autoSwitch: true);
                for (int i = 0; i < 80 && (player.Weapon?.Definition.Name != "TestAltWeapon" || !player.Weapon.ReadyToAltFire); i++)
                    world.Tick();
                player.Weapon?.Definition.Name.Should().Be("TestAltWeapon");
                player.Weapon!.ReadyToAltFire.Should().BeTrue();

                // Without upgrade token -> should NOT jump to AltFire.Up
                player.TickCommand.Add(TickCommands.AltAttack);
                world.Tick();
                player.TickCommand.Clear();
                for (int i = 0; i < 8; i++)
                    world.Tick();
                player.Inventory.Amount("TestAltFiredMarker").Should().Be(0);

                // With upgrade token -> A_JumpIf must jump to AltFire.Up on TestAltWeapon
                world.GiveInventory(player, "TestUpgradeToken", 1);
                player.TickCommand.Add(TickCommands.AltAttack);
                world.Tick();
                player.TickCommand.Clear();

                // 5. Under CF_INSTANTWEAPSWITCH (1024), player input / pickup ChangeWeapon (allowInstantInterrupt: false)
                // must NOT interrupt a busy non-ready weapon animation (e.g. Doom Blade / KickWeapon),
                // whereas scripted SetWeapon / direct ChangeWeapon (allowInstantInterrupt: true) switches immediately.
                player.Weapon!.ReadyState.Should().BeFalse("weapon is mid-AltFire animation");
                player.ScriptCheatsMask = 1024;
                var pistol = player.Inventory.Weapons.GetWeapon("Pistol")!;
                player.ChangeWeapon(pistol, allowInstantInterrupt: false);
                player.Weapon.Definition.Name.Should().Be("TestAltWeapon",
                    "player weapon switch must not abort an uninterruptible weapon animation under CF_INSTANTWEAPSWITCH");
                player.PendingWeapon.Should().BeSameAs(pistol);

                // PlayerModel preserves ScriptCheatsMask across save/load
                var playerModel = player.ToPlayerModel(Helion.Models.PlayerModel.Create());
                playerModel.ScriptCheatsMask.Should().Be(1024);

                // Scripted SetWeapon (default allowInstantInterrupt: true) still switches immediately under CF_INSTANTWEAPSWITCH
                player.ChangeWeapon(pistol).Should().BeTrue();
                player.Weapon.Definition.Name.Should().Be("Pistol");
                player.ScriptCheatsMask = 0;

                player.Inventory.Amount("TestAltFiredMarker").Should().Be(1,
                    "weapon A_JumpIf must resolve AltFire.Up on the active weapon definition");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }
        finally
        {
            if (File.Exists(tempDehPk3))
                File.Delete(tempDehPk3);
            if (File.Exists(tempDecPk3))
                File.Delete(tempDecPk3);
        }
    }

    [Fact(DisplayName = "Doom EXP + Cosmogenesis: XPRocketAmmo floor pickups work and PerkSuperShotgun AltFire executes upgrades")]
    public void DoomExpSsgAltFireAndRocketAmmoPickupWithDehacked()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        string? doomExpPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));

        if (doom2Path == null || cosmoPath == null || doomExpPath == null)
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archiveCollection.Load([cosmoPath, doomExpPath], iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false);

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Medium)!;
        var map = archiveCollection.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        if (zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var builtMap) && builtMap != null)
        {
            builtMap.Behavior = map.Behavior;
            map = builtMap;
        }

        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            new Profiler(), mapDef, skillDef, map, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;

        // 1. Floor XPRocketAmmo pickup works even with Cosmogenesis's DEHACKED lump active
        var rocketPickup = world.EntityManager.Create("XPRocketAmmo", player.Position + new Vec3D(64, 0, 0))!;
        rocketPickup.Should().NotBeNull();
        world.Tick();
        int startRockets = player.Inventory.Amount("RocketAmmo");
        world.SetEntityPosition(player, rocketPickup.Position - new Vec3D(10, 0, 0));
        world.PhysicsManager.TryMoveXY(player, rocketPickup.Position.X, rocketPickup.Position.Y);
        rocketPickup.IsDisposed.Should().BeTrue("walking onto floor XPRocketAmmo must pick it up");
        player.Inventory.Amount("RocketAmmo").Should().BeGreaterThan(startRockets);
        player.Inventory.Amount("FuelSpawner").Should().Be(0);

        // 2. PerkSuperShotgun AltFire jumps to AltFire.AP -> AltFire.APHook when SSGXp + SGUXp + xp_hook are active
        world.GiveInventory(player, "Shell", 40);
        world.GiveInventory(player, "SSGXp", 1);
        world.GiveInventory(player, "SGUXp", 1);
        world.GiveInventory(player, "DRAXp", 1);
        world.ZScriptRuntime!.SetOrCreateCVar("xp_hook", Helion.Resources.Definitions.ZDoom.CVarInfoType.Int, "1");
        var ssgDef = composer.GetByExactName("PerkSuperShotgun")!;
        player.GiveWeapon(ssgDef, autoSwitch: true);
        for (int i = 0; i < 45; i++)
            world.Tick();

        player.Weapon?.Definition.Name.Should().Be("PerkSuperShotgun");
        player.Weapon!.ReadyToAltFire.Should().BeTrue();
        player.Weapon.FrameState.Frame.Sprite.Should().Be("HKSH", "Ready A_JumpIf(GetCVar(xp_hook)) must switch to Ready.Hook");

        player.TickCommand.Add(TickCommands.AltAttack);
        world.Tick();
        player.TickCommand.Clear();

        bool enteredChargeSequence = false;
        for (int t = 0; t < 15; t++)
        {
            if (player.Weapon.FrameState.Frame.Sprite.Equals("USSG", StringComparison.OrdinalIgnoreCase))
                enteredChargeSequence = true;
            world.Tick();
        }
        enteredChargeSequence.Should().BeTrue("PerkSuperShotgun AltFire must jump to AltFire.APHook instead of falling through to AltFire not unlocked");

        // 3. ChangeWepMode_Xp toggles DRAM on PerkSuperShotgun
        player.Inventory.CheckInventory("DRAM").Should().Be(0);
        world.AcsExecutor.ScriptStart("ChangeWepMode_Xp", 0, (uint)world.MapInfo.LevelNumber, [],
            Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true)).Should().BeTrue();
        world.Tick();
        player.Inventory.CheckInventory("DRAM").Should().Be(1);

        // 4. Doom Blade (Script "Kick" -> ArgentBlade) must NOT lock up when player tries to switch weapons mid-slash
        world.GiveInventory(player, "DBXP", 1);
        world.GiveInventory(player, "ADBXP", 1);
        var kickInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(player, null, true);
        world.AcsExecutor.ScriptStart("kick", 0, (uint)world.MapInfo.LevelNumber, [], kickInfo).Should().BeTrue();
        var pistolWep = player.Inventory.Weapons.GetWeapon("PerkPistol");
        for (int t = 0; t < 20; t++)
        {
            if (t == 2 && pistolWep != null)
                player.ChangeWeapon(pistolWep, allowInstantInterrupt: false);
            world.Tick();
        }
        player.Inventory.CheckInventory("Kicking").Should().Be(0, "ArgentBlade must complete its slash and clear Kicking");
        player.Inventory.Weapons.OwnsWeapon("ArgentBlade").Should().BeFalse("Script Kick must clean up temporary ArgentBlade");
        (player.ScriptCheatsMask & 1024).Should().Be(0, "Script Kick must clear PROP_INSTANTWEAPONSWITCH");
        world.AcsExecutor.ScriptStart("kick", 0, (uint)world.MapInfo.LevelNumber, [], kickInfo)
            .Should().BeTrue("Doom Blade must remain usable on subsequent presses");
    }
}
