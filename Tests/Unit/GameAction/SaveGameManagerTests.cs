using FluentAssertions;
using Helion.Geometry;
using Helion.Graphics;
using Helion.Resources;
using Helion.Resources.IWad;
using Helion.Util;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Save;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Helion.Tests.Unit.GameAction;

[Collection("GameActions")]
public sealed class SaveGameManagerTests : IDisposable
{
    private readonly SinglePlayerWorld m_world;
    private readonly string m_tempSaveDir;

    public SaveGameManagerTests()
    {
        m_world = WorldAllocator.LoadMap("Resources/serialization.zip", "serialization.WAD", "MAP01",
            Guid.NewGuid().ToString(), _ => { }, IWadType.Doom2, disposeExistingWorld: true);
        m_tempSaveDir = Path.Combine(Path.GetTempPath(), $"helion_savetest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(m_tempSaveDir);
    }

    public void Dispose()
    {
        m_world.ArchiveCollection.Dispose();
        m_world.Dispose();

        try
        {
            if (Directory.Exists(m_tempSaveDir))
                Directory.Delete(m_tempSaveDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private SaveGameManager CreateManager(int rotatingQuickSaves = 4, int rotatingAutoSaves = 4)
    {
        m_world.Config.Game.RotatingQuickSaves.Set(rotatingQuickSaves);
        m_world.Config.Game.RotatingAutoSaves.Set(rotatingAutoSaves);
        return new SaveGameManager(m_world.Config, new PathsManager(), m_world.ArchiveCollection, m_tempSaveDir);
    }

    [Fact(DisplayName = "Overlapping saves serialize in FIFO order without Save in progress error")]
    public async Task OverlappingSaves_SerializeWithoutActiveSaveError()
    {
        var manager = CreateManager(rotatingQuickSaves: 4, rotatingAutoSaves: 4);
        using var firstSaveEnteredPng = new ManualResetEventSlim(false);
        using var releaseFirstSave = new ManualResetEventSlim(false);
        int pngCallCount = 0;

        var generator = new ControlledScreenshotGenerator(
            getImage: () => new Image((4, 4), ImageType.Rgba),
            generatePng: (image, stream) =>
            {
                if (Interlocked.Increment(ref pngCallCount) == 1)
                {
                    firstSaveEnteredPng.Set();
                    releaseFirstSave.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                }

                image.SavePng(stream, null);
            });

        int time0 = m_world.LevelTime;
        var autoSaveTask = manager.WriteNewSaveGameAsync(m_world, "Auto: MAP01", generator, SaveGameType.Auto);

        firstSaveEnteredPng.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue(
            "first save should be actively writing on background thread when subsequent saves start");

        GameActions.TickWorld(m_world, 5);
        int time1 = m_world.LevelTime;
        var quick1Task = manager.WriteSaveGameAsync(m_world, "Quick 1", generator, null, SaveGameType.Quick);

        GameActions.TickWorld(m_world, 5);
        int time2 = m_world.LevelTime;
        var quick2Task = manager.WriteSaveGameAsync(m_world, "Quick 2", generator, null, SaveGameType.Quick);

        GameActions.TickWorld(m_world, 5);
        int time3 = m_world.LevelTime;
        var quick3Task = manager.WriteSaveGameAsync(m_world, "Quick 3", generator, null, SaveGameType.Quick);

        releaseFirstSave.Set();

        var results = await Task.WhenAll(autoSaveTask, quick1Task, quick2Task, quick3Task);

        results.Should().OnlyContain(r => r.Success, "overlapping saves must queue and succeed instead of failing with '(Save in progress)'");
        results.Select(r => r.FileName).Should().Equal("autosave0.hsg", "quicksave0.hsg", "quicksave1.hsg", "quicksave2.hsg");

        // Dates must be strictly increasing in FIFO order
        for (int i = 1; i < results.Length; i++)
            results[i].SaveGame.Model!.Date.Should().BeAfter(results[i - 1].SaveGame.Model!.Date);

        // Each persisted archive must contain its exact captured LevelTime
        results[0].SaveGame.ReadWorldModel()!.LevelTime.Should().Be(time0);
        results[1].SaveGame.ReadWorldModel()!.LevelTime.Should().Be(time1);
        results[2].SaveGame.ReadWorldModel()!.LevelTime.Should().Be(time2);
        results[3].SaveGame.ReadWorldModel()!.LevelTime.Should().Be(time3);

        // No stray temporary staging files left behind
        Directory.GetFiles(m_tempSaveDir, "*.tmp").Should().BeEmpty();
    }

    [Fact(DisplayName = "Overlapping rotating quicksaves wrap slots cleanly without collisions")]
    public async Task OverlappingRotatingQuickSaves_WrapCleanly()
    {
        var manager = CreateManager(rotatingQuickSaves: 2);
        using var firstSaveEnteredPng = new ManualResetEventSlim(false);
        using var releaseFirstSave = new ManualResetEventSlim(false);
        int pngCallCount = 0;

        var generator = new ControlledScreenshotGenerator(
            getImage: () => new Image((4, 4), ImageType.Rgba),
            generatePng: (image, stream) =>
            {
                if (Interlocked.Increment(ref pngCallCount) == 1)
                {
                    firstSaveEnteredPng.Set();
                    releaseFirstSave.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                }

                image.SavePng(stream, null);
            });

        var t0 = manager.WriteSaveGameAsync(m_world, "Q0", generator, null, SaveGameType.Quick);
        firstSaveEnteredPng.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        GameActions.TickWorld(m_world, 3);
        var t1 = manager.WriteSaveGameAsync(m_world, "Q1", generator, null, SaveGameType.Quick);

        GameActions.TickWorld(m_world, 3);
        var t2 = manager.WriteSaveGameAsync(m_world, "Q2", generator, null, SaveGameType.Quick);

        GameActions.TickWorld(m_world, 3);
        int finalTime = m_world.LevelTime;
        var t3 = manager.WriteSaveGameAsync(m_world, "Q3", generator, null, SaveGameType.Quick);

        releaseFirstSave.Set();

        var results = await Task.WhenAll(t0, t1, t2, t3);
        results.Should().OnlyContain(r => r.Success);
        results.Select(r => r.FileName).Should().Equal("quicksave0.hsg", "quicksave1.hsg", "quicksave0.hsg", "quicksave1.hsg");

        var saves = manager.GetSaveGames(compatibleOnly: true);
        saves.Should().HaveCount(2);
        saves[0].Model!.Text.Should().Be("Q3");
        saves[0].ReadWorldModel()!.LevelTime.Should().Be(finalTime);
        saves[1].Model!.Text.Should().Be("Q2");
    }

    [Fact(DisplayName = "Exceptions in screenshot capture or GameSaved handler never wedge future saves")]
    public async Task Exceptions_NeverLockOutSubsequentSaves()
    {
        var manager = CreateManager();
        bool shouldThrowGetImage = true;
        var generator = new ControlledScreenshotGenerator(
            getImage: () =>
            {
                if (shouldThrowGetImage)
                    throw new InvalidOperationException("Simulated GL framebuffer failure");
                return new Image((4, 4), ImageType.Rgba);
            },
            generatePng: (image, stream) => image.SavePng(stream, null));

        var failed = await manager.WriteNewSaveGameAsync(m_world, "Will Fail", generator, SaveGameType.Quick);
        failed.Success.Should().BeFalse();
        failed.Exception.Should().BeOfType<InvalidOperationException>();
        manager.GetSaveGames().Should().BeEmpty();

        // Subsequent save must succeed even when a GameSaved subscriber throws
        shouldThrowGetImage = false;
        bool subscriberThrew = false;
        manager.GameSaved += (_, _) =>
        {
            if (!subscriberThrew)
            {
                subscriberThrew = true;
                throw new InvalidOperationException("Simulated subscriber error");
            }
        };

        var recovered = await manager.WriteNewSaveGameAsync(m_world, "Recovered", generator, SaveGameType.Quick);
        recovered.Success.Should().BeTrue();
        recovered.FileName.Should().Be("quicksave0.hsg");

        var third = await manager.WriteNewSaveGameAsync(m_world, "Third", generator, SaveGameType.Quick);
        third.Success.Should().BeTrue();
        third.FileName.Should().Be("quicksave1.hsg");
    }

    [Fact(DisplayName = "Failed disk write cleans up staging file and does not add invalid entry")]
    public async Task FailedDiskWrite_DoesNotPolluteSaveListsOrLockOut()
    {
        var manager = CreateManager();
        bool shouldFailPng = true;
        var generator = new ControlledScreenshotGenerator(
            getImage: () => new Image((4, 4), ImageType.Rgba),
            generatePng: (image, stream) =>
            {
                if (shouldFailPng)
                    throw new IOException("Simulated disk write failure");
                image.SavePng(stream, null);
            });

        var failed = await manager.WriteNewSaveGameAsync(m_world, "Disk Fail", generator, SaveGameType.Default);
        failed.Success.Should().BeFalse();
        failed.Exception.Should().BeOfType<IOException>();
        manager.GetSaveGames(compatibleOnly: false).Should().BeEmpty();
        manager.GetSaveGames(compatibleOnly: true).Should().BeEmpty();
        Directory.GetFiles(m_tempSaveDir).Should().BeEmpty("failed save must clean up its temporary staging file");

        shouldFailPng = false;
        var ok = await manager.WriteNewSaveGameAsync(m_world, "Disk OK", generator, SaveGameType.Default);
        ok.Success.Should().BeTrue();
        ok.FileName.Should().Be("savegame0.hsg");
        manager.GetSaveGames(compatibleOnly: true).Should().HaveCount(1);
    }

    [Fact(DisplayName = "Shared oversized screenshot framebuffer is safely cloned to exact thumbnail dimensions")]
    public async Task SharedOversizedScreenshotBuffer_IsolatedPerSave()
    {
        var manager = CreateManager();
        using var firstSaveEnteredPng = new ManualResetEventSlim(false);
        using var releaseFirstSave = new ManualResetEventSlim(false);

        // Mimic Renderer.m_framebufferImage backed by a 1920x1080 array while active screenshot is 320x240
        const int thumbW = Constants.ScreenshotSaveWidth;
        const int thumbH = Constants.ScreenshotSaveHeight;
        uint[] sharedPixels = new uint[1920 * 1080];
        var sharedImage = new Image(sharedPixels, (thumbW, thumbH), ImageType.Rgba, default, ResourceNamespace.Global);

        // RGBA packed little-endian: 0xAABBGGRR
        const uint redRgba = 0xFF0000FF;
        const uint greenRgba = 0xFF00FF00;
        Array.Fill(sharedPixels, redRgba, 0, thumbW * thumbH);

        int callCount = 0;
        var generator = new ControlledScreenshotGenerator(
            getImage: () => sharedImage,
            generatePng: (image, stream) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    firstSaveEnteredPng.Set();
                    releaseFirstSave.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                }

                image.SavePng(stream, null).Should().BeTrue();
            });

        var save1Task = manager.WriteNewSaveGameAsync(m_world, "Red Frame", generator, SaveGameType.Default);
        firstSaveEnteredPng.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        // Simulate main thread taking a full-res screenshot / next save mutating the shared Image & array
        sharedImage.SetPixels(sharedPixels, (1920, 1080));
        Array.Fill(sharedPixels, greenRgba, 0, thumbW * thumbH);
        sharedImage.SetPixels(sharedPixels, (thumbW, thumbH));

        var save2Task = manager.WriteNewSaveGameAsync(m_world, "Green Frame", generator, SaveGameType.Default);
        releaseFirstSave.Set();

        var results = await Task.WhenAll(save1Task, save2Task);
        results.Should().OnlyContain(r => r.Success);

        var img1 = results[0].SaveGame.GetSaveGameImage();
        var img2 = results[1].SaveGame.GetSaveGameImage();
        img1.Should().NotBeNull();
        img2.Should().NotBeNull();
        img1!.Dimension.Should().Be(new Dimension(thumbW, thumbH));
        img2!.Dimension.Should().Be(new Dimension(thumbW, thumbH));

        var pixel1 = img1.GetPixel(10, 10);
        pixel1.R.Should().Be(255);
        pixel1.G.Should().Be(0);
        pixel1.B.Should().Be(0);

        var pixel2 = img2.GetPixel(10, 10);
        pixel2.R.Should().Be(0);
        pixel2.G.Should().Be(255);
        pixel2.B.Should().Be(0);
    }

    [Fact(DisplayName = "GetSaveGames returns thread-safe snapshots, DeleteSaveGame updates compatible list, and SaveGameModel.Files is isolated")]
    public async Task SaveLists_SnapshotAndDeleteAndFilesIsolation()
    {
        var manager = CreateManager();
        var generator = new ControlledScreenshotGenerator(
            getImage: () => new Image((4, 4), ImageType.Rgba),
            generatePng: (image, stream) => image.SavePng(stream, null));

        var save1 = await manager.WriteNewSaveGameAsync(m_world, "Save 1", generator, SaveGameType.Default);
        var save2 = await manager.WriteNewSaveGameAsync(m_world, "Save 2", generator, SaveGameType.Default);
        save1.Success.Should().BeTrue();
        save2.Success.Should().BeTrue();

        // SaveGameModel.Files must not share WorldBase's static s_fileModels buffer
        ReferenceEquals(save1.SaveGame.Model!.Files.Files, save2.SaveGame.Model!.Files.Files).Should().BeFalse();

        // Snapshot returned by GetSaveGames must remain stable while concurrent saves occur
        List<SaveGame> snapshot = manager.GetSaveGames();
        snapshot.Should().HaveCount(2);

        var save3Task = manager.WriteNewSaveGameAsync(m_world, "Save 3", generator, SaveGameType.Default);
        int enumerated = 0;
        foreach (var _ in snapshot)
            enumerated++;
        enumerated.Should().Be(2);

        var save3 = await save3Task;
        save3.Success.Should().BeTrue();
        manager.GetSaveGames().Should().HaveCount(3);

        // Deleting a save must remove it from both all saves and compatible-only saves
        manager.DeleteSaveGame(save1.SaveGame).Should().BeTrue();
        manager.GetSaveGames(compatibleOnly: false).Select(s => s.FileName).Should().NotContain(save1.FileName);
        manager.GetSaveGames(compatibleOnly: true).Select(s => s.FileName).Should().NotContain(save1.FileName);
    }

    private sealed class ControlledScreenshotGenerator(
        Func<Image?> getImage,
        Action<Image, Stream> generatePng) : IScreenshotGenerator
    {
        public Image? GetImage() => getImage();
        public void GeneratePngImage(Image image, Stream stream) => generatePng(image, stream);
    }
}
