using System;

namespace Helion.Resources.Voxels;

/// <summary>
/// One mip level decoded from a Ken Silverman KVX voxel file (ported from UZDoom FVoxelMipLevel).
/// Coordinate system in KVX data: X = width (left/right), Y = depth (front/back), Z = height (top-down 0..SizeZ-1).
/// </summary>
public sealed class KvxMipLevel
{
    public int SizeX { get; init; }
    public int SizeY { get; init; }
    public int SizeZ { get; init; }

    /// <summary>Pivot coordinates decoded from 24.8 fixed-point (raw / 256.0).</summary>
    public double PivotX { get; init; }
    public double PivotY { get; init; }
    public double PivotZ { get; init; }

    /// <summary>Length SizeX + 1; byte offset into SlabData for column X (with header offset table subtracted).</summary>
    public required int[] OffsetX { get; init; }

    /// <summary>Length SizeX * (SizeY + 1); relative byte offset within column X for sub-column (X, Y).</summary>
    public required ushort[] OffsetXY { get; init; }

    /// <summary>Packed voxel slab stream: sequence of (ztop, zleng, backfacecull, color[zleng]).</summary>
    public required byte[] SlabData { get; init; }

    /// <summary>Returns the byte slice in SlabData containing all slabs for column (x, y).</summary>
    public ReadOnlySpan<byte> GetColumnSlabs(int x, int y)
    {
        int xyBase = x * (SizeY + 1) + y;
        int start = OffsetX[x] + OffsetXY[xyBase];
        int end = OffsetX[x] + OffsetXY[xyBase + 1];
        if ((uint)start > (uint)SlabData.Length || (uint)end > (uint)SlabData.Length || end <= start)
            return ReadOnlySpan<byte>.Empty;
        return SlabData.AsSpan(start, end - start);
    }
}

/// <summary>
/// Full KVX voxel asset containing up to 5 mip levels and an optional 768-byte RGB palette
/// expanded from the trailing 6-bit VGA palette.
/// </summary>
public sealed class KvxVoxelData
{
    public const int MaxMips = 5;

    public string Name { get; }
    public KvxMipLevel?[] Mips { get; } = new KvxMipLevel?[MaxMips];

    /// <summary>
    /// Optional 768-byte (256 * RGB) 8-bit palette. Null when the KVX has no embedded palette
    /// or when VOXELDEF specifies OverridePalette (causing indices to map directly into PLAYPAL).
    /// </summary>
    public byte[]? Palette { get; set; }

    /// <summary>
    /// Pre-built indexed triangle mesh for mip level 0, shared across definitions referencing the same geometry.
    /// </summary>
    public VoxelMeshData? CachedMesh { get; internal set; }

    /// <summary>
    /// Pre-built half-resolution LOD1 indexed triangle mesh (from KVX mip 1 or 2x2x2 downsampled mip 0),
    /// used at medium distances to reduce GPU vertex throughput on dense voxel scenes.
    /// </summary>
    public VoxelMeshData? CachedLodMesh { get; internal set; }

    /// <summary>
    /// Pre-built quarter-resolution LOD2 indexed triangle mesh (from KVX mip 2 or 4x4x4 downsampled geometry),
    /// used at medium-far distances to slash sub-pixel triangle overdraw in dense slaughter-map crowds.
    /// </summary>
    public VoxelMeshData? CachedLod2Mesh { get; internal set; }

    /// <summary>
    /// Pre-built eighth-resolution LOD3 indexed triangle mesh (from embedded KVX mip 3) for very large,
    /// high-triangle models viewed at long distances.
    /// </summary>
    public VoxelMeshData? CachedLod3Mesh { get; internal set; }

    public KvxMipLevel PrimaryMip => Mips[0] ?? throw new InvalidOperationException($"KVX '{Name}' has no mip level 0.");
    public bool HasCustomPalette => Palette != null && Palette.Length == 768;

    public KvxVoxelData(string name, KvxMipLevel?[] mips, byte[]? palette)
    {
        Name = name;
        for (int i = 0; i < Math.Min(mips.Length, MaxMips); i++)
            Mips[i] = mips[i];
        Palette = palette;
    }

    public void RemovePalette() => Palette = null;

    /// <summary>
    /// Creates a lightweight shallow clone sharing immutable mip slab buffers, optionally dropping the embedded palette.
    /// </summary>
    public KvxVoxelData CloneWithPaletteOverride(bool overridePalette)
    {
        var copyMips = new KvxMipLevel?[MaxMips];
        Array.Copy(Mips, copyMips, MaxMips);
        return new KvxVoxelData(Name, copyMips, overridePalette ? null : Palette)
        {
            CachedMesh = CachedMesh,
            CachedLodMesh = CachedLodMesh,
            CachedLod2Mesh = CachedLod2Mesh,
            CachedLod3Mesh = CachedLod3Mesh
        };
    }
}
