using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Helion.Graphics;
using Helion.Models;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.MapInfo;
using Helion.Util;
using Helion.Util.Configs;
using Helion.World.Util;
using NLog;

namespace Helion.World.Save;

public readonly struct SaveGameEvent(SaveGame saveGame, WorldModel worldModel, string filename, bool success, Exception? ex = null, string errorMessage = "")
{
    public readonly SaveGame SaveGame = saveGame;
    public readonly WorldModel WorldModel = worldModel;
    public readonly string FileName = filename;
    public readonly bool Success = success;
    public readonly Exception? Exception = ex;
    public readonly string ErrorMessage = errorMessage;
}

public class SaveGameManager
{
    public const string LegacyQuickPrefix = "Quick:";
    public const string LegacyAutoPrefix = "Auto:";
    public static readonly int MaxLegacyPrefixLength = Math.Max(LegacyQuickPrefix.Length, LegacyAutoPrefix.Length);
    public static readonly string[] LegacyPrefixes = [LegacyQuickPrefix, LegacyAutoPrefix];

    public const string QuickPrefix = "Quick";
    public const string AutoPrefix = "Auto";
    public static readonly int MaxPrefixLength = Math.Max(QuickPrefix.Length, AutoPrefix.Length);

    public static string GetPrefix(SaveGameType type)
    {
        return type switch
        {
            SaveGameType.Auto => AutoPrefix,
            SaveGameType.Quick => QuickPrefix,
            _ => string.Empty,
        };
    }
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    // WorldBase.ToWorldModel() populates static reusable WorldModel/DynamicArray buffers (and ACS SaveBuffer).
    // Hold this gate from ToWorldModel() through JSON byte serialization so overlapping saves never race on them.
    private static readonly SemaphoreSlim s_worldModelSerializeLock = new(1, 1);

    private readonly IConfig m_config;
    private readonly PathsManager m_pathsManager;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly string? m_saveDirCommandLineArg;
    private readonly object m_savesLock = new();
    private readonly object m_saveQueueLock = new();
    private readonly List<SaveGame> m_currentSaves = [];
    private readonly List<SaveGame> m_matchingSaves = [];
    private readonly Comparison<SaveGame> m_saveComparison = new(CompareSaveCompatibilityAndDates);
    private Task m_previousDiskSave = Task.CompletedTask;
    private DateTime m_lastSaveDate;
    private bool m_currentSavesLoaded;

    public event EventHandler<SaveGameEvent>? GameSaved;

    public SaveGameManager(IConfig config, PathsManager pathsManager, ArchiveCollection archiveCollection, string? saveDirCommandLineArg)
    {
        m_config = config;
        m_pathsManager = pathsManager;
        m_archiveCollection = archiveCollection;
        m_saveDirCommandLineArg = saveDirCommandLineArg;
        SaveGame.AllocateJsonMapping();
    }

    private string GetSaveDir()
    {
        if (!string.IsNullOrEmpty(m_saveDirCommandLineArg) && EnsureDirectoryExists(m_saveDirCommandLineArg))
            return m_saveDirCommandLineArg;

        return m_pathsManager.UserDataFolder;
    }

    private static bool EnsureDirectoryExists(string path)
    {
        if (Directory.Exists(path))
            return true;

        try
        {
            Directory.CreateDirectory(path);
            return true;
        }
        catch
        {
            Log.Error("Failed to create directory {dir}", path);
            return false;
        }
    }

    public void LoadCurrentSaveFiles()
    {
        lock (m_savesLock)
            LoadCurrentSaveFilesLocked();
    }

    private void LoadCurrentSaveFilesLocked()
    {
        if (m_currentSavesLoaded)
            return;

        var saves = ReadSaveGameFiles();
        foreach (var save in saves)
        {
            save.VerificationResult = CheckIfSaveModelCompatible(save.Model);
            m_currentSaves.Add(save);
            if (save.VerificationResult == SaveVerificationResult.Success)
                m_matchingSaves.Add(save);
        }
        m_currentSavesLoaded = true;
    }

    public bool SaveFileExists(string filename)
    {
        string filePath = Path.Combine(GetSaveDir(), filename);
        return File.Exists(filePath);
    }

    public SaveGame ReadSaveGame(string filename) => new(GetSaveDir(), filename);

    public Task<SaveGameEvent> WriteNewSaveGameAsync(IWorld world, string title, IScreenshotGenerator screenshotGenerator, SaveGameType type = SaveGameType.Default) =>
        WriteSaveGameAsync(world, title, screenshotGenerator, null, type);

