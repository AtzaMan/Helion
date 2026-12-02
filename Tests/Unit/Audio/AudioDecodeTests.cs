using System;
using System.IO;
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
}
