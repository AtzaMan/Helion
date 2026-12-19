using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Helion.Maps;
using Helion.Maps.Bsp.Zdbsp;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Util;

namespace Helion.Tests.Unit.ZScript;

/// <summary>
/// Process-wide cache for read-only mod <see cref="ArchiveCollection"/> instances and
/// ZDBSP-compiled <see cref="IMap"/> data used across integration tests. Eliminates
/// hundreds of redundant PK3/DECORATE/ZScript compilations and ZDBSP node builds while
/// giving each test a fresh per-world Config, GlobalData, AudioSystem, and SinglePlayerWorld.
/// </summary>
internal static class SharedModTestCache
{
    private static readonly object SyncLock = new();
    private static readonly Dictionary<string, ArchiveCollection> ArchiveCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<ArchiveCollection> CachedSet = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<(ArchiveCollection Archives, string MapName), IMap> PerArchiveMapCache = new();
    private static readonly Dictionary<string, IMap> FileMapCache = new(StringComparer.OrdinalIgnoreCase);

    public static ArchiveCollection GetOrLoadArchive(string iwadPath, params string[] pwadPaths) =>
        GetOrLoadArchive(iwadPath, IWadType.Doom2, pwadPaths);

    public static ArchiveCollection GetOrLoadArchive(string iwadPath, IWadType iwadType, params string[] pwadPaths)
    {
        string normalizedIwad = Path.GetFullPath(iwadPath);
        string[] normalizedPwads = pwadPaths.Select(Path.GetFullPath).ToArray();
        string key = $"{(int)iwadType}|{normalizedIwad}|{string.Join("|", normalizedPwads)}";

        lock (SyncLock)
        {
            if (ArchiveCache.TryGetValue(key, out var cached))
            {
                if (cached.IsDisposed)
                    throw new InvalidOperationException($"Cached ArchiveCollection '{key}' was unexpectedly disposed by a test.");
                cached.Definitions.ClearLevelSectorColorMaps();
                cached.DataCache.ResetForReuse();
                return cached;
            }
        }

        var config = WorldAllocator.CreateConfig();
        var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwadArchive = new Wad(new EntryPath(normalizedIwad), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(iwadType),
        };
        archives.Load(normalizedPwads, iwad: null, iwadOverride: iwadArchive, checkGameConfArchives: false).Should().BeTrue();

        lock (SyncLock)
        {
            if (ArchiveCache.TryGetValue(key, out var existing) && !existing.IsDisposed)
            {
                archives.Dispose();
                existing.Definitions.ClearLevelSectorColorMaps();
                existing.DataCache.ResetForReuse();
                return existing;
            }

            ArchiveCache[key] = archives;
            CachedSet.Add(archives);
            return archives;
        }
    }

    public static IMap GetOrBuildMap(ArchiveCollection archives, string mapName)
    {
        string upperMap = mapName.ToUpperInvariant();
        bool isCachedArchive = IsCached(archives);

        if (isCachedArchive)
        {
            lock (SyncLock)
            {
                if (PerArchiveMapCache.TryGetValue((archives, upperMap), out var cachedPerArchive))
                    return cachedPerArchive;
            }
        }

        var map = archives.FindMap(mapName) ?? throw new Exception($"Failed to load {mapName}");
        string fullPath = Path.GetFullPath(map.ArchivePath);
        string tempRoot = Path.GetFullPath(Path.GetTempPath());
        bool isTempFile = fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase);
        string fileKey = $"{fullPath}|{upperMap}";

        if (!isTempFile)
        {
            lock (SyncLock)
            {
                if (FileMapCache.TryGetValue(fileKey, out var cachedByFile))
                {
                    if (isCachedArchive)
                        PerArchiveMapCache[(archives, upperMap)] = cachedByFile;
                    return cachedByFile;
                }
            }
        }

        var zdbsp = new Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, mapName, out var outputMap).Should().BeTrue();
        outputMap!.Behavior = map.Behavior;

        lock (SyncLock)
        {
            if (!isTempFile)
                FileMapCache[fileKey] = outputMap;
            if (isCachedArchive)
                PerArchiveMapCache[(archives, upperMap)] = outputMap;
            return outputMap;
        }
    }

    public static bool IsCached(ArchiveCollection? archives)
    {
        if (archives == null)
            return false;
        lock (SyncLock)
            return CachedSet.Contains(archives);
    }

    public static void DisposeIfNotCached(ArchiveCollection? archives)
    {
        if (archives != null && !IsCached(archives))
            archives.Dispose();
    }
}
