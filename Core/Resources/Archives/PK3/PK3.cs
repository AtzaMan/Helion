using System;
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

    private void ZipDataToEntry(ZipArchiveEntry zipEntry)
    {
        if (ZipEntryDirectory(zipEntry))
            return;

        var resourceNamespace = NamespaceFromEntryPath(zipEntry.FullName);
        var entryPath = EntryPath.CreatePathedEntry(zipEntry.FullName, resourceNamespace);
        Entries.Add(new PK3Entry(this, zipEntry, entryPath, resourceNamespace, m_indexGenerator.GetIndex(this)));
    }

    private static string NormalizeSortPath(string fullName) =>
        fullName.Contains('\\') ? fullName.Replace('\\', '/') : fullName;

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
                .OrderBy(static e => NormalizeSortPath(e.FullName), StringComparer.OrdinalIgnoreCase);

            foreach (var entry in sortedEntries)
                ZipDataToEntry(entry);
        }
        catch (Exception e)
        {
            throw new Exception($"Unexpected error when reading PK3: {e.Message}");
        }
    }
}
