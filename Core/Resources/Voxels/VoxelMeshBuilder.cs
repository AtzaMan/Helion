using System;
using System.Collections.Generic;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;

namespace Helion.Resources.Voxels;

/// <summary>
/// Converts decoded KVX voxel slabs into a deduplicated indexed triangle mesh with merged vertical runs
/// and builds the 16x16 palette lookup texture (ported from UZDoom models_voxel.cpp: FVoxelModel & FVoxelTexture).
/// </summary>
public static class VoxelMeshBuilder
{
    // Subtle directional face shading matching Doom fake-contrast aesthetic while keeping flat sector light readable.
    public const float ShadeTop = 1.00f;
    public const float ShadeBottom = 0.80f;
    public const float ShadeX = 0.92f;
    public const float ShadeY = 0.87f;

    public static VoxelMeshData Build(KvxVoxelData kvx, int mipLevel = 0)
    {
        var mip = (uint)mipLevel < (uint)kvx.Mips.Length && kvx.Mips[mipLevel] != null
            ? kvx.Mips[mipLevel]!
            : kvx.PrimaryMip;

        var vertices = new List<VoxelMeshVertex>(1024);
        var indices = new List<uint>(2048);
        var dedup = new Dictionary<VoxelMeshVertex, uint>(1024);

        float pivotX = (float)mip.PivotX;
        float pivotY = (float)mip.PivotY;
        float pivotZ = (float)mip.PivotZ;

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

        uint AddVertex(float x, float y, float z, float u, float v, float shade)
        {
            // Match UZDoom models_voxel.cpp (X = x - PivotX, Y = -y + PivotY, Z = -z + PivotZ)
            // so KVX +Y front faces along actor AngleRadians (with +90 deg default AngleOffset) and left/right are non-mirrored.
            float lx = x - pivotX;
            float ly = -y + pivotY;
            float lz = -z + pivotZ;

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

        // Emits a CCW outward-facing quad (p1, p2, p4, p3) matching UZDoom FVoxelModel::AddFace
        // in Helion's right-handed Z-up coordinate system (X_h = x - PivotX, Y_h = y - PivotY, Z_h = -z + PivotZ).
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

        for (int x = 0; x < mip.SizeX; x++)
        {
            for (int y = 0; y < mip.SizeY; y++)
            {
                var slabs = mip.GetColumnSlabs(x, y);
                int pos = 0;
                while (pos + 3 <= slabs.Length)
                {
                    int ztop = slabs[pos];
                    int zleng = slabs[pos + 1];
                    byte cull = slabs[pos + 2];
                    int colStart = pos + 3;

                    if (zleng == 0 || colStart + zleng > slabs.Length)
                        break;

                    // Top face (+Z_h outward, z = ztop)
                    if ((cull & KvxParser.CullTop) != 0)
                    {
                        AddFace(
                            x, y, ztop,
                            x + 1, y, ztop,
                            x, y + 1, ztop,
                            x + 1, y + 1, ztop,
                            slabs[colStart], ShadeTop);
                    }

                    // Side faces: merge vertically contiguous runs of identical color
                    int offset = 0;
                    while (offset < zleng)
                    {
                        byte col = slabs[colStart + offset];
                        int run = 1;
                        while (offset + run < zleng && slabs[colStart + offset + run] == col)
                            run++;

                        int z = ztop + offset;
                        int zEnd = z + run;

                        // -X face
                        if ((cull & KvxParser.CullLeft) != 0)
                        {
                            AddFace(
                                x, y, z,
                                x, y + 1, z,
                                x, y, zEnd,
                                x, y + 1, zEnd,
                                col, ShadeX);
                        }

                        // +X face
                        if ((cull & KvxParser.CullRight) != 0)
                        {
                            AddFace(
                                x + 1, y + 1, z,
                                x + 1, y, z,
                                x + 1, y + 1, zEnd,
                                x + 1, y, zEnd,
                                col, ShadeX);
                        }

                        // -Y face
                        if ((cull & KvxParser.CullFront) != 0)
                        {
                            AddFace(
                                x + 1, y, z,
                                x, y, z,
                                x + 1, y, zEnd,
                                x, y, zEnd,
                                col, ShadeY);
                        }

                        // +Y face
                        if ((cull & KvxParser.CullBack) != 0)
                        {
                            AddFace(
                                x, y + 1, z,
                                x + 1, y + 1, z,
                                x, y + 1, zEnd,
                                x + 1, y + 1, zEnd,
                                col, ShadeY);
                        }

                        offset += run;
                    }

                    // Bottom face (-Z_h outward, z = ztop + zleng)
                    if ((cull & KvxParser.CullBottom) != 0)
                    {
                        int zBottom = ztop + zleng;
                        AddFace(
                            x + 1, y, zBottom,
                            x, y, zBottom,
                            x + 1, y + 1, zBottom,
                            x, y + 1, zBottom,
                            slabs[colStart + zleng - 1], ShadeBottom);
                    }

                    pos = colStart + zleng;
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
