using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Helion.Resources.Archives.Entries;
using static Helion.Util.Assertion.Assert;

namespace Helion.Resources.Archives;

/// <summary>
/// A PK3 specific archive implementation.
/// </summary>
public class PK3 : Archive, IDisposable
{
    private static readonly HashSet<string> StructuralTopLevelFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "MAPS", "FILTER", "VOICES", "ZSCRIPT", "ACTORS", "DECORATE", "SBARINFO", "MENUDEF", "AUTOLOAD"
    };

    private static readonly HashSet<string> KnownRootDefinitionLumps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ZSCRIPT", "DECORATE", "MAPINFO", "ZMAPINFO", "EMAPINFO", "UMAPINFO",
        "CVARINFO", "MENUDEF", "GLDEFS", "MODELDEF", "SNDINFO", "SBARINFO",
        "LOADACS", "KEYCONF", "DECALDEF", "ANIMDEFS", "TEXTURES", "TRNSLATE",
        "GAMEINFO", "LANGUAGE", "DEHACKED", "VOXELDEF", "FONTDEFS", "TERRAIN",
        "LOCKDEFS", "SNDSEQ", "XHAIRS"
    };

    internal readonly object SyncRoot = new();
    private readonly ZipArchive m_zipArchive;
    private readonly IIndexGenerator m_indexGenerator;
    private bool m_disposed;

    public PK3(IEntryPath path, IIndexGenerator indexGenerator) : base(path)
    {
        m_zipArchive = new(File.Open(Path.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        m_indexGenerator = indexGenerator;
        Pk3EntriesFromData();
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(m_disposed, this);

    public override void Dispose()
    {
        lock (SyncRoot)
        {
            if (m_disposed)
                return;
            m_disposed = true;
            m_zipArchive.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    private static bool ZipEntryDirectory(ZipArchiveEntry entry)
    {
        bool isSeparator = entry.FullName.EndsWith(DirectorySeparatorChar) ||
                           entry.FullName.EndsWith(AltDirectorySeparatorChar);
        return entry.Length == 0 && isSeparator;
    }

    private void ZipDataToEntry(ZipArchiveEntry zipEntry, int stripPrefixLength)
    {
        if (ZipEntryDirectory(zipEntry))
            return;

        string fullPath = NormalizeSortPath(zipEntry.FullName);
        if (stripPrefixLength > 0 && fullPath.Length > stripPrefixLength)
            fullPath = fullPath.Substring(stripPrefixLength);

        var resourceNamespace = NamespaceFromEntryPath(fullPath);
        var entryPath = EntryPath.CreatePathedEntry(fullPath, resourceNamespace);
        Entries.Add(new PK3Entry(this, zipEntry, entryPath, resourceNamespace, m_indexGenerator.GetIndex(this)));
    }

    private static string NormalizeSortPath(string fullName) =>
        fullName.Contains('\\') ? fullName.Replace('\\', '/') : fullName;

    /// <summary>
    /// Detects GitHub/source-archive style ZIPs where the entire PK3 tree is wrapped inside
    /// a single non-namespace root folder (e.g. "Project_Brutality-0.4.1/ZSCRIPT.zc").
    /// Returns the character length of "&lt;rootFolder&gt;/" to strip, or 0 if no unwrapping applies.
    /// </summary>
    private static int DetectSingleRootWrapperLength(List<ZipArchiveEntry> fileEntries)
    {
        if (fileEntries.Count == 0)
            return 0;

        string? sharedRoot = null;
        bool hasInnerPk3Structure = false;

        for (int i = 0; i < fileEntries.Count; i++)
        {
            string normalized = NormalizeSortPath(fileEntries[i].FullName);
            int firstSlash = normalized.IndexOf('/');
            if (firstSlash <= 0 || firstSlash + 1 >= normalized.Length)
                return 0;

            ReadOnlySpan<char> rootSegment = normalized.AsSpan(0, firstSlash);
            if (sharedRoot == null)
            {
                sharedRoot = rootSegment.ToString();
                if (FolderToNamspace.ContainsKey(sharedRoot) || StructuralTopLevelFolders.Contains(sharedRoot))
                    return 0;
            }
            else if (!rootSegment.Equals(sharedRoot.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (!hasInnerPk3Structure)
            {
                ReadOnlySpan<char> remainder = normalized.AsSpan(firstSlash + 1);
                int secondSlash = remainder.IndexOf('/');
                if (secondSlash < 0)
                {
                    int dot = remainder.IndexOf('.');
                    ReadOnlySpan<char> stem = dot > 0 ? remainder[..dot] : remainder;
                    if (KnownRootDefinitionLumps.GetAlternateLookup<ReadOnlySpan<char>>().Contains(stem))
                        hasInnerPk3Structure = true;
                }
                else
                {
                    ReadOnlySpan<char> innerFolder = remainder[..secondSlash];
                    if (FolderToNamspace.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(innerFolder) ||
                        StructuralTopLevelFolders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(innerFolder))
                        hasInnerPk3Structure = true;
                }
            }
        }

        return sharedRoot != null && hasInnerPk3Structure ? sharedRoot.Length + 1 : 0;
    }

    private void Pk3EntriesFromData()
    {
        try
        {
            // Match GZDoom's deterministic case-insensitive full-path ordering for PK3 entries.
            // LINQ OrderBy is stable, preserving archive order for exact-duplicate paths while
            // matching GZDoom when the same lump stem exists in multiple subdirectories
            // (e.g., Brutal Doom SPRITES/VEHICLES/BIKE/PLSTA0 vs SPRITES/WEAPONS/PLASMAGUN/PLSTA0.png).
            var sortedEntries = m_zipArchive.Entries
                .Where(static e => !ZipEntryDirectory(e))
                .OrderBy(static e => NormalizeSortPath(e.FullName), StringComparer.OrdinalIgnoreCase)
                .ToList();

            int stripPrefixLength = DetectSingleRootWrapperLength(sortedEntries);

            for (int i = 0; i < sortedEntries.Count; i++)
                ZipDataToEntry(sortedEntries[i], stripPrefixLength);
        }
        catch (Exception e)
        {
            throw new Exception($"Unexpected error when reading PK3: {e.Message}");
        }
    }
}
