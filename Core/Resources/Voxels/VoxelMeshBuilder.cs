using System;
using System.Collections.Generic;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;

namespace Helion.Resources.Voxels;

/// <summary>
/// Converts decoded KVX voxel slabs into a deduplicated indexed triangle mesh with true 3D neighbor
/// hidden-face culling, 2D greedy quad merging across all 6 face directions, and optional half-resolution
/// LOD1 meshing, plus builds the 16x16 palette lookup texture (ported from UZDoom FVoxelModel & FVoxelTexture).
/// </summary>
public static class VoxelMeshBuilder
{
    // Subtle directional face shading matching Doom fake-contrast aesthetic while keeping flat sector light readable.
    public const float ShadeTop = 1.00f;
    public const float ShadeBottom = 0.80f;
    public const float ShadeX = 0.92f;
    public const float ShadeY = 0.87f;

    // Build LOD1/LOD2/LOD3 meshes for moderately detailed and large voxel models (>= 400 tris / 1,200 indices
    // and minimum extent >= 8 voxels) so dense sparks, gibs, trails, and casings step down smoothly at distance.
    private const int MinLodSourceIndices = 1200;
    private const int MinLod2SourceIndices = 600;
    private const int MinLod3SourceIndices = 600;
    private const int MinLodDimension = 8;

    private const ushort OccupiedBit = 0x8000;
    private const ushort ExteriorBit = 0x4000;

    internal sealed class BuildScratch
    {
        public ushort[] PrimaryGrid = [];
        public ushort[] SecondaryGrid = [];
        public ushort[] Mask = [];
        public int[] FloodQueue = [];
        public readonly List<VoxelMeshVertex> Vertices = new(512);
        public readonly List<uint> Indices = new(1024);
        public readonly Dictionary<VoxelMeshVertex, uint> Dedup = new(512);

        public int[] RentFloodQueue(int length)
        {
            if (FloodQueue.Length < length)
                FloodQueue = new int[length];
            return FloodQueue;
        }

        public ushort[] RentPrimary(int length)
        {
            if (PrimaryGrid.Length < length)
                PrimaryGrid = new ushort[length];
            Array.Clear(PrimaryGrid, 0, length);
            return PrimaryGrid;
        }

        public ushort[] RentSecondary(int length)
        {
            if (SecondaryGrid.Length < length)
                SecondaryGrid = new ushort[length];
            Array.Clear(SecondaryGrid, 0, length);
            return SecondaryGrid;
        }

        public ushort[] RentMask(int length)
        {
            if (Mask.Length < length)
                Mask = new ushort[length];
            return Mask;
        }
    }

    public static VoxelMeshData Build(KvxVoxelData kvx, int mipLevel = 0) =>
        Build(kvx, mipLevel, scratch: null);

    internal static VoxelMeshData Build(KvxVoxelData kvx, int mipLevel, BuildScratch? scratch)
    {
        var mip = (uint)mipLevel < (uint)kvx.Mips.Length && kvx.Mips[mipLevel] != null
            ? kvx.Mips[mipLevel]!
            : kvx.PrimaryMip;

        float voxelScale = mipLevel > 0 ? (1 << mipLevel) : 1.0f;
        return BuildFromMip(mip, voxelScale, (float)mip.PivotX, (float)mip.PivotY, (float)mip.PivotZ, scratch ?? new BuildScratch(), useSecondary: false);
    }

    /// <summary>
    /// Builds the full-detail LOD0 mesh and (for complex models) a half-resolution LOD1 mesh
    /// sharing the same per-worker scratch buffers to minimize load-time work and avoid retaining LOH buffers in ArrayPool.
    /// </summary>
    public static VoxelMeshData BuildWithLod(KvxVoxelData kvx, out VoxelMeshData? lodMesh) =>
        BuildWithLod(kvx, out lodMesh, out _, out _, scratch: null);

    /// <summary>
    /// Builds LOD0 (full detail), LOD1 (2x2x2), and LOD2 (4x4x4 from KVX mip 2 or downsampled mip 1)
    /// meshes for dense slaughter-map rendering scalability.
    /// </summary>
    public static VoxelMeshData BuildWithLod(KvxVoxelData kvx, out VoxelMeshData? lodMesh, out VoxelMeshData? lod2Mesh) =>
        BuildWithLod(kvx, out lodMesh, out lod2Mesh, out _, scratch: null);

    public static VoxelMeshData BuildWithLod(KvxVoxelData kvx, out VoxelMeshData? lodMesh, out VoxelMeshData? lod2Mesh, out VoxelMeshData? lod3Mesh) =>
        BuildWithLod(kvx, out lodMesh, out lod2Mesh, out lod3Mesh, scratch: null);

