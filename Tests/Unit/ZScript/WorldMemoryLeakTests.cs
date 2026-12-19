using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Layer.Worlds;
using Helion.Maps.Shared;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Util;
using Helion.Util.Consoles;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class WorldMemoryLeakTests
{
    private static void ForceFullGc()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    [Theory(DisplayName = "Disposed worlds and archives are reclaimed across consecutive map loads without static pool or manager leaks")]
    [InlineData(true)]
    [InlineData(false)]
    public void DisposedWorldsAndArchivesAreGarbageCollected(bool unitTest)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"helion_memleak_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using (ZipArchive zip = ZipFile.OpenRead("Resources/box.zip"))
                zip.ExtractToDirectory(tempDir, true);

            string pwadPath = Path.Combine(tempDir, "box.WAD");
            string iwadPath = Path.Combine(tempDir, "doom2_dummy.wad");
            File.Copy("Resources/dummy.wad", iwadPath, true);

            var refs1 = RunWorldIteration(iwadPath, pwadPath, unitTest);
            var refs2 = RunWorldIteration(iwadPath, pwadPath, unitTest);

            // Keep refs2 overwritten by a 3rd world in reuse mode only if needed; refs1 must ALWAYS be dead after refs2 replaces WorldStatic.
            ForceFullGc();

            refs1.World.IsAlive.Should().BeFalse("previous disposed SinglePlayerWorld must not be pinned by LinkableNode.Pool, PhysicsManager, SoundManager, or SpawnLocations");
            refs1.Player.IsAlive.Should().BeFalse("previous world's Player must be reclaimed once a new world replaces WorldStatic");
            refs1.Archives.IsAlive.Should().BeFalse("previous disposed ArchiveCollection must be reclaimed");
            refs1.Audio.IsAlive.Should().BeFalse("previous world's AudioSystem must not be pinned by LastWorldSoundManager");
            refs1.GlobalData.IsAlive.Should().BeFalse("previous disposed GlobalData must be reclaimed");

            GC.KeepAlive(refs2);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact(DisplayName = "Disposed HelionConsole unsubscribes from HelionLog.Message and NLog so it is garbage collected")]
    public void DisposedHelionConsoleIsGarbageCollected()
    {
        WeakReference consoleRef = CreateAndDisposeConsole();
        ForceFullGc();
        consoleRef.IsAlive.Should().BeFalse("disposed HelionConsole must unsubscribe from HelionLog.Message and remove its NLog rule");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDisposeConsole()
    {
        var config = WorldAllocator.CreateConfig();
        using var console = new HelionConsole(new DataCache(), config);
        return new WeakReference(console);
    }

    private readonly record struct WorldRefs(
        WeakReference World,
        WeakReference Player,
        WeakReference Archives,
        WeakReference Audio,
        WeakReference GlobalData);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WorldRefs RunWorldIteration(string iwadPath, string pwadPath, bool unitTest)
    {
        var config = WorldAllocator.CreateConfig();
        var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(iwadPath), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pwadPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP01");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Medium)!;
        var outputMap = SharedModTestCache.GetOrBuildMap(archives, "MAP01");

        var globalData = new GlobalData();
        var audio = new MockAudioSystem();
        var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives, new Profiler(),
            mapDef, skillDef, outputMap, null, null, new DoomRandom(42), unitTest: unitTest)!;
        world.Start(null);
        for (int t = 0; t < 35; t++)
            world.Tick();

        var refs = new WorldRefs(
            new WeakReference(world),
            new WeakReference(world.Player),
            new WeakReference(archives),
            new WeakReference(audio),
            new WeakReference(globalData));

        world.Dispose();
        globalData.Dispose();
        archives.Dispose();
        return refs;
    }
}