    public async Task<SaveGameEvent> WriteSaveGameAsync(IWorld world, string title, IScreenshotGenerator screenshotGenerator, SaveGame? existingSave, SaveGameType type = SaveGameType.Default)
    {
        bool ownsModelLock = false;
        TaskCompletionSource? nextDiskGate = null;

        try
        {
            // Synchronously wait only for any prior save's fast in-memory JSON serialization to release
            // WorldBase's static WorldModel buffers, while staying on the caller (main/GL) thread.
            s_worldModelSerializeLock.Wait();
            ownsModelLock = true;

            var worldModel = world.ToWorldModel();
            var mapName = world.MapInfo.GetMapNameWithPrefix(world.ArchiveCollection.Language);
            var image = CloneScreenshotImage(screenshotGenerator.GetImage());
            var saveDir = GetSaveDir();
            var saveGameModel = SaveGame.CreateSaveGameModel(worldModel, mapName, title, image != null, DateTime.Now);

            // Enqueue disk persistence in strict FIFO capture order so overlapping saves never fail
            // with "(Save in progress)", never collide on rotating slots, and never reorder writes.
            Task previousDiskSave;
            nextDiskGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m_saveQueueLock)
            {
                previousDiskSave = m_previousDiskSave;
                m_previousDiskSave = nextDiskGate.Task;
            }

            var diskGate = nextDiskGate;
            Task<SaveGameEvent> saveTask = Task.Run(() => WriteSaveGameBackgroundAsync(
                worldModel, saveGameModel, saveDir, existingSave, type, screenshotGenerator, image, previousDiskSave, diskGate));

            // Ownership of s_worldModelSerializeLock and diskGate has transferred to the background task.
            ownsModelLock = false;
            nextDiskGate = null;

            return await saveTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ownsModelLock)
                s_worldModelSerializeLock.Release();
            nextDiskGate?.TrySetResult();

