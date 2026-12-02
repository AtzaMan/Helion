using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using FluentAssertions;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Entries;
using Xunit;

namespace Helion.Tests.Unit.Archives.Pk3;

public class Pk3ThreadSafetyTests
{
    [Fact(DisplayName = "PK3Entry supports concurrent ReadDataAsync, ReadData, and GetStream without corruption")]
    public void ConcurrentPk3EntryReadsAreThreadSafe()
    {
        string tempPk3 = Path.Combine(Path.GetTempPath(), $"helion_pk3_mt_{Guid.NewGuid():N}.pk3");
        var expectedByName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using (var zip = ZipFile.Open(tempPk3, ZipArchiveMode.Create))
            {
                for (int i = 0; i < 16; i++)
                {
                    string name = $"sounds/test_{i}.bin";
                    byte[] payload = new byte[4096 + i * 317];
                    for (int b = 0; b < payload.Length; b++)
                        payload[b] = (byte)((b * 31 + i * 17) & 0xFF);

                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using var stream = entry.Open();
                    stream.Write(payload, 0, payload.Length);
                    expectedByName[name] = payload;
                }
            }

            using var pk3 = new PK3(new EntryPath(tempPk3), new IndexGenerator());
            pk3.Entries.Should().HaveCount(16);

            Parallel.For(0, 8, worker =>
            {
                for (int round = 0; round < 20; round++)
                {
                    for (int i = 0; i < pk3.Entries.Count; i++)
                    {
                        var entry = pk3.Entries[(i + worker) % pk3.Entries.Count];
                        byte[] expected = expectedByName[entry.Path.FullPath];

                        byte[] actual = (round % 3) switch
                        {
                            0 => entry.ReadDataAsync(),
                            1 => entry.ReadData(),
                            _ => ReadAllStream(entry)
                        };

                        actual.Should().Equal(expected);
                    }
                }
            });

            var firstEntry = pk3.Entries[0];
            pk3.Dispose();
            Action readAfterDispose = () => firstEntry.ReadDataAsync();
            readAfterDispose.Should().Throw<ObjectDisposedException>();
        }
        finally
        {
            if (File.Exists(tempPk3))
                File.Delete(tempPk3);
        }
    }

    private static byte[] ReadAllStream(Entry entry)
    {
        using var stream = entry.GetStream();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
