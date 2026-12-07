using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Layer.Worlds;
using Helion.Maps.Bsp.Zdbsp;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Util;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Xunit;
using Xunit.Abstractions;

namespace Helion.Tests.Unit.ZScript;

public class OkuplokBenchmarkTests(ITestOutputHelper output)
{
    [Fact(DisplayName = "FrameArgs compiled DECORATE expressions match expected values with zero steady-state allocs")]
    public void FrameArgsCompiledDecorateExpressionsEvaluateAccurately()
    {
        var args = new FrameArgs(new object[]
        {
            "2 + 3 * 4",
            "(10 - 3) * 2 + 1",
            "1 ? 42 : 99",
            "0 ? 42 : 99",
            "12 & 10",
            "8 | 3",
            "1 << 4",
            "32 >> 2",
            "5 == 5 && 3 != 4",
            "!(0 || 0)",
            "min(12, 7) + max(-3, 5)",
            "abs(-19.5)",
            "floor(3.9) + ceil(1.1)",
            "sin(90) + cos(0)",
            "sqrt(16) + 2.5",
            "random(10, 10)",
            "frandom(2.5, 2.5)",
            "0x10 + 0x05",
            "clamp(15, 0, 10)",
        });

        args.EvalInt(0, null).Should().Be(14);
        args.EvalInt(1, null).Should().Be(15);
        args.EvalInt(2, null).Should().Be(42);
        args.EvalInt(3, null).Should().Be(99);
        args.EvalInt(4, null).Should().Be(8);
        args.EvalInt(5, null).Should().Be(11);
        args.EvalInt(6, null).Should().Be(16);
        args.EvalInt(7, null).Should().Be(8);
        args.EvalInt(8, null).Should().Be(1);
        args.EvalInt(9, null).Should().Be(1);
        args.EvalInt(10, null).Should().Be(12);
        args.EvalDouble(11, null).Should().BeApproximately(19.5, 1e-6);
        args.EvalInt(12, null).Should().Be(5);
        args.EvalDouble(13, null).Should().BeApproximately(2.0, 1e-6);
        args.EvalDouble(14, null).Should().BeApproximately(6.5, 1e-6);
        args.EvalInt(15, null).Should().Be(10);
        args.EvalDouble(16, null).Should().BeApproximately(2.5, 1e-6);
        args.EvalInt(17, null).Should().Be(21);
        args.EvalInt(18, null).Should().Be(10);

        // Steady-state repeated evaluation should allocate 0 bytes after compilation
        long before = GC.GetAllocatedBytesForCurrentThread();
        double acc = 0;
        for (int iter = 0; iter < 500; iter++)
        {
            for (int slot = 0; slot < args.Count; slot++)
                acc += args.EvalDouble(slot, null);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        acc.Should().BeGreaterThan(0);
        (after - before).Should().Be(0);
    }

    [Fact(Skip = "Manual performance benchmark - run explicitly when profiling oku2v31.wad")]
    public void OkuplokPerformanceBenchmark()
    {
        RunBenchmark(includeDoomExp: false, enableBot: false, ticks: 200);
        RunBenchmark(includeDoomExp: true, enableBot: false, ticks: 200);
        RunBenchmark(includeDoomExp: true, enableBot: true, ticks: 350);
    }

    private void RunBenchmark(bool includeDoomExp, bool enableBot, int ticks)
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? okuPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "oku2v31.wad"));
        string? pk3Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        if (doom2Path == null || okuPath == null || (includeDoomExp && pk3Path == null))
            return;

        var config = WorldAllocator.CreateConfig();
        using var archiveCollection = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        string[] files = includeDoomExp ? [okuPath, pk3Path!] : [okuPath];
        archiveCollection.Load(files, iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false);

        var mapDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)!;
        var map = archiveCollection.FindMap("MAP01")!;
        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP01", out var outputMap);
        outputMap!.Behavior = map.Behavior;

        var profiler = new Profiler();
        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, new MockAudioSystem(), archiveCollection,
            profiler, mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
        world.Start(null);
        world.Finalize(false);

        string? assistDir = null;
        PlaytestBot? bot = null;
        if (enableBot)
        {
            assistDir = Path.Combine(Path.GetTempPath(), "oku_bench_assist_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(assistDir);
            bot = new PlaytestBot { AssistDirectory = assistDir };
        }

        var cmd = new TickCommand();
        int warmup = includeDoomExp ? 220 : 20;
        for (int i = 0; i < warmup; i++)
        {
            if (bot != null)
            {
                bot.FillTickCommand(world, world.Player, cmd);
                world.SetTickCommand(world.Player, cmd);
            }
            world.Tick();
        }

        var worldTimes = new List<double>(ticks);
        var botTimes = new List<double>(ticks);
        var tickEntityTimes = new List<double>(ticks);
        double invFreqMs = 1000.0 / Stopwatch.Frequency;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long botAllocTotal = 0;
        long worldAllocTotal = 0;

        for (int i = 0; i < ticks; i++)
        {
            if (bot != null)
            {
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                bot.FillTickCommand(world, world.Player, cmd);
                long t1 = Stopwatch.GetTimestamp();
                long a1 = GC.GetAllocatedBytesForCurrentThread();
                botTimes.Add((t1 - t0) * invFreqMs);
                botAllocTotal += (a1 - a0);
                world.SetTickCommand(world.Player, cmd);
            }

            long wa0 = GC.GetAllocatedBytesForCurrentThread();
            long wt0 = Stopwatch.GetTimestamp();
            profiler.ResetTimers();
            world.Tick();
            long wt1 = Stopwatch.GetTimestamp();
            long wa1 = GC.GetAllocatedBytesForCurrentThread();
            worldTimes.Add((wt1 - wt0) * invFreqMs);
            tickEntityTimes.Add(profiler.World.TickEntity.FrameMilliseconds);
            worldAllocTotal += (wa1 - wa0);
        }

        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        if (assistDir != null && Directory.Exists(assistDir))
            Directory.Delete(assistDir, true);

        worldTimes.Sort();
        tickEntityTimes.Sort();
        botTimes.Sort();

        string label = $"{(includeDoomExp ? "DoomEXP" : "Vanilla")} | {(enableBot ? "Bot+Assist" : "NoBot")}";
        output.WriteLine($"=== {label} ({ticks} ticks after {warmup} warmup) ===");
        output.WriteLine($"World.Tick():   avg={worldTimes.Average():F2}ms  p50={worldTimes[ticks/2]:F2}ms  p95={worldTimes[(int)(ticks*0.95)]:F2}ms  max={worldTimes[^1]:F2}ms  alloc={worldAllocTotal / (double)ticks / 1024.0:F1} KB/tick");
        output.WriteLine($"  TickEntity(): avg={tickEntityTimes.Average():F2}ms  p50={tickEntityTimes[ticks/2]:F2}ms  p95={tickEntityTimes[(int)(ticks*0.95)]:F2}ms  max={tickEntityTimes[^1]:F2}ms");
        if (bot != null && botTimes.Count > 0)
            output.WriteLine($"PlaytestBot():  avg={botTimes.Average():F2}ms  p50={botTimes[ticks/2]:F2}ms  p95={botTimes[(int)(ticks*0.95)]:F2}ms  max={botTimes[^1]:F2}ms  spikes>10ms={botTimes.Count(t => t > 10.0)}  alloc={botAllocTotal / (double)ticks / 1024.0:F1} KB/tick");
        output.WriteLine($"Total alloc: {(allocAfter - allocBefore) / (double)ticks / 1024.0:F1} KB/tick");
    }
}
