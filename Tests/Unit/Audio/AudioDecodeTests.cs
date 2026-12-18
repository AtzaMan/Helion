using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Helion.Audio.Impl.Components;
using OpenTK.Audio.OpenAL;
using Xunit;

namespace Helion.Tests.Unit.Audio;

public class AudioDecodeTests
{
    private static byte[] BuildSyntheticDmx(ushort sampleRate, int sampleCount, byte fill)
    {
        // DMX format: uint16 format(3), uint16 sampleRate, int32 numSamples, 16-byte pre-pad, samples, 16-byte post-pad
        byte[] data = new byte[8 + 16 + sampleCount + 16];
        BitConverter.TryWriteBytes(data.AsSpan(0, 2), (ushort)3);
        BitConverter.TryWriteBytes(data.AsSpan(2, 2), sampleRate);
        BitConverter.TryWriteBytes(data.AsSpan(4, 4), sampleCount);
        for (int i = 0; i < sampleCount; i++)
            data[8 + i] = (byte)((fill + i) & 0xFF);
        return data;
    }

    private static byte[] BuildSyntheticWav(int sampleRate, short channels, short bitsPerSample, byte[] pcmPayload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmPayload.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmPayload.Length);
        bw.Write(pcmPayload);
        bw.Flush();
        return ms.ToArray();
    }

    [Fact(DisplayName = "OpenALBuffer.TryDecode decodes DMX without extra copy and rejects empty/corrupt input")]
    public void TryDecodeDmxAndInvalidInput()
    {
        byte[] dmx = BuildSyntheticDmx(11025, 256, 0x40);
        OpenALBuffer.TryDecode(dmx, out var decoded, out var error).Should().BeTrue();
        error.Should().BeNull();
        decoded.SampleRate.Should().Be(11025);
        decoded.Format.Should().Be(ALFormat.Mono8);
        decoded.Length.Should().Be(256);
        ReferenceEquals(decoded.Data, dmx).Should().BeTrue("DMX decoding should slice source buffer without extra copy");
        decoded.AsSpan()[0].Should().Be(0x40);

        OpenALBuffer.TryDecode([], out _, out _).Should().BeFalse();
        OpenALBuffer.TryDecode([1, 2, 3, 4], out _, out _).Should().BeFalse();
    }

    [Fact(DisplayName = "OpenALBuffer.TryDecode decodes WAV safely across concurrent worker threads")]
    public void TryDecodeWavConcurrently()
    {
        byte[] pcm = new byte[1024];
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = (byte)(i & 0xFF);
        byte[] wav = BuildSyntheticWav(22050, channels: 1, bitsPerSample: 16, pcm);

        Parallel.For(0, 32, _ =>
        {
            OpenALBuffer.TryDecode(wav, out var decoded, out var error).Should().BeTrue();
            error.Should().BeNull();
            decoded.SampleRate.Should().Be(22050);
            decoded.Format.Should().Be(ALFormat.Mono16);
            decoded.Length.Should().Be(pcm.Length);
            decoded.AsSpan().ToArray().Should().Equal(pcm);
        });
    }

    [Fact(DisplayName = "OpenALBuffer.TryDecode decodes Project Brutality OGG sounds to full duration")]
    public void TryDecodeProjectBrutalityOggFullDuration()
    {
        string pbPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Wads", "Project_Brutality-0.4.1.zip"));
        if (!File.Exists(pbPath))
            return;

        (string suffix, double expectedSeconds, int expectedSampleRate)[] samples =
        [
            ("SOUNDS/COMBAT/Atmosphere/distant/ext/ar/ar_atmo_ext_dist_1.ogg", 4.740, 48000),
            ("SOUNDS/COMBAT/WEAPONS/Rifle caliber weapons/DMR/arf4.ogg", 4.011, 44100),
            ("SOUNDS/COMBAT/WEAPONS/Rifle caliber weapons/DMR/Sniper_Single_Shot.ogg", 5.408, 44100),
            ("SOUNDS/COMBAT/WEAPONS/Shotguns/Pump Shotgun/3AWFIRE1.ogg", 4.230, 44100),
        ];

        using var zip = ZipFile.OpenRead(pbPath);
        foreach (var (suffix, expectedSeconds, expectedSampleRate) in samples)
        {
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            entry.Should().NotBeNull($"expected entry {suffix}");
            using var ms = new MemoryStream();
            using (var s = entry!.Open())
                s.CopyTo(ms);
            byte[] data = ms.ToArray();

            OpenALBuffer.TryDecode(data, out var decoded, out var error).Should().BeTrue($"decode failed for {suffix}: {error}");
            error.Should().BeNull();
            decoded.SampleRate.Should().Be(expectedSampleRate, suffix);
            int bytesPerFrame = decoded.Format switch
            {
                ALFormat.Mono8 => 1,
                ALFormat.Mono16 => 2,
                ALFormat.Stereo8 => 2,
                ALFormat.Stereo16 => 4,
                ALFormat.MonoFloat32Ext => 4,
                ALFormat.StereoFloat32Ext => 8,
                _ => throw new InvalidOperationException($"Unexpected format {decoded.Format}")
            };
            double actualSeconds = decoded.Length / (double)(decoded.SampleRate * bytesPerFrame);
            actualSeconds.Should().BeApproximately(expectedSeconds, 0.05,
                $"{suffix} decoded as {decoded.Format} sr={decoded.SampleRate} len={decoded.Length} -> {actualSeconds:F3}s vs expected {expectedSeconds:F3}s");
        }
    }
}
