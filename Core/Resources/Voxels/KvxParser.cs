using System;
using System.Buffers.Binary;
using NLog;

namespace Helion.Resources.Voxels;

/// <summary>
/// Binary parser for Ken Silverman KVX voxel models, ported directly from UZDoom's R_LoadKVX (voxels.cpp).
/// Supports up to 5 mip levels, 24.8 fixed-point pivots, slab offset normalization & bounds validation,
/// and 768-byte 6-bit VGA trailing palette expansion.
/// </summary>
public static class KvxParser
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Slab backface cull bitmask constants matching Build/KVX and UZDoom models_voxel.cpp.
    /// </summary>
    public const byte CullLeft = 1 << 0;   // -X face visible
    public const byte CullRight = 1 << 1;  // +X face visible
    public const byte CullFront = 1 << 2;  // -Y face visible
    public const byte CullBack = 1 << 3;   // +Y face visible
    public const byte CullTop = 1 << 4;    // -Z face visible (KVX top = lower Z)
    public const byte CullBottom = 1 << 5; // +Z face visible (KVX bottom = higher Z)

    public static KvxVoxelData? Parse(ReadOnlySpan<byte> data, string name)
    {
        if (data.Length < 28)
        {
            Log.Warn($"KVX '{name}' is too small ({data.Length} bytes).");
            return null;
        }

        var mips = new KvxMipLevel?[KvxVoxelData.MaxMips];
        int pos = 0;
        int mipCount = 0;

        for (int mip = 0; mip < KvxVoxelData.MaxMips; mip++)
        {
            int remaining = data.Length - pos;
            if (remaining < 28)
                break;

            // If exactly 768 bytes remain after at least one valid mip, that is the trailing VGA palette.
            if (mipCount > 0 && remaining == 768)
                break;

            int numbytes = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
            if (numbytes < 24 || pos + 4 + numbytes > data.Length)
            {
                if (mipCount > 0)
                    break;
                Log.Warn($"KVX '{name}' mip {mip} has invalid numbytes={numbytes} (file size={data.Length}).");
                return null;
            }

            int hdr = pos + 4;
            int xsiz = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(hdr + 0, 4));
            int ysiz = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(hdr + 4, 4));
            int zsiz = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(hdr + 8, 4));
            int xpiv = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(hdr + 12, 4));
            int ypiv = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(hdr + 16, 4));
            int zpiv = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(hdr + 20, 4));

            if (xsiz <= 0 || xsiz > 256 || ysiz <= 0 || ysiz > 256 || zsiz <= 0 || zsiz > 255)
            {
                if (mipCount > 0)
                    break;
                Log.Warn($"KVX '{name}' mip {mip} has out-of-range dimensions ({xsiz}x{ysiz}x{zsiz}).");
                return null;
            }

            int xOffsetBytes = (xsiz + 1) * 4;
            int xyOffsetBytes = xsiz * (ysiz + 1) * 2;
            int offsetTableSize = xOffsetBytes + xyOffsetBytes;
            int voxDataSize = numbytes - 24 - offsetTableSize;

            if (voxDataSize < 0)
            {
                if (mipCount > 0)
                    break;
                Log.Warn($"KVX '{name}' mip {mip} has negative slab data size ({voxDataSize}).");
                return null;
            }

            int tablePos = hdr + 24;
            var offsetX = new int[xsiz + 1];
            for (int x = 0; x <= xsiz; x++)
            {
                int raw = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(tablePos + x * 4, 4));
                offsetX[x] = raw - offsetTableSize;
            }

            if (offsetX[0] != 0 || offsetX[xsiz] != voxDataSize)
            {
                if (mipCount > 0)
                    break;
                Log.Warn($"KVX '{name}' mip {mip} failed OffsetX validation (OffsetX[0]={offsetX[0]}, OffsetX[{xsiz}]={offsetX[xsiz]}, expected {voxDataSize}).");
                return null;
            }

            int xyTablePos = tablePos + xOffsetBytes;
            int xyCount = xsiz * (ysiz + 1);
            var offsetXY = new ushort[xyCount];
            for (int i = 0; i < xyCount; i++)
                offsetXY[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(xyTablePos + i * 2, 2));

            // Validate per-column offsets don't exceed voxDataSize
            bool offsetsValid = true;
            for (int x = 0; x < xsiz; x++)
            {
                int colBase = x * (ysiz + 1);
                int colEnd = offsetX[x] + offsetXY[colBase + ysiz];
                if (offsetX[x] < 0 || colEnd > voxDataSize || offsetX[x] > offsetX[x + 1])
                {
                    offsetsValid = false;
                    break;
                }
            }

            if (!offsetsValid)
            {
                if (mipCount > 0)
                    break;
                Log.Warn($"KVX '{name}' mip {mip} has out-of-bounds OffsetXY entries.");
                return null;
            }

            var slabData = data.Slice(tablePos + offsetTableSize, voxDataSize).ToArray();

            mips[mip] = new KvxMipLevel
            {
                SizeX = xsiz,
                SizeY = ysiz,
                SizeZ = zsiz,
                PivotX = xpiv / 256.0,
                PivotY = ypiv / 256.0,
                PivotZ = zpiv / 256.0,
                OffsetX = offsetX,
                OffsetXY = offsetXY,
                SlabData = slabData
            };

            mipCount++;
            pos += 4 + numbytes;
        }

        if (mipCount == 0 || mips[0] == null)
            return null;

        byte[]? palette = null;
        if (data.Length - pos == 768)
        {
            palette = new byte[768];
            var palSpan = data.Slice(pos, 768);
            for (int i = 0; i < 768; i++)
            {
                int c = palSpan[i] & 63;
                palette[i] = (byte)((c << 2) | (c >> 4));
            }
        }

        return new KvxVoxelData(name, mips, palette);
    }
}
