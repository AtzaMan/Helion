using NAudio.Wave;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using ZMusicWrapper;

namespace Helion.Audio;

public static class AudioHelper
{
    private const ushort DmxHeader = 3;
    private const int DmxPadding = 16;
    private const int SampleRateArbitraryCutoff = 5000;
    private const int DataBeforeSamplesSize = 2 + 2 + 4 + DmxPadding;
    private const int MinRequiredDmxLength = DataBeforeSamplesSize + DmxPadding;

    public struct WavFormat
    {
        public int Channels { get; set; }
        public int SampleRate { get; set; }
        public int BitsPerSample { get; set; }
    };

    public static bool IsWave(byte[] data) =>
        data.Length >= 4 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F';

    public static bool IsDoomSound(byte[] data)
    {
        if (data.Length < 8)
            return false;

        int offset = 0;
        if (ReadUInt16(data, ref offset) != 3)
            return false;

        return true;
    }

    public static bool TryReadDoomSound(byte[] data, out int sampleRate, out Span<byte> sampleData, out string? error)
    {
        if (!TryReadDoomSound(data, out sampleRate, out int sampleOffset, out int sampleLength, out error))
        {
            sampleData = [];
            return false;
        }

        sampleData = new Span<byte>(data, sampleOffset, sampleLength);
        return true;
    }

    public static bool TryReadDoomSound(byte[] data, out int sampleRate, out int sampleOffset, out int sampleLength, out string? error)
    {
        error = "Invalid Doom sound.";
        sampleRate = 0;
        sampleOffset = 0;
        sampleLength = 0;

        if (data.Length < MinRequiredDmxLength)
            return false;

        int offset = 0;
        if (ReadUInt16(data, ref offset) != DmxHeader)
            return false;

        sampleRate = ReadUInt16(data, ref offset);
        if (sampleRate < SampleRateArbitraryCutoff)
            return false;

        int numSamples = ReadInt32(data, ref offset);
        if (numSamples < 0 || data.Length < DataBeforeSamplesSize + numSamples - DmxPadding)
            return false;

        sampleOffset = offset;
        sampleLength = numSamples;
        error = null;
        return true;
    }

    public static bool TryReadWav(byte[] data, out WavFormat format, out Span<byte> sampleData)
    {
        if (!TryReadWav(data, out format, out byte[] buffer))
        {
            sampleData = [];
            return false;
        }

        sampleData = buffer;
        return true;
    }

    public static bool TryReadWav(byte[] data, out WavFormat format, out byte[] sampleData)
    {
        format = default;

        try
        {
            using MemoryStream ms = new(data);
            using WaveFileReader reader = new(ms);

            format.Channels = reader.WaveFormat.Channels;
            format.SampleRate = reader.WaveFormat.SampleRate;
            format.BitsPerSample = reader.WaveFormat.BitsPerSample;

            var buffer = new byte[reader.Length];
            reader.ReadExactly(buffer);
            sampleData = buffer;
            return true;
        }
        catch
        {
            sampleData = [];
            return false;
        }
    }

    private static readonly object s_zmusicLock = new();
    private static readonly byte[] s_zmusicDecodeBuffer = new byte[32768];

    public static bool TryConvertThroughZMusic(byte[] data, out int sampleRate, out bool stereo, out SampleType sampleType, out Span<byte> convertedData)
    {
        if (!TryConvertThroughZMusic(data, out sampleRate, out stereo, out sampleType, out byte[] buffer))
        {
            convertedData = default;
            return false;
        }

        convertedData = buffer;
        return true;
    }

    public static bool TryConvertThroughZMusic(byte[] data, out int sampleRate, out bool stereo, out SampleType sampleType, out byte[] convertedData)
    {
        if (data.Length == 0)
        {
            convertedData = [];
            sampleRate = 0;
            stereo = false;
            sampleType = default;
            return false;
        }

        lock (s_zmusicLock)
        {
            // ZMusicWrapper.ZSoundDecoder passes isstatic=true to native CreateDecoder and unpins `data`
            // as soon as the constructor returns. Pin `data` for the full decoder lifetime so GC compaction
            // or collection cannot invalidate the native pointer during DecodeRead/Dispose.
            var pinnedData = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                using var decoder = new ZSoundDecoder(data);
                if (decoder.SampleRate == 0)
                {
                    convertedData = [];
                    sampleRate = 0;
                    stereo = false;
                    sampleType = default;
                    return false;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(32768 * 16);
                int totalLength = 0;
                try
                {
                    while (true)
                    {
                        int length = decoder.DecodeRead(s_zmusicDecodeBuffer);
                        if (length <= 0)
                            break;

                        if (totalLength + length > rented.Length)
                        {
                            int newSize = Math.Max(rented.Length * 2, totalLength + length);
                            byte[] grown = ArrayPool<byte>.Shared.Rent(newSize);
                            Buffer.BlockCopy(rented, 0, grown, 0, totalLength);
                            ArrayPool<byte>.Shared.Return(rented);
                            rented = grown;
                        }

                        Buffer.BlockCopy(s_zmusicDecodeBuffer, 0, rented, totalLength, length);
                        totalLength += length;
                    }

                    if (totalLength == 0)
                    {
                        convertedData = [];
                        sampleRate = 0;
                        stereo = false;
                        sampleType = default;
                        return false;
                    }

                    sampleRate = decoder.SampleRate;
                    stereo = decoder.Stereo;
                    sampleType = decoder.SampleType;
                    convertedData = GC.AllocateUninitializedArray<byte>(totalLength);
                    Buffer.BlockCopy(rented, 0, convertedData, 0, totalLength);
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            catch (DllNotFoundException)
            {
                convertedData = [];
                sampleRate = 0;
                stereo = false;
                sampleType = default;
                return false;
            }
            finally
            {
                pinnedData.Free();
            }
        }
    }

    private static ushort ReadUInt16(byte[] data, ref int offset)
    {
        ushort value = (ushort)(data[offset] | data[offset + 1] << 8);
        offset += 2;
        return value;
    }

    private static int ReadInt32(byte[] data, ref int offset)
    {
        int value = data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24;
        offset += 4;
        return value;
    }
}