    internal static VoxelMeshData BuildWithLod(KvxVoxelData kvx, out VoxelMeshData? lodMesh, out VoxelMeshData? lod2Mesh, out VoxelMeshData? lod3Mesh, BuildScratch? scratch)
    {
        lodMesh = null;
        lod2Mesh = null;
        lod3Mesh = null;
        var mip0 = kvx.PrimaryMip;
        int sx = mip0.SizeX, sy = mip0.SizeY, sz = mip0.SizeZ;
        if (sx <= 0 || sy <= 0 || sz <= 0)
            return new VoxelMeshData([], [], Vec3F.Zero, Vec3F.Zero);

        scratch ??= new BuildScratch();
        int gridLen = sx * sy * sz;
        ushort[] grid = scratch.RentPrimary(gridLen);

        if (!FillOccupancyGrid(mip0, grid, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ))
            return new VoxelMeshData([], [], Vec3F.Zero, Vec3F.Zero);

        var lod0 = BuildFromGrid(
            grid, sx, sy, sz,
            minX, maxX, minY, maxY, minZ, maxZ,
            voxelScale: 1.0f,
            (float)mip0.PivotX, (float)mip0.PivotY, (float)mip0.PivotZ,
            scratch);

        int maxDim = Math.Max(sx, Math.Max(sy, sz));
        if (lod0.Indices.Length >= MinLodSourceIndices && maxDim >= MinLodDimension)
        {
            VoxelMeshData candidate;
            if (kvx.Mips.Length > 1 && kvx.Mips[1] != null)
            {
                var mip1 = kvx.Mips[1]!;
                candidate = BuildFromMip(mip1, voxelScale: 2.0f, (float)mip1.PivotX, (float)mip1.PivotY, (float)mip1.PivotZ, scratch, useSecondary: true);
            }
            else
            {
                candidate = BuildDownsampledLod1(grid, sx, sy, sz, minX, maxX, minY, maxY, minZ, maxZ, mip0, scratch);
            }

            if (candidate.Indices.Length > 0 && candidate.Indices.Length < lod0.Indices.Length)
            {
                lodMesh = candidate;

                if (lodMesh.Indices.Length >= MinLod2SourceIndices && maxDim >= MinLodDimension * 2)
                {
                    VoxelMeshData? candidate2 = null;
                    if (kvx.Mips.Length > 2 && kvx.Mips[2] != null)
                    {
                        var mip2 = kvx.Mips[2]!;
                        candidate2 = BuildFromMip(mip2, voxelScale: 4.0f, (float)mip2.PivotX, (float)mip2.PivotY, (float)mip2.PivotZ, scratch, useSecondary: true);
                    }
                    else if (kvx.Mips.Length > 1 && kvx.Mips[1] != null)
                    {
                        candidate2 = BuildDownsampledLodFromMip(kvx.Mips[1]!, voxelScale: 4.0f, scratch);
                    }
                    else
                    {
                        // Synthesize 4x4x4 LOD2 directly from the already-marked 2x2x2 SecondaryGrid when KVX has only mip0.
                        int hx = (sx + 1) >> 1;
                        int hy = (sy + 1) >> 1;
                        int hz = (sz + 1) >> 1;
                        int lod1Len = hx * hy * hz;
                        if (hx > 1 && hy > 1 && hz > 1 && scratch.SecondaryGrid.Length >= lod1Len)
                        {
                            ushort[] lod1Copy = scratch.RentPrimary(lod1Len);
                            Array.Copy(scratch.SecondaryGrid, 0, lod1Copy, 0, lod1Len);
                            candidate2 = BuildDownsampledLod(
                                lod1Copy, hx, hy, hz,
                                minX >> 1, maxX >> 1,
                                minY >> 1, maxY >> 1,
                                minZ >> 1, maxZ >> 1,
                                (float)(mip0.PivotX * 0.25), (float)(mip0.PivotY * 0.25), (float)(mip0.PivotZ * 0.25),
                                voxelScale: 4.0f, scratch);
                        }
                    }

                    if (candidate2 != null && candidate2.Indices.Length > 0 && candidate2.Indices.Length < lodMesh.Indices.Length)
                    {
                        lod2Mesh = candidate2;

                        if (lod2Mesh.Indices.Length >= MinLod3SourceIndices &&
                            maxDim >= MinLodDimension * 4 &&
                            kvx.Mips.Length > 3 && kvx.Mips[3] != null)
                        {
                            var mip3 = kvx.Mips[3]!;
                            var candidate3 = BuildFromMip(mip3, voxelScale: 8.0f, (float)mip3.PivotX, (float)mip3.PivotY, (float)mip3.PivotZ, scratch, useSecondary: true);
                            if (candidate3.Indices.Length > 0 && candidate3.Indices.Length < lod2Mesh.Indices.Length)
                                lod3Mesh = candidate3;
                        }
                    }
                }
            }
        }

        return lod0;
    }

