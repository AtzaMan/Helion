using OpenTK.Audio.OpenAL;
using System;
using ZMusicWrapper;
using static Helion.Audio.AudioHelper;
using static Helion.Util.Assertion.Assert;

namespace Helion.Audio.Impl.Components;

public readonly struct DecodedAudioPcm
{
    public readonly int SampleRate;
    public readonly ALFormat Format;
    public readonly byte[] Data;
    public readonly int Offset;
    public readonly int Length;

    public DecodedAudioPcm(int sampleRate, ALFormat format, byte[] data, int offset, int length)
    {
        SampleRate = sampleRate;
        Format = format;
        Data = data;
        Offset = offset;
        Length = length;
    }

    public Span<byte> AsSpan() => Data.AsSpan(Offset, Length);
}

public class OpenALBuffer : IDisposable
{
    public int BufferId;
    public int Bytes;
    public int SampleRate;

    private OpenALBuffer(int sampleRate, Span<byte> sampleData, ALFormat format)
    {
        OpenALDebug.Start("Creating buffer");
        BufferId = AL.GenBuffer();
        SampleRate = sampleRate;
        Bytes = sampleData.Length;
        OpenALDebug.End("Creating buffer");
        OpenALDebug.Start("Setting buffer data");
        AL.BufferData<byte>(BufferId, format, sampleData, sampleRate);
        OpenALDebug.End("Setting buffer data");
    }

    ~OpenALBuffer()
    {
        FailedToDispose(this);
        ReleaseUnmanagedResources();
    }

    public static bool TryDecode(byte[] data, out DecodedAudioPcm decoded, out string? error)
    {
        decoded = default;
        error = null;
        if (data.Length == 0)
            return false;

        if (IsWave(data) && TryReadWav(data, out var wavFormat, out byte[] wavSamples) && GetFormat(wavFormat, out var format, out error))
        {
            decoded = new DecodedAudioPcm(wavFormat.SampleRate, format, wavSamples, 0, wavSamples.Length);
            return true;
        }

        if (IsDoomSound(data) && TryReadDoomSound(data, out var sampleRate, out int sampleOffset, out int sampleLength, out error))
        {
            decoded = new DecodedAudioPcm(sampleRate, ALFormat.Mono8, data, sampleOffset, sampleLength);
            return true;
        }

        if (TryConvertThroughZMusic(data, out sampleRate, out var stereo, out var sampleType, out byte[] convertedData) &&
            GetFormat(stereo, sampleType, out format, out error))
        {
            decoded = new DecodedAudioPcm(sampleRate, format, convertedData, 0, convertedData.Length);
            return true;
        }

        error ??= "Unsupported format.";
        return false;
    }

    public static OpenALBuffer CreateFromDecoded(in DecodedAudioPcm decoded) =>
        new(decoded.SampleRate, decoded.AsSpan(), decoded.Format);

    public static OpenALBuffer? Create(byte[] data, out string? error)
    {
        if (!TryDecode(data, out var decoded, out error))
            return null;

        return CreateFromDecoded(in decoded);
    }

    private static bool GetFormat(bool stereo, SampleType sampleType, out ALFormat format, out string? error)
    {
        format = 0;
        if (stereo)
        {
            switch (sampleType)
            {
                case SampleType.UInt8:
                    format = ALFormat.Stereo8;
                    break;
                case SampleType.Int16:
                    format = ALFormat.Stereo16;
                    break;
                case SampleType.Float32:
                    format = ALFormat.StereoFloat32Ext;
                    break;
            }
        }
        else
        {
            switch (sampleType)
            {
                case SampleType.UInt8:
                    format = ALFormat.Mono8;
                    break;
                case SampleType.Int16:
                    format = ALFormat.Mono16;
                    break;
                case SampleType.Float32:
                    format = ALFormat.MonoFloat32Ext;
                    break;
            }
        }

        if (format == 0)
        {
            error = $"Unsupported format stereo:{stereo} sample:{sampleType}";
            return false;
        }

        error = null;
        return true;
    }

    private static bool GetFormat(WavFormat wavFormat, out ALFormat format, out string? error)
    {
        format = 0;
        if (wavFormat.Channels == 1)
        {
            if (wavFormat.BitsPerSample == 8)
                format = ALFormat.Mono8;
            else if (wavFormat.BitsPerSample == 16)
                format = ALFormat.Mono16;
        }
        else if (wavFormat.Channels == 2)
        {
            if (wavFormat.BitsPerSample == 8)
                format = ALFormat.Stereo8;
            else if (wavFormat.BitsPerSample == 16)
                format = ALFormat.Stereo16;
        }
        else
        {
            error = $"Unsupported wave channels:{wavFormat.Channels}. Must be 1 or 2.";
            return false;
        }

        if (format == 0)
        {
            error = $"Unsupported wave bit rate:{wavFormat.BitsPerSample}. Must be 8 or 16.";
            return false;
        }

        error = null;
        return true;
    }

    public void Dispose()
    {
        ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }

    private void ReleaseUnmanagedResources()
    {
        OpenALDebug.Start("Deleting sound buffer");
        AL.DeleteBuffer(BufferId);
        OpenALDebug.End("Deleting sound buffer");
    }
}