            string filename = existingSave?.FileName ?? "file";
            Log.Error(ex, "Failed to prepare save game {FileName}", filename);
            return new SaveGameEvent(null!, null!, filename, false, ex, ex.Message);
        }
    }

    private async Task<SaveGameEvent> WriteSaveGameBackgroundAsync(
        WorldModel worldModel, SaveGameModel saveGameModel, string saveDir,
        SaveGame? existingSave, SaveGameType type, IScreenshotGenerator screenshotGenerator,
        Image? image, Task previousDiskSave, TaskCompletionSource diskGate)
    {
        byte[]? worldJsonBytes = null;
        Exception? serializeException = null;

        try
        {
            worldJsonBytes = SaveGame.SerializeWorldModel(worldModel);
        }
        catch (Exception ex)
        {
            serializeException = ex;
            Log.Error(ex, "Failed to serialize world model for save game");
        }
        finally
        {
            s_worldModelSerializeLock.Release();
        }

        try
        {
            await previousDiskSave.ConfigureAwait(false);

            if (serializeException != null || worldJsonBytes == null)
            {
                string failedName = existingSave?.FileName ?? "file";
                return new SaveGameEvent(new SaveGame(saveDir, failedName, saveGameModel), worldModel, failedName, false,
                    serializeException, serializeException?.Message ?? "Failed to serialize world model");
            }

            string filename;
            lock (m_savesLock)
            {
                existingSave = GetExistingSaveLocked(existingSave, type);
                filename = existingSave?.FileName ?? GetNewSaveNameLocked(type);

                DateTime now = DateTime.Now;
                if (now <= m_lastSaveDate)
                    now = m_lastSaveDate.AddTicks(1);
                m_lastSaveDate = now;
                saveGameModel.Date = now;
            }

            var saveEvent = SaveGame.WriteSaveGame(worldModel, worldJsonBytes, saveGameModel, saveDir, filename, screenshotGenerator, image);

            if (saveEvent.Success)
            {
                saveEvent.SaveGame.VerificationResult = SaveVerificationResult.Success;
                lock (m_savesLock)
                    AddOrUpdateSaveGameLocked(saveEvent.SaveGame);
            }
            else if (saveEvent.Exception != null)
            {
                Log.Error(saveEvent.Exception, "Failed to write save game {FileName}", filename);
            }

            InvokeGameSavedSafely(saveEvent);
            return saveEvent;
        }
        catch (Exception ex)
        {
            string failedName = existingSave?.FileName ?? "file";
            Log.Error(ex, "Failed to write save game {FileName}", failedName);
            return new SaveGameEvent(new SaveGame(saveDir, failedName, saveGameModel), worldModel, failedName, false, ex, ex.Message);
        }
        finally
        {
            diskGate.TrySetResult();
        }
    }

    private void InvokeGameSavedSafely(SaveGameEvent saveEvent)
    {
        var handler = GameSaved;
        if (handler == null)
            return;

        try
        {
            handler.Invoke(this, saveEvent);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception in GameSaved event handler");
        }
    }

    private static Image? CloneScreenshotImage(Image? image)
    {
        if (image == null)
            return null;

        int pixelCount = image.Dimension.Area;
        if (pixelCount <= 0 || image.m_pixels.Length < pixelCount)
            return null;

        // Copy only the active thumbnail pixels so Renderer's reused framebuffer buffer can never
        // be mutated concurrently while PNG encoding runs in the background.
        uint[] pixels = new uint[pixelCount];
        Array.Copy(image.m_pixels, 0, pixels, 0, pixelCount);
        return new Image(pixels, image.Dimension, image.ImageType, image.Offset, image.Namespace);
    }

    private void AddOrUpdateSaveGameLocked(SaveGame newSaveGame)
    {
        AddOrUpdateSaveGame(newSaveGame, m_currentSaves);
        if (newSaveGame.VerificationResult == SaveVerificationResult.Success)
            AddOrUpdateSaveGame(newSaveGame, m_matchingSaves);
    }

    private static void AddOrUpdateSaveGame(SaveGame newSaveGame, List<SaveGame> saveList)
    {
        for (int i = 0; i < saveList.Count; i++)
        {
            var save = saveList[i];
            if (save.Type == newSaveGame.Type && save.FileName == newSaveGame.FileName)
            {
                saveList[i] = newSaveGame;
                return;
            }
        }

        saveList.Add(newSaveGame);
    }

    private SaveGame? GetExistingSaveLocked(SaveGame? existingSave, SaveGameType type)
    {
        var saveGames = GetSaveGamesLocked(compatibleOnly: true);

        if (existingSave == null && type == SaveGameType.Auto && m_config.Game.RotatingAutoSaves > 0)
        {
            var autoSaves = saveGames.Where(x => x.Type == SaveGameType.Auto);
            if (autoSaves.Any() && autoSaves.Count() >= m_config.Game.RotatingAutoSaves)
                existingSave = autoSaves.Last();
        }

        if (existingSave == null && type == SaveGameType.Quick && m_config.Game.RotatingQuickSaves > 0)
        {
            var quickSaves = saveGames.Where(x => x.Type == SaveGameType.Quick);
            if (quickSaves.Any() && quickSaves.Count() >= m_config.Game.RotatingQuickSaves)
                existingSave = quickSaves.Last();
        }

        return existingSave;
    }

    private SaveVerificationResult CheckIfSaveModelCompatible(SaveGameModel? model)
    {
        if (model == null)
            return SaveVerificationResult.Unknown;

        return ModelVerification.VerifyModelFiles(model.Files, m_archiveCollection, null);
    }

    /// <summary>
    /// Gets save games, ordered by compatible first, then newest first.
    /// </summary>
    public List<SaveGame> GetSaveGames(bool compatibleOnly = false)
    {
        lock (m_savesLock)
            return [.. GetSaveGamesLocked(compatibleOnly)];
    }

    private List<SaveGame> GetSaveGamesLocked(bool compatibleOnly)
    {
        LoadCurrentSaveFilesLocked();
        var saves = compatibleOnly ? m_matchingSaves : m_currentSaves;
        saves.Sort(m_saveComparison);
        return saves;
    }

    private List<SaveGame> ReadSaveGameFiles()
    {
        string saveDir = GetSaveDir();
        if (!Directory.Exists(saveDir))
            return [];

        return [.. Directory.GetFiles(saveDir, "*.hsg")
            .Select(f => new SaveGame(saveDir, Path.GetFileName(f)))
            .OrderByDescending(f => f.Model?.Date)];
    }

    public bool DeleteSaveGame(SaveGame saveGame)
    {
        try
        {
            if (File.Exists(saveGame.FilePath))
                File.Delete(saveGame.FilePath);

            lock (m_savesLock)
            {
                m_currentSaves.Remove(saveGame);
                m_matchingSaves.Remove(saveGame);
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private string GetNewSaveNameLocked(SaveGameType type)
    {
        int number = 0;
        var searchSaves = m_currentSaves.Where(x => x.Type == type);
        while (true)
        {
            string name = GetSaveName(number, type);
            if (searchSaves.Any(x => x.FileName.Equals(name, StringComparison.OrdinalIgnoreCase)))
                number++;
            else
                return name;
        }
    }

    private static string GetSaveName(int number, SaveGameType type)
    {
        return type switch
        {
            SaveGameType.Auto => $"{SaveGame.AutoPrefix}{number}.hsg",
            SaveGameType.Quick => $"{SaveGame.QuickPrefix}{number}.hsg",
            _ => $"{SaveGame.DefaultPrefix}{number}.hsg",
        };
    }

    private static int CompareSaveCompatibilityAndDates(SaveGame x, SaveGame y)
    {
        if (x.Model == null)
            return 1;

        if (y.Model == null)
            return -1;

        // sort compatible saves first
        if (x.VerificationResult != y.VerificationResult)
            return GetSortPriority(x.VerificationResult).CompareTo(GetSortPriority(y.VerificationResult));

        // then by most recent first
        return y.Model.Date.CompareTo(x.Model.Date);

    }

    private static int GetSortPriority(SaveVerificationResult result) => result switch
    {
        SaveVerificationResult.Success => 0,
        SaveVerificationResult.IncorrectOrder => 1,
        SaveVerificationResult.DifferentFiles => 2,
        SaveVerificationResult.DifferentIwad => 3,
        _ => 4
    };
}