    private static VoxelMeshData? BuildDownsampledLodFromMip(KvxMipLevel mip, float voxelScale, BuildScratch scratch)
    {
        int sx = mip.SizeX, sy = mip.SizeY, sz = mip.SizeZ;
        if (sx <= 1 || sy <= 1 || sz <= 1)
            return null;

        int gridLen = sx * sy * sz;
        ushort[] grid = scratch.RentPrimary(gridLen);
        if (!FillOccupancyGrid(mip, grid, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ))
            return null;
        MarkExteriorAir(grid, sx, sy, sz, minX, maxX, minY, maxY, minZ, maxZ, scratch);
        return BuildDownsampledLod(grid, sx, sy, sz, minX, maxX, minY, maxY, minZ, maxZ, mip, voxelScale, scratch);
    }

    private static VoxelMeshData BuildFromMip(KvxMipLevel mip, float voxelScale, float pivotX, float pivotY, float pivotZ, BuildScratch scratch, bool useSecondary)
    {
        int sx = mip.SizeX, sy = mip.SizeY, sz = mip.SizeZ;
        if (sx <= 0 || sy <= 0 || sz <= 0)
            return new VoxelMeshData([], [], Vec3F.Zero, Vec3F.Zero);

        int gridLen = sx * sy * sz;
        ushort[] grid = useSecondary ? scratch.RentSecondary(gridLen) : scratch.RentPrimary(gridLen);

        if (!FillOccupancyGrid(mip, grid, out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ))
            return new VoxelMeshData([], [], Vec3F.Zero, Vec3F.Zero);

        return BuildFromGrid(grid, sx, sy, sz, minX, maxX, minY, maxY, minZ, maxZ, voxelScale, pivotX, pivotY, pivotZ, scratch);
    }

    private static bool FillOccupancyGrid(
        KvxMipLevel mip,
        ushort[] grid,
        out int minX, out int maxX,
        out int minY, out int maxY,
        out int minZ, out int maxZ)
    {
        int sx = mip.SizeX, sy = mip.SizeY, sz = mip.SizeZ;
        minX = sx; maxX = -1;
        minY = sy; maxY = -1;
        minZ = sz; maxZ = -1;

        for (int x = 0; x < sx; x++)
        {
            int xOff = x * sy;
            for (int y = 0; y < sy; y++)
            {
                var slabs = mip.GetColumnSlabs(x, y);
                if (slabs.Length < 3)
                    continue;

                int colBase = (xOff + y) * sz;
                int pos = 0;
                while (pos + 3 <= slabs.Length)
                {
                    int ztop = slabs[pos];
                    int zleng = slabs[pos + 1];
                    byte cull = slabs[pos + 2];
                    int colStart = pos + 3;

                    if (zleng == 0 || colStart + zleng > slabs.Length)
                        break;

                    int zEnd = Math.Min(ztop + zleng, sz);
                    if (ztop < zEnd)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        if (ztop < minZ) minZ = ztop;
                        if (zEnd - 1 > maxZ) maxZ = zEnd - 1;

                        int lastOff = zEnd - 1 - ztop;
                        for (int offset = 0; offset <= lastOff; offset++)
                        {
                            byte vc = cull;
                            if (offset > 0)
                                vc &= unchecked((byte)~KvxParser.CullTop);
                            if (offset < lastOff)
                                vc &= unchecked((byte)~KvxParser.CullBottom);

                            byte color = slabs[colStart + offset];
                            grid[colBase + ztop + offset] = (ushort)(OccupiedBit | (vc << 8) | color);
                        }
                    }

                    pos = colStart + zleng;
                }
            }
        }

        return maxX >= minX;
    }

    private static VoxelMeshData BuildDownsampledLod1(
        ushort[] srcGrid,
        int sx, int sy, int sz,
        int srcMinX, int srcMaxX,
        int srcMinY, int srcMaxY,
        int srcMinZ, int srcMaxZ,
        KvxMipLevel mip0,
        BuildScratch scratch) =>
        BuildDownsampledLod(srcGrid, sx, sy, sz, srcMinX, srcMaxX, srcMinY, srcMaxY, srcMinZ, srcMaxZ, mip0, voxelScale: 2.0f, scratch);

    private static VoxelMeshData BuildDownsampledLod(
        ushort[] srcGrid,
        int sx, int sy, int sz,
        int srcMinX, int srcMaxX,
        int srcMinY, int srcMaxY,
        int srcMinZ, int srcMaxZ,
        KvxMipLevel srcMip,
        float voxelScale,
        BuildScratch scratch) =>
        BuildDownsampledLod(
            srcGrid, sx, sy, sz,
            srcMinX, srcMaxX, srcMinY, srcMaxY, srcMinZ, srcMaxZ,
            (float)(srcMip.PivotX * 0.5), (float)(srcMip.PivotY * 0.5), (float)(srcMip.PivotZ * 0.5),
            voxelScale, scratch);

    private static VoxelMeshData BuildDownsampledLod(
        ushort[] srcGrid,
        int sx, int sy, int sz,
        int srcMinX, int srcMaxX,
        int srcMinY, int srcMaxY,
        int srcMinZ, int srcMaxZ,
        float pivotX, float pivotY, float pivotZ,
        float voxelScale,
        BuildScratch scratch)
    {
        int hx = (sx + 1) >> 1;
        int hy = (sy + 1) >> 1;
        int hz = (sz + 1) >> 1;
        int lodLen = hx * hy * hz;
        ushort[] lodGrid = scratch.RentSecondary(lodLen);

        int lMinX = srcMinX >> 1, lMaxX = srcMaxX >> 1;
            int lMinY = srcMinY >> 1, lMaxY = srcMaxY >> 1;
            int lMinZ = srcMinZ >> 1, lMaxZ = srcMaxZ >> 1;

            int srcStrideX = sy * sz;
            Span<byte> colors = stackalloc byte[8];
            Span<byte> exposedColors = stackalloc byte[8];
            for (int x = lMinX; x <= lMaxX; x++)
            {
                int x0 = x << 1;
                int xEnd = Math.Min(x0 + 2, sx);
                int dstXOff = x * hy;
                for (int y = lMinY; y <= lMaxY; y++)
                {
                    int y0 = y << 1;
                    int yEnd = Math.Min(y0 + 2, sy);
                    int dstColBase = (dstXOff + y) * hz;
                    for (int z = lMinZ; z <= lMaxZ; z++)
                    {
                        int z0 = z << 1;
                        int zEnd = Math.Min(z0 + 2, sz);
                        int count = 0;
                        int exposedCount = 0;
                        byte cullOr = 0;

                        for (int ix = x0; ix < xEnd; ix++)
                        {
                            int ixOff = ix * srcStrideX;
                            for (int iy = y0; iy < yEnd; iy++)
                            {
                                int srcColBase = ixOff + iy * sz;
                                for (int iz = z0; iz < zEnd; iz++)
                                {
                                    int cellIdx = srcColBase + iz;
                                    ushort cell = srcGrid[cellIdx];
                                    if ((cell & OccupiedBit) == 0)
                                        continue;

                                    byte subCull = (byte)((cell >> 8) & 0x3F);
                                    byte exposed = 0;
                                    if ((subCull & KvxParser.CullLeft) != 0 &&
                                        (ix == srcMinX || (srcGrid[cellIdx - srcStrideX] & ExteriorBit) != 0))
                                        exposed |= KvxParser.CullLeft;
                                    if ((subCull & KvxParser.CullRight) != 0 &&
                                        (ix == srcMaxX || (srcGrid[cellIdx + srcStrideX] & ExteriorBit) != 0))
                                        exposed |= KvxParser.CullRight;
                                    if ((subCull & KvxParser.CullFront) != 0 &&
                                        (iy == srcMinY || (srcGrid[cellIdx - sz] & ExteriorBit) != 0))
                                        exposed |= KvxParser.CullFront;
                                    if ((subCull & KvxParser.CullBack) != 0 &&
                                        (iy == srcMaxY || (srcGrid[cellIdx + sz] & ExteriorBit) != 0))
                                        exposed |= KvxParser.CullBack;
                                    if ((subCull & KvxParser.CullTop) != 0 &&
                                        (iz == srcMinZ || (srcGrid[cellIdx - 1] & ExteriorBit) != 0))
                                        exposed |= KvxParser.CullTop;
                                    if ((subCull & KvxParser.CullBottom) != 0 &&
                                        (iz == srcMaxZ || (srcGrid[cellIdx + 1] & ExteriorBit) != 0))
                                        exposed |= KvxParser.CullBottom;

                                    cullOr |= exposed;
                                    byte col = (byte)(cell & 0xFF);
                                    colors[count++] = col;
                                    if (exposed != 0)
                                        exposedColors[exposedCount++] = col;
                                }
                            }
                        }

                        if (count == 0)
                            continue;

                        // Pick the most frequent palette color among exposed surface sub-voxels (fallback to all occupied).
                        ReadOnlySpan<byte> paletteSample = exposedCount > 0
                            ? exposedColors.Slice(0, exposedCount)
                            : colors.Slice(0, count);
                        byte bestCol = paletteSample[0];
                        int bestFreq = 1;
                        for (int i = 0; i < paletteSample.Length; i++)
                        {
                            byte c = paletteSample[i];
                            int freq = 1;
                            for (int j = i + 1; j < paletteSample.Length; j++)
                            {
                                if (paletteSample[j] == c)
                                    freq++;
                            }
                            if (freq > bestFreq)
                            {
                                bestFreq = freq;
                                bestCol = c;
                            }
                        }

                        lodGrid[dstColBase + z] = (ushort)(OccupiedBit | (cullOr << 8) | bestCol);
                    }
                }
            }

            return BuildFromGrid(
                lodGrid, hx, hy, hz,
                lMinX, lMaxX, lMinY, lMaxY, lMinZ, lMaxZ,
                voxelScale: voxelScale,
                pivotX, pivotY, pivotZ,
                scratch);
    }

    /// <summary>
    /// Marks every empty cell reachable from outside the tight occupied bounding box with ExteriorBit
    /// via a 6-neighbor BFS so completely sealed hollow interior cavities inside KVX shells never emit
    /// invisible internal wall triangles.
    /// </summary>
    private static void MarkExteriorAir(
        ushort[] grid,
        int sx, int sy, int sz,
        int minX, int maxX,
        int minY, int maxY,
        int minZ, int maxZ,
        BuildScratch scratch)
    {
        int spanX = maxX - minX + 1;
        int spanY = maxY - minY + 1;
        int spanZ = maxZ - minZ + 1;
        int strideX = sy * sz;

        if (spanX <= 2 || spanY <= 2 || spanZ <= 2)
        {
            for (int x = minX; x <= maxX; x++)
            {
                int xBase = x * strideX;
                for (int y = minY; y <= maxY; y++)
                {
                    int colBase = xBase + y * sz;
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        int idx = colBase + z;
                        if (grid[idx] == 0)
                            grid[idx] = ExteriorBit;
                    }
                }
            }
            return;
        }

        int[] queue = scratch.RentFloodQueue(spanX * spanY * spanZ);
        int head = 0, tail = 0;

        for (int x = minX; x <= maxX; x++)
        {
            bool bx = x == minX || x == maxX;
            int xBase = x * strideX;
            for (int y = minY; y <= maxY; y++)
            {
                bool bxy = bx || y == minY || y == maxY;
                int colBase = xBase + y * sz;
                if (bxy)
                {
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        int idx = colBase + z;
                        if (grid[idx] == 0)
                        {
                            grid[idx] = ExteriorBit;
                            queue[tail++] = (x << 16) | (y << 8) | z;
                        }
                    }
                }
                else
                {
                    int idx0 = colBase + minZ;
                    if (grid[idx0] == 0)
                    {
                        grid[idx0] = ExteriorBit;
                        queue[tail++] = (x << 16) | (y << 8) | minZ;
                    }
                    int idx1 = colBase + maxZ;
                    if (grid[idx1] == 0)
                    {
                        grid[idx1] = ExteriorBit;
                        queue[tail++] = (x << 16) | (y << 8) | maxZ;
                    }
                }
            }
        }

        while (head < tail)
        {
            int packed = queue[head++];
            int x = packed >> 16;
            int y = (packed >> 8) & 0xFF;
            int z = packed & 0xFF;
            int idx = x * strideX + y * sz + z;

            if (x > minX)
            {
                int n = idx - strideX;
                if (grid[n] == 0)
                {
                    grid[n] = ExteriorBit;
                    queue[tail++] = ((x - 1) << 16) | (y << 8) | z;
                }
            }
            if (x < maxX)
            {
                int n = idx + strideX;
                if (grid[n] == 0)
                {
                    grid[n] = ExteriorBit;
                    queue[tail++] = ((x + 1) << 16) | (y << 8) | z;
                }
            }
            if (y > minY)
            {
                int n = idx - sz;
                if (grid[n] == 0)
                {
                    grid[n] = ExteriorBit;
                    queue[tail++] = (x << 16) | ((y - 1) << 8) | z;
                }
            }
            if (y < maxY)
            {
                int n = idx + sz;
                if (grid[n] == 0)
                {
                    grid[n] = ExteriorBit;
                    queue[tail++] = (x << 16) | ((y + 1) << 8) | z;
                }
            }
            if (z > minZ)
            {
                int n = idx - 1;
                if (grid[n] == 0)
                {
                    grid[n] = ExteriorBit;
                    queue[tail++] = (x << 16) | (y << 8) | (z - 1);
                }
            }
            if (z < maxZ)
            {
                int n = idx + 1;
                if (grid[n] == 0)
                {
                    grid[n] = ExteriorBit;
                    queue[tail++] = (x << 16) | (y << 8) | (z + 1);
                }
            }
        }
    }

    private static VoxelMeshData BuildFromGrid(
        ushort[] grid,
        int sx, int sy, int sz,
        int minOccX, int maxOccX,
        int minOccY, int maxOccY,
        int minOccZ, int maxOccZ,
        float voxelScale,
        float pivotX, float pivotY, float pivotZ,
        BuildScratch scratch)
    {
        MarkExteriorAir(grid, sx, sy, sz, minOccX, maxOccX, minOccY, maxOccY, minOccZ, maxOccZ, scratch);

        var vertices = scratch.Vertices;
        var indices = scratch.Indices;
        var dedup = scratch.Dedup;
        vertices.Clear();
        indices.Clear();
        dedup.Clear();

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

        uint AddVertex(int x, int y, int z, float u, float v, float shade)
        {
            // Match UZDoom models_voxel.cpp (X = (x - PivotX) * scale, Y = (-y + PivotY) * scale, Z = (-z + PivotZ) * scale)
            // so KVX +Y front faces along actor AngleRadians (with +90 deg default AngleOffset) and left/right are non-mirrored.
            float lx = (x - pivotX) * voxelScale;
            float ly = (-y + pivotY) * voxelScale;
            float lz = (-z + pivotZ) * voxelScale;

            if (lx < minX) minX = lx;
            if (ly < minY) minY = ly;
            if (lz < minZ) minZ = lz;
            if (lx > maxX) maxX = lx;
            if (ly > maxY) maxY = ly;
            if (lz > maxZ) maxZ = lz;

            var vert = new VoxelMeshVertex(new Vec3F(lx, ly, lz), new Vec2F(u, v), shade);
            if (!dedup.TryGetValue(vert, out uint idx))
            {
                idx = (uint)vertices.Count;
                vertices.Add(vert);
                dedup[vert] = idx;
            }
            return idx;
        }

        // Emits a CCW outward-facing quad (p1, p2, p4, p3) matching UZDoom FVoxelModel::AddFace.
        void AddFace(
            int x1, int y1, int z1,
            int x2, int y2, int z2,
            int x3, int y3, int z3,
            int x4, int y4, int z4,
            byte col, float shade)
        {
            float u = ((col & 15) + 0.5f) / 16.0f;
            float v = ((col >> 4) + 0.5f) / 16.0f;

            uint i0 = AddVertex(x1, y1, z1, u, v, shade);
            uint i1 = AddVertex(x2, y2, z2, u, v, shade);
            uint i2 = AddVertex(x4, y4, z4, u, v, shade);
            uint i3 = AddVertex(x3, y3, z3, u, v, shade);

            // Winding swapped from (0,1,3)/(1,2,3) to (0,3,1)/(1,3,2) because Y = -y + PivotY flips handedness,
            // preserving exact outward CCW normals on all 6 faces.
            indices.Add(i0);
            indices.Add(i3);
            indices.Add(i1);
            indices.Add(i1);
            indices.Add(i3);
            indices.Add(i2);
        }

        int spanX = maxOccX - minOccX + 1;
        int spanY = maxOccY - minOccY + 1;
        int spanZ = maxOccZ - minOccZ + 1;
        int maxMaskSize = Math.Max(spanX * spanY, Math.Max(spanY * spanZ, spanX * spanZ));
        ushort[] mask = scratch.RentMask(maxMaskSize);

        {
            int strideX = sy * sz;

            // 1. Top (+Z_h outward, z = slice) and Bottom (-Z_h outward, z = slice + 1)
            for (int z = minOccZ; z <= maxOccZ; z++)
            {
                // Top face (CullTop, neighbor z - 1)
                bool anyTop = false;
                for (int ix = 0; ix < spanX; ix++)
                {
                    int x = minOccX + ix;
                    int xBase = x * strideX;
                    int rowBase = ix * spanY;
                    for (int iy = 0; iy < spanY; iy++)
                    {
                        int y = minOccY + iy;
                        int cellIdx = xBase + y * sz + z;
                        ushort cell = grid[cellIdx];
                        if ((cell & OccupiedBit) != 0 &&
                            ((cell >> 8) & KvxParser.CullTop) != 0 &&
                            (z == minOccZ || (grid[cellIdx - 1] & ExteriorBit) != 0))
                        {
                            mask[rowBase + iy] = (ushort)((cell & 0xFF) + 1);
                            anyTop = true;
                        }
                        else
                        {
                            mask[rowBase + iy] = 0;
                        }
                    }
                }
                if (anyTop)
                {
                    GreedyEmit(mask, spanX, spanY, (u0, v0, u1, v1, col) =>
                    {
                        int gx0 = minOccX + u0, gx1 = minOccX + u1;
                        int gy0 = minOccY + v0, gy1 = minOccY + v1;
                        AddFace(gx0, gy0, z, gx1, gy0, z, gx0, gy1, z, gx1, gy1, z, col, ShadeTop);
                    });
                }

                // Bottom face (CullBottom, neighbor z + 1)
                bool anyBottom = false;
                for (int ix = 0; ix < spanX; ix++)
                {
                    int x = minOccX + ix;
                    int xBase = x * strideX;
                    int rowBase = ix * spanY;
                    for (int iy = 0; iy < spanY; iy++)
                    {
                        int y = minOccY + iy;
                        int cellIdx = xBase + y * sz + z;
                        ushort cell = grid[cellIdx];
                        if ((cell & OccupiedBit) != 0 &&
                            ((cell >> 8) & KvxParser.CullBottom) != 0 &&
                            (z == maxOccZ || (grid[cellIdx + 1] & ExteriorBit) != 0))
                        {
                            mask[rowBase + iy] = (ushort)((cell & 0xFF) + 1);
                            anyBottom = true;
                        }
                        else
                        {
                            mask[rowBase + iy] = 0;
                        }
                    }
                }
                if (anyBottom)
                {
                    int zb = z + 1;
                    GreedyEmit(mask, spanX, spanY, (u0, v0, u1, v1, col) =>
                    {
                        int gx0 = minOccX + u0, gx1 = minOccX + u1;
                        int gy0 = minOccY + v0, gy1 = minOccY + v1;
                        AddFace(gx1, gy0, zb, gx0, gy0, zb, gx1, gy1, zb, gx0, gy1, zb, col, ShadeBottom);
                    });
                }
            }

            // 2. Left (-X outward, x = slice) and Right (+X outward, x = slice + 1)
            for (int x = minOccX; x <= maxOccX; x++)
            {
                int xBase = x * strideX;

                // -X face (CullLeft, neighbor x - 1)
                bool anyLeft = false;
                for (int iy = 0; iy < spanY; iy++)
                {
                    int y = minOccY + iy;
                    int colBase = xBase + y * sz;
                    int rowBase = iy * spanZ;
                    for (int iz = 0; iz < spanZ; iz++)
                    {
                        int z = minOccZ + iz;
                        int cellIdx = colBase + z;
                        ushort cell = grid[cellIdx];
                        if ((cell & OccupiedBit) != 0 &&
                            ((cell >> 8) & KvxParser.CullLeft) != 0 &&
                            (x == minOccX || (grid[cellIdx - strideX] & ExteriorBit) != 0))
                        {
                            mask[rowBase + iz] = (ushort)((cell & 0xFF) + 1);
                            anyLeft = true;
                        }
                        else
                        {
                            mask[rowBase + iz] = 0;
                        }
                    }
                }
                if (anyLeft)
                {
                    GreedyEmit(mask, spanY, spanZ, (u0, v0, u1, v1, col) =>
                    {
                        int gy0 = minOccY + u0, gy1 = minOccY + u1;
                        int gz0 = minOccZ + v0, gz1 = minOccZ + v1;
                        AddFace(x, gy0, gz0, x, gy1, gz0, x, gy0, gz1, x, gy1, gz1, col, ShadeX);
                    });
                }

                // +X face (CullRight, neighbor x + 1)
                bool anyRight = false;
                for (int iy = 0; iy < spanY; iy++)
                {
                    int y = minOccY + iy;
                    int colBase = xBase + y * sz;
                    int rowBase = iy * spanZ;
                    for (int iz = 0; iz < spanZ; iz++)
                    {
                        int z = minOccZ + iz;
                        int cellIdx = colBase + z;
                        ushort cell = grid[cellIdx];
                        if ((cell & OccupiedBit) != 0 &&
                            ((cell >> 8) & KvxParser.CullRight) != 0 &&
                            (x == maxOccX || (grid[cellIdx + strideX] & ExteriorBit) != 0))
                        {
                            mask[rowBase + iz] = (ushort)((cell & 0xFF) + 1);
                            anyRight = true;
                        }
                        else
                        {
                            mask[rowBase + iz] = 0;
                        }
                    }
                }
                if (anyRight)
                {
                    int xr = x + 1;
                    GreedyEmit(mask, spanY, spanZ, (u0, v0, u1, v1, col) =>
                    {
                        int gy0 = minOccY + u0, gy1 = minOccY + u1;
                        int gz0 = minOccZ + v0, gz1 = minOccZ + v1;
                        AddFace(xr, gy1, gz0, xr, gy0, gz0, xr, gy1, gz1, xr, gy0, gz1, col, ShadeX);
                    });
                }
            }

            // 3. Front (-Y outward, y = slice) and Back (+Y outward, y = slice + 1)
            for (int y = minOccY; y <= maxOccY; y++)
            {
                int yOff = y * sz;

                // -Y face (CullFront, neighbor y - 1)
                bool anyFront = false;
                for (int ix = 0; ix < spanX; ix++)
                {
                    int x = minOccX + ix;
                    int colBase = x * strideX + yOff;
                    int rowBase = ix * spanZ;
                    for (int iz = 0; iz < spanZ; iz++)
                    {
                        int z = minOccZ + iz;
                        int cellIdx = colBase + z;
                        ushort cell = grid[cellIdx];
                        if ((cell & OccupiedBit) != 0 &&
                            ((cell >> 8) & KvxParser.CullFront) != 0 &&
                            (y == minOccY || (grid[cellIdx - sz] & ExteriorBit) != 0))
                        {
                            mask[rowBase + iz] = (ushort)((cell & 0xFF) + 1);
                            anyFront = true;
                        }
                        else
                        {
                            mask[rowBase + iz] = 0;
                        }
                    }
                }
                if (anyFront)
                {
                    GreedyEmit(mask, spanX, spanZ, (u0, v0, u1, v1, col) =>
                    {
                        int gx0 = minOccX + u0, gx1 = minOccX + u1;
                        int gz0 = minOccZ + v0, gz1 = minOccZ + v1;
                        AddFace(gx1, y, gz0, gx0, y, gz0, gx1, y, gz1, gx0, y, gz1, col, ShadeY);
                    });
                }

                // +Y face (CullBack, neighbor y + 1)
                bool anyBack = false;
                for (int ix = 0; ix < spanX; ix++)
                {
                    int x = minOccX + ix;
                    int colBase = x * strideX + yOff;
                    int rowBase = ix * spanZ;
                    for (int iz = 0; iz < spanZ; iz++)
                    {
                        int z = minOccZ + iz;
                        int cellIdx = colBase + z;
                        ushort cell = grid[cellIdx];
                        if ((cell & OccupiedBit) != 0 &&
                            ((cell >> 8) & KvxParser.CullBack) != 0 &&
                            (y == maxOccY || (grid[cellIdx + sz] & ExteriorBit) != 0))
                        {
                            mask[rowBase + iz] = (ushort)((cell & 0xFF) + 1);
                            anyBack = true;
                        }
                        else
                        {
                            mask[rowBase + iz] = 0;
                        }
                    }
                }
                if (anyBack)
                {
                    int yb = y + 1;
                    GreedyEmit(mask, spanX, spanZ, (u0, v0, u1, v1, col) =>
                    {
                        int gx0 = minOccX + u0, gx1 = minOccX + u1;
                        int gz0 = minOccZ + v0, gz1 = minOccZ + v1;
                        AddFace(gx0, yb, gz0, gx1, yb, gz0, gx0, yb, gz1, gx1, yb, gz1, col, ShadeY);
                    });
                }
            }
        }

        if (vertices.Count == 0)
            return new VoxelMeshData([], [], Vec3F.Zero, Vec3F.Zero);

        return new VoxelMeshData(
            vertices.ToArray(),
            indices.ToArray(),
            new Vec3F(minX, minY, minZ),
            new Vec3F(maxX, maxY, maxZ));
    }

    private static void GreedyEmit(ushort[] mask, int uDim, int vDim, Action<int, int, int, int, byte> emitQuad)
    {
        for (int u = 0; u < uDim; u++)
        {
            int rowBase = u * vDim;
            for (int v = 0; v < vDim; )
            {
                ushort val = mask[rowBase + v];
                if (val == 0)
                {
                    v++;
                    continue;
                }

                // Extend maximal run along V (contiguous in memory)
                int vSpan = 1;
                while (v + vSpan < vDim && mask[rowBase + v + vSpan] == val)
                    vSpan++;

                // Extend maximal height along U where every cell in [v .. v + vSpan) matches val
                int uSpan = 1;
                while (u + uSpan < uDim)
                {
                    int nextRow = (u + uSpan) * vDim;
                    bool fullMatch = true;
                    for (int k = 0; k < vSpan; k++)
                    {
                        if (mask[nextRow + v + k] != val)
                        {
                            fullMatch = false;
                            break;
                        }
                    }
                    if (!fullMatch)
                        break;
                    uSpan++;
                }

                // Clear consumed cells
                for (int du = 0; du < uSpan; du++)
                {
                    int clearRow = (u + du) * vDim + v;
                    for (int dv = 0; dv < vSpan; dv++)
                        mask[clearRow + dv] = 0;
                }

                emitQuad(u, v, u + uSpan, v + vSpan, (byte)(val - 1));
                v += vSpan;
            }
        }
    }

    /// <summary>
    /// Builds the 16x16 palette lookup Image (matching UZDoom FVoxelTexture) that works seamlessly in both
    /// TrueColor mode (using exact KVX 24-bit RGB or PLAYPAL colors) and PaletteColorMode (using Doom PLAYPAL indices).
    /// </summary>
    public static Image BuildPaletteImage(KvxVoxelData kvx, Palette doomPalette, PaletteColorLookup colorLookup)
    {
        var pixels = new uint[256];
        var indices = new ushort[256];
        var defaultLayer = doomPalette.DefaultLayer;

        if (kvx.HasCustomPalette && kvx.Palette != null)
        {
            byte[] pal = kvx.Palette;
            for (int col = 0; col < 256; col++)
            {
                byte r = pal[col * 3 + 0];
                byte g = pal[col * 3 + 1];
                byte b = pal[col * 3 + 2];
                pixels[col] = Color.FromBytes(255, r, g, b);
                indices[col] = colorLookup.GetIndex(r, g, b);
            }
        }
        else
        {
            for (int col = 0; col < 256; col++)
            {
                Color c = defaultLayer[col];
                pixels[col] = Color.FromBytes(255, c.R, c.G, c.B);
                indices[col] = (ushort)col;
            }
        }

        return new Image(pixels, new Dimension(16, 16), ImageType.PaletteWithArgb, Vec2I.Zero, ResourceNamespace.Voxels, indices);
    }
}
