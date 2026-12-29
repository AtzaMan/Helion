using System;
using System.Collections.Generic;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.Voxels;
using Helion.Util.Profiling.Timers;
using Helion.World.Entities.Definition;
using Xunit;

namespace Helion.Tests.Unit.Voxels;

public class VoxelMesherTests
{
    private static Palette CreateTestDoomPalette()
    {
        var raw = new byte[Palette.BytesPerLayer];
        for (int i = 0; i < 256; i++)
        {
            raw[i * 3 + 0] = (byte)i;
            raw[i * 3 + 1] = (byte)(255 - i);
            raw[i * 3 + 2] = (byte)((i * 7) & 255);
        }
        return Palette.From(raw)!;
    }

    [Fact(DisplayName = "Single 1x1x1 voxel emits 12 outward CCW triangles with exact texel-center UVs")]
    public void SingleVoxelEmitsOutwardCcwCubeWithExactUVs()
    {
        var grid = new byte[1, 1, 1];
        const byte colorIdx = 0x5B; // col & 15 == 11, col >> 4 == 5
        grid[0, 0, 0] = colorIdx;

        byte[] bytes = KvxAndVoxelDefTests.BuildSyntheticKvx(grid, pivotX: 0.5, pivotY: 0.5, pivotZ: 0.5);
        var kvx = KvxParser.Parse(bytes, "cube.kvx")!;
        var mesh = VoxelMeshBuilder.Build(kvx);

        // 6 faces * 2 triangles * 3 indices = 36 indices
        mesh.Indices.Should().HaveCount(36);
        mesh.BoundsMin.X.Should().BeApproximately(-0.5f, 1e-5f);
        mesh.BoundsMin.Y.Should().BeApproximately(-0.5f, 1e-5f);
        mesh.BoundsMin.Z.Should().BeApproximately(-0.5f, 1e-5f);
        mesh.BoundsMax.X.Should().BeApproximately(0.5f, 1e-5f);
        mesh.BoundsMax.Y.Should().BeApproximately(0.5f, 1e-5f);
        mesh.BoundsMax.Z.Should().BeApproximately(0.5f, 1e-5f);

        float expectedU = ((colorIdx & 15) + 0.5f) / 16f;
        float expectedV = ((colorIdx >> 4) + 0.5f) / 16f;
        foreach (var v in mesh.Vertices)
        {
            v.UV.X.Should().BeApproximately(expectedU, 1e-6f);
            v.UV.Y.Should().BeApproximately(expectedV, 1e-6f);
        }

        // Verify EVERY triangle has outward CCW winding relative to the cube center (0, 0, 0)
        var normalDirections = new HashSet<(int, int, int)>();
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            var p0 = mesh.Vertices[mesh.Indices[i]].Pos;
            var p1 = mesh.Vertices[mesh.Indices[i + 1]].Pos;
            var p2 = mesh.Vertices[mesh.Indices[i + 2]].Pos;

            var e1 = p1 - p0;
            var e2 = p2 - p0;
            var normal = new Vec3F(
                e1.Y * e2.Z - e1.Z * e2.Y,
                e1.Z * e2.X - e1.X * e2.Z,
                e1.X * e2.Y - e1.Y * e2.X);

            var centroid = (p0 + p1 + p2) * (1f / 3f);
            float dot = normal.X * centroid.X + normal.Y * centroid.Y + normal.Z * centroid.Z;
            dot.Should().BeGreaterThan(0f, $"triangle {i / 3} must face outward (CCW)");

            normalDirections.Add((Math.Sign(normal.X), Math.Sign(normal.Y), Math.Sign(normal.Z)));
        }

        // All 6 axis directions (-X, +X, -Y, +Y, -Z, +Z) must be present
        normalDirections.Should().HaveCount(6);
    }

    [Fact(DisplayName = "Vertical slab run merging collapses identical-color column into 1 quad per side and splits color transitions")]
    public void SlabVerticalRunMergingAndColorSplits()
    {
        // 1x1x5 uniform column -> still only 6 quads (36 indices), NOT 22 quads!
        var uniform = new byte[1, 1, 5];
        for (int z = 0; z < 5; z++)
            uniform[0, 0, z] = 77;
        var uniformKvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(uniform, 0.5, 0.5, 5.0), "pillar.kvx")!;
        var uniformMesh = VoxelMeshBuilder.Build(uniformKvx);
        uniformMesh.Indices.Should().HaveCount(36);
        uniformMesh.BoundsMin.Z.Should().BeApproximately(0f, 1e-5f);
        uniformMesh.BoundsMax.Z.Should().BeApproximately(5f, 1e-5f);

        // 1x1x4 two-color column (2 of color 10 + 2 of color 20) -> top + bottom + 4 sides * 2 runs = 10 quads = 60 indices
        var twoColor = new byte[1, 1, 4];
        twoColor[0, 0, 0] = 10;
        twoColor[0, 0, 1] = 10;
        twoColor[0, 0, 2] = 20;
        twoColor[0, 0, 3] = 20;
        var twoKvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(twoColor, 0.5, 0.5, 4.0), "twocolor.kvx")!;
        var twoMesh = VoxelMeshBuilder.Build(twoKvx);
        twoMesh.Indices.Should().HaveCount(60);
    }

    [Fact(DisplayName = "Solid uniform 2x2x2 cube culls interior faces and greedy-merges each outer face into 1 quad")]
    public void InteriorFaceCullingAndVertexDedup()
    {
        var cube = new byte[2, 2, 2];
        for (int x = 0; x < 2; x++)
            for (int y = 0; y < 2; y++)
                for (int z = 0; z < 2; z++)
                    cube[x, y, z] = 33;

        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(cube, 1.0, 1.0, 2.0), "cube2.kvx")!;
        var mesh = VoxelMeshBuilder.Build(kvx);

        // 2D greedy meshing collapses each 2x2 uniform outer face into a single quad:
        // 6 faces * 2 triangles * 3 indices = 36 indices (zero interior faces!)
        mesh.Indices.Should().HaveCount(36);
        mesh.Vertices.Length.Should().BeLessThanOrEqualTo(24);
        mesh.BoundsMin.X.Should().BeApproximately(-1.0f, 1e-5f);
        mesh.BoundsMax.X.Should().BeApproximately(1.0f, 1e-5f);
        mesh.BoundsMin.Y.Should().BeApproximately(-1.0f, 1e-5f);
        mesh.BoundsMax.Y.Should().BeApproximately(1.0f, 1e-5f);
        mesh.BoundsMin.Z.Should().BeApproximately(0.0f, 1e-5f);
        mesh.BoundsMax.Z.Should().BeApproximately(2.0f, 1e-5f);

        // Verify every merged triangle has exact outward CCW winding relative to cube center (0, 0, 1)
        var center = new Vec3F(0f, 0f, 1f);
        var normals = new HashSet<(int, int, int)>();
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            var p0 = mesh.Vertices[mesh.Indices[i]].Pos;
            var p1 = mesh.Vertices[mesh.Indices[i + 1]].Pos;
            var p2 = mesh.Vertices[mesh.Indices[i + 2]].Pos;
            var e1 = p1 - p0;
            var e2 = p2 - p0;
            var n = new Vec3F(
                e1.Y * e2.Z - e1.Z * e2.Y,
                e1.Z * e2.X - e1.X * e2.Z,
                e1.X * e2.Y - e1.Y * e2.X);
            var centroid = (p0 + p1 + p2) * (1f / 3f) - center;
            (n.X * centroid.X + n.Y * centroid.Y + n.Z * centroid.Z).Should().BeGreaterThan(0f);
            normals.Add((Math.Sign(n.X), Math.Sign(n.Y), Math.Sign(n.Z)));
        }
        normals.Should().HaveCount(6);
    }

    [Fact(DisplayName = "3D neighbor culling eliminates over-broad KVX slab cull faces and greedy meshing respects color boundaries")]
    public void True3DNeighborCullingAndColorGreedyBoundaries()
    {
        // Two adjacent columns:
        // (0,0) has voxels at z=0..3 (color 10)
        // (1,0) has voxels at z=1..2 (color 10)
        // KVX slab header on (0,0) must set CullRight=1 because z=0 and z=3 are exposed on +X,
        // so naive slab-level culling would falsely emit +X faces at z=1..2 behind column (1,0).
        // True 3D neighbor culling must emit ONLY z=0 and z=3 on +X of (0,0), zero hidden faces at z=1..2.
        var grid = new byte[2, 1, 4];
        grid[0, 0, 0] = 10;
        grid[0, 0, 1] = 10;
        grid[0, 0, 2] = 10;
        grid[0, 0, 3] = 10;
        grid[1, 0, 1] = 10;
        grid[1, 0, 2] = 10;

        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(grid, 1.0, 0.5, 4.0), "step.kvx")!;
        var mesh = VoxelMeshBuilder.Build(kvx);

        // Verify no triangle lies on the occluded interface plane x = 1 (lx = 0) with z in [1, 2] (lz in [2, 3])
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            var p0 = mesh.Vertices[mesh.Indices[i]].Pos;
            var p1 = mesh.Vertices[mesh.Indices[i + 1]].Pos;
            var p2 = mesh.Vertices[mesh.Indices[i + 2]].Pos;
            bool onSharedPlane = MathF.Abs(p0.X) < 1e-4f && MathF.Abs(p1.X) < 1e-4f && MathF.Abs(p2.X) < 1e-4f;
            if (onSharedPlane)
            {
                float cz = (p0.Z + p1.Z + p2.Z) / 3f;
                // z=1..2 maps to lz = (-z + 4) in [2, 3]
                (cz > 2.01f && cz < 2.99f).Should().BeFalse("hidden face between occupied neighbors must be culled");
            }
        }

        // 2x2x1 checkerboard of 2 alternating colors on top/bottom cannot merge diagonally:
        // Top=4 quads, Bottom=4 quads, 4 sides * 2 quads = 8 quads => 16 quads = 96 indices
        var checker = new byte[2, 2, 1];
        checker[0, 0, 0] = 10;
        checker[1, 0, 0] = 20;
        checker[0, 1, 0] = 20;
        checker[1, 1, 0] = 10;
        var checkerKvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(checker, 1.0, 1.0, 1.0), "check.kvx")!;
        var checkerMesh = VoxelMeshBuilder.Build(checkerKvx);
        checkerMesh.Indices.Should().HaveCount(96);
    }

    [Fact(DisplayName = "BuildWithLod synthesizes strictly smaller aligned LOD1 mesh for complex models without embedded mip1")]
    public void BuildWithLodSynthesizesDownsampledLod1()
    {
        // Build a 24x24x24 checkerboard outer shell so LOD0 exceeds the LOD threshold (>= 3,600 indices)
        const int n = 24;
        var grid = new byte[n, n, n];
        for (int x = 0; x < n; x++)
        {
            for (int y = 0; y < n; y++)
            {
                for (int z = 0; z < n; z++)
                {
                    bool onShell = x == 0 || x == n - 1 || y == 0 || y == n - 1 || z == 0 || z == n - 1;
                    if (onShell)
                        grid[x, y, z] = (byte)(((x + y + z) & 1) == 0 ? 40 : 80);
                }
            }
        }

        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(grid, n * 0.5, n * 0.5, n), "complex.kvx")!;
        var lod0 = VoxelMeshBuilder.BuildWithLod(kvx, out var lod1);

        lod0.Indices.Length.Should().BeGreaterThanOrEqualTo(3600);
        lod1.Should().NotBeNull("complex models without mip1 must receive a synthesized 2x2x2 LOD1 mesh");
        lod1!.Indices.Length.Should().BeLessThan(lod0.Indices.Length / 2);
        lod1.BoundsMin.X.Should().BeApproximately(lod0.BoundsMin.X, 1e-4f);
        lod1.BoundsMax.X.Should().BeApproximately(lod0.BoundsMax.X, 1e-4f);
        lod1.BoundsMin.Z.Should().BeApproximately(lod0.BoundsMin.Z, 1e-4f);
        lod1.BoundsMax.Z.Should().BeApproximately(lod0.BoundsMax.Z, 1e-4f);
    }

    [Fact(DisplayName = "BuildWithLod preserves all 6 outward face directions on odd-offset stepped shells without Swiss-cheese holes")]
    public void BuildWithLodPreservesOutwardFacesOnOddOffsetSteppedSurfaces()
    {
        // Place a 22x22x22 checkerboard hollow shell strictly on odd coordinates [1..22] inside a 24x24x24 volume.
        // Every -X/-Y/-Z outer wall sits at x=1/y=1/z=1 (sub-cell x0+1/y0+1/z0+1) and every +X/+Y/+Z outer wall
        // sits at x=22/y=22/z=22 (sub-cell x0/y0/z0), maximizing the odd-offset macro-cell case that previously dropped ~50% of faces.
        const int size = 24;
        var grid = new byte[size, size, size];
        for (int x = 1; x <= 22; x++)
        {
            for (int y = 1; y <= 22; y++)
            {
                for (int z = 1; z <= 22; z++)
                {
                    grid[x, y, z] = (byte)(((x + y + z) & 1) == 0 ? 35 : 75);
                }
            }
        }

        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(grid, 12.0, 12.0, 24.0), "odd_shell.kvx")!;
        var lod0 = VoxelMeshBuilder.BuildWithLod(kvx, out var lod1);

        lod1.Should().NotBeNull();
        lod1!.Indices.Length.Should().BeLessThan(lod0.Indices.Length);

        // Sum oriented face area in all 6 cardinal directions on LOD1; every face of the 12x12x12 macro-box (24x24 units per side = 576 sq units)
        // must be completely covered (576 sq units per direction) with zero missing holes.
        float areaNegX = 0, areaPosX = 0, areaNegY = 0, areaPosY = 0, areaNegZ = 0, areaPosZ = 0;
        for (int i = 0; i < lod1.Indices.Length; i += 3)
        {
            var a = lod1.Vertices[lod1.Indices[i]].Pos;
            var b = lod1.Vertices[lod1.Indices[i + 1]].Pos;
            var c = lod1.Vertices[lod1.Indices[i + 2]].Pos;
            var ab = b - a;
            var ac = c - a;
            var cross = new Vec3F(
                ab.Y * ac.Z - ab.Z * ac.Y,
                ab.Z * ac.X - ab.X * ac.Z,
                ab.X * ac.Y - ab.Y * ac.X);
            float triArea = 0.5f * MathF.Sqrt(cross.X * cross.X + cross.Y * cross.Y + cross.Z * cross.Z);
            if (cross.X < -1e-4f) areaNegX += triArea;
            else if (cross.X > 1e-4f) areaPosX += triArea;
            else if (cross.Y < -1e-4f) areaNegY += triArea;
            else if (cross.Y > 1e-4f) areaPosY += triArea;
            else if (cross.Z < -1e-4f) areaNegZ += triArea;
            else if (cross.Z > 1e-4f) areaPosZ += triArea;
        }

        const float expectedSideArea = 24f * 24f;
        areaNegX.Should().BeApproximately(expectedSideArea, 1e-2f, "-X outer wall at x=1 must not drop faces");
        areaPosX.Should().BeApproximately(expectedSideArea, 1e-2f, "+X outer wall at x=22 must not drop faces");
        areaNegY.Should().BeApproximately(expectedSideArea, 1e-2f, "-Y outer wall at y=1 must not drop faces");
        areaPosY.Should().BeApproximately(expectedSideArea, 1e-2f, "+Y outer wall at y=22 must not drop faces");
        areaNegZ.Should().BeApproximately(expectedSideArea, 1e-2f, "-Z bottom wall at z=22 must not drop faces");
        areaPosZ.Should().BeApproximately(expectedSideArea, 1e-2f, "+Z top wall at z=1 must not drop faces");
    }

    [Fact(DisplayName = "VoxelRenderer.ComputeLodDistances scales with viewport resolution and avoids close midground degradation")]
    public void ComputeLodDistancesScalesWithViewport()
    {
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeLodDistances(1280, out double lod720, out double far720);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeLodDistances(1920, out double lod1080, out double far1080);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeLodDistances(2560, out double lod1440, out double far1440);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeLodDistances(3840, out double lod4k, out double far4k);

        lod720.Should().Be(1400.0);
        far720.Should().Be(3600.0);
        lod1080.Should().BeGreaterThan(lod720);
        lod1440.Should().BeGreaterThan(lod1080);
        lod4k.Should().Be(2800.0);
        far1080.Should().BeGreaterThanOrEqualTo(3600.0);
        far1440.Should().BeGreaterThan(far1080);
        far4k.Should().BeGreaterThan(far1440);
    }

    [Fact(DisplayName = "BuildWithLod builds strictly smaller 4x4x4 LOD2 mesh from embedded mip2 and scales effective LOD distances by zoom, crowd, and poly density")]
    public void BuildWithLod2AndEffectiveLodDistances()
    {
        // Build a complex 32x32x32 checkerboard shell with mip0, mip1 (16x16x16), and mip2 (8x8x8)
        static KvxMipLevel MakeCheckerMip(int size)
        {
            var grid = new byte[size, size, size];
            for (int x = 0; x < size; x++)
                for (int y = 0; y < size; y++)
                    for (int z = 0; z < size; z++)
                    {
                        bool shell = x == 0 || x == size - 1 || y == 0 || y == size - 1 || z == 0 || z == size - 1;
                        if (shell)
                            grid[x, y, z] = (byte)(1 + ((x + y + z) & 3));
                    }
            byte[] raw = KvxAndVoxelDefTests.BuildSyntheticKvx(grid, size * 0.5, size * 0.5, size);
            return KvxParser.Parse(raw, $"mip_{size}")!.PrimaryMip;
        }

        var mips = new KvxMipLevel?[KvxVoxelData.MaxMips];
        mips[0] = MakeCheckerMip(32);
        mips[1] = MakeCheckerMip(16);
        mips[2] = MakeCheckerMip(8);
        var kvx = new KvxVoxelData("checker32_3mips", mips, null);

        var lod0 = VoxelMeshBuilder.BuildWithLod(kvx, out var lod1, out var lod2);
        lod1.Should().NotBeNull("complex 32x32x32 model must build LOD1");
        lod2.Should().NotBeNull("complex 32x32x32 model with mip2 must build LOD2");
        lod1!.Indices.Length.Should().BeLessThan(lod0.Indices.Length);
        lod2!.Indices.Length.Should().BeLessThan(lod1.Indices.Length);

        // Verify ComputeEffectiveLodDistances behavior across sparse, crowded, high-poly, and scoped zoom views
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1920, zoomFactor: 1.0, voxelWorldSize: 1.0, lod0Triangles: 6000, visibleVoxelCount: 100,
            out double sparseLod1, out double sparseLod2, out double sparseFar);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1920, zoomFactor: 1.0, voxelWorldSize: 1.0, lod0Triangles: 6000, visibleVoxelCount: 2500,
            out double crowdLod1, out double crowdLod2, out double crowdFar);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1920, zoomFactor: 1.0, voxelWorldSize: 0.7, lod0Triangles: 32000, visibleVoxelCount: 2500,
            out double hiPolyLod1, out double hiPolyLod2, out _);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1920, zoomFactor: 4.0, voxelWorldSize: 1.0, lod0Triangles: 6000, visibleVoxelCount: 2500,
            out double scopedLod1, out double scopedLod2, out double scopedFar);

        sparseLod2.Should().BeGreaterThan(sparseLod1);
        sparseFar.Should().BeGreaterThan(sparseLod2);
        crowdLod1.Should().BeLessThan(sparseLod1, "dense slaughter-map crowd should tighten unzoomed LOD1 distance");
        crowdLod2.Should().BeLessThan(sparseLod2, "dense slaughter-map crowd should tighten unzoomed LOD2 distance");
        crowdFar.Should().BeLessThan(sparseFar);
        hiPolyLod1.Should().BeLessThan(crowdLod1, "32k-triangle high-res voxel models should step down to LOD1 earlier");
        hiPolyLod2.Should().BeLessThan(crowdLod2);
        scopedLod1.Should().BeGreaterThan(sparseLod1 * 3.5, "4x sniper scope zoom must boost LOD1 distance and ignore crowd degradation");
        scopedLod2.Should().BeGreaterThan(sparseLod2 * 3.5);
        scopedFar.Should().BeGreaterThan(sparseFar * 3.5);
    }

    [Fact(DisplayName = "BuildPaletteImage creates valid 16x16 PaletteWithArgb texture for both custom KVX palette and PLAYPAL override")]
    public void PaletteImageBuildBothModes()
    {
        var doomPal = CreateTestDoomPalette();
        var lookup = new PaletteColorLookup(doomPal);

        var grid = new byte[1, 1, 1];
        grid[0, 0, 0] = 5;

        var customVga = new byte[768];
        customVga[5 * 3 + 0] = 63; // R = 255
        customVga[5 * 3 + 1] = 0;  // G = 0
        customVga[5 * 3 + 2] = 0;  // B = 0

        var kvxCustom = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(grid, 0, 0, 0, customVga), "pal.kvx")!;
        var imgCustom = VoxelMeshBuilder.BuildPaletteImage(kvxCustom, doomPal, lookup);

        imgCustom.Width.Should().Be(16);
        imgCustom.Height.Should().Be(16);
        imgCustom.ImageType.Should().Be(ImageType.PaletteWithArgb);
        imgCustom.Pixels[5].Should().Be(Color.FromBytes(255, 255, 0, 0));

        // OverridePalette -> uses Doom PLAYPAL directly and exact 1:1 index mapping
        var kvxPlaypal = kvxCustom.CloneWithPaletteOverride(overridePalette: true);
        var imgPlaypal = VoxelMeshBuilder.BuildPaletteImage(kvxPlaypal, doomPal, lookup);
        var doomColor5 = doomPal.DefaultLayer[5];
        imgPlaypal.Pixels[5].Should().Be(Color.FromBytes(255, doomColor5.R, doomColor5.G, doomColor5.B));
        imgPlaypal.Indices[5].Should().Be(5);
    }

    [Fact(DisplayName = "VoxelManager prebuilds CachedMesh once per unique KVX geometry and tracks active bindings")]
    public void VoxelManagerPrebuildsAndSharesCachedMeshesAcrossDefinitions()
    {
        var gridA = new byte[1, 1, 2];
        gridA[0, 0, 0] = 12;
        gridA[0, 0, 1] = 12;

        var gridB = new byte[1, 1, 1];
        gridB[0, 0, 0] = 44;

        var customVga = new byte[768];
        customVga[12 * 3 + 0] = 63;

        byte[] bytesA = KvxAndVoxelDefTests.BuildSyntheticKvx(gridA, 0.5, 0.5, 2.0, customVga);
        byte[] bytesB = KvxAndVoxelDefTests.BuildSyntheticKvx(gridB, 0.5, 0.5, 1.0, customVga);

        var voxelDef = new VoxelDefDefinition();
        voxelDef.Parse("""
            CLIPA = "CLIPA" { Scale = 1.25 OverridePalette }
            AMMOA = "CLIPA" { Scale = 1.0 }
            STIMA = "none" {}
            """);

        var manager = new VoxelManager();
        var frameTable = new EntityFrameTable();
        manager.LoadFromMemory(
            new Dictionary<string, byte[]>
            {
                ["voxels/clipa.kvx"] = bytesA,
                ["voxels/stima.kvx"] = bytesB
            },
            voxelDef,
            frameTable);

        manager.HasAnyVoxels.Should().BeTrue();
        manager.Voxels.Should().HaveCount(4); // 2 implicit + 2 explicit

        foreach (var def in manager.Voxels)
            def.Data.CachedMesh.Should().NotBeNull();

        var clipOverride = manager.GetVoxel("CLIP", 0);
        var ammoCustom = manager.GetVoxel("AMMO", 0);
        var stimUnbound = manager.GetVoxel("STIM", 0);

        clipOverride.Should().NotBeNull();
        ammoCustom.Should().NotBeNull();
        stimUnbound.Should().BeNull();

        clipOverride!.Data.HasCustomPalette.Should().BeFalse();
        ammoCustom!.Data.HasCustomPalette.Should().BeTrue();

        // Both definitions share the exact same prebuilt VoxelMeshData reference despite OverridePalette
        ReferenceEquals(clipOverride.Data.CachedMesh, ammoCustom.Data.CachedMesh).Should().BeTrue();
        ReferenceEquals(manager.Voxels[0].Data.CachedMesh, clipOverride.Data.CachedMesh).Should().BeTrue();

        // Only currently bound definitions are marked active
        manager.IsActiveVoxel(clipOverride).Should().BeTrue();
        manager.IsActiveVoxel(ammoCustom).Should().BeTrue();
        manager.IsActiveVoxel(manager.Voxels[0]).Should().BeFalse("implicit CLIPA was overridden by VOXELDEF");
        manager.IsActiveVoxel(manager.Voxels[1]).Should().BeFalse("implicit STIMA was unbound via 'none'");
    }

    [Fact(DisplayName = "DrawCounts includes Voxels in Total and LevelTotal without 32-bit overflow")]
    public void DrawCountsIncludesVoxelsWithoutOverflow()
    {
        var counts = new DrawCounts
        {
            GeometryStatic = 100_000,
            GeometryDynamic = 25_000,
            FloodFillStatic = 4_000,
            FloodFillDynamic = 1_000,
            Skies = 500,
            Sprites = 2_500,
            Voxels = 3_000_000_000L,
            HudElements = 1_200
        };

        counts.LevelTotal().Should().Be(3_000_133_000L);
        counts.Total().Should().Be(3_000_134_200L);
    }

    [Fact(DisplayName = "Sealed hollow KVX shells cull completely enclosed interior cavity faces while open bowls keep visible interior walls")]
    public void SealedHollowShellCullsEnclosedInteriorFacesWhileOpenBowlKeepsInnerWalls()
    {
        // Closed 8x8x8 hollow shell (uniform color 50) -> enclosed 6x6x6 interior air is unreachable from outside.
        // Only the 6 outer box faces (6 quads = 36 indices) may be emitted; zero interior cavity faces!
        const int n = 8;
        var closedShell = new byte[n, n, n];
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; y++)
                for (int z = 0; z < n; z++)
                    if (x == 0 || x == n - 1 || y == 0 || y == n - 1 || z == 0 || z == n - 1)
                        closedShell[x, y, z] = 50;

        var closedKvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(closedShell, 4, 4, 8), "closed_hollow.kvx")!;
        var closedMesh = VoxelMeshBuilder.Build(closedKvx);
        closedMesh.Indices.Should().HaveCount(36, "completely enclosed hollow cavity inside a uniform shell must emit zero interior faces");

        // Open-topped 8x8x8 hollow bowl (z == 0 lid omitted) -> interior cavity connects to exterior air.
        // Interior walls and inner floor MUST remain visible, producing strictly more geometry than a solid closed cube.
        var openBowl = new byte[n, n, n];
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; y++)
                for (int z = 0; z < n; z++)
                    if (x == 0 || x == n - 1 || y == 0 || y == n - 1 || z == n - 1)
                        openBowl[x, y, z] = 50;

        var openKvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(openBowl, 4, 4, 8), "open_bowl.kvx")!;
        var openMesh = VoxelMeshBuilder.Build(openKvx);
        openMesh.Indices.Length.Should().BeGreaterThan(36, "open hollow cavity reachable from exterior air must preserve visible inner faces");
    }

    [Fact(DisplayName = "BuildWithLod builds strictly smaller 8x8x8 LOD3 mesh from embedded mip3 on large high-detail models")]
    public void BuildWithLod3FromEmbeddedMip3OnLargeHighPolyModel()
    {
        static KvxMipLevel MakeCheckerMip(int size)
        {
            var grid = new byte[size, size, size];
            for (int x = 0; x < size; x++)
                for (int y = 0; y < size; y++)
                    for (int z = 0; z < size; z++)
                    {
                        bool shell = x == 0 || x == size - 1 || y == 0 || y == size - 1 || z == 0 || z == size - 1;
                        if (shell)
                            grid[x, y, z] = (byte)(1 + ((x + y + z) & 3));
                    }
            byte[] raw = KvxAndVoxelDefTests.BuildSyntheticKvx(grid, size * 0.5, size * 0.5, size);
            return KvxParser.Parse(raw, $"mip_{size}")!.PrimaryMip;
        }

        var mips = new KvxMipLevel?[KvxVoxelData.MaxMips];
        mips[0] = MakeCheckerMip(64);
        mips[1] = MakeCheckerMip(32);
        mips[2] = MakeCheckerMip(16);
        mips[3] = MakeCheckerMip(8);
        var kvx = new KvxVoxelData("checker64_4mips", mips, null);

        var lod0 = VoxelMeshBuilder.BuildWithLod(kvx, out var lod1, out var lod2, out var lod3);
        lod1.Should().NotBeNull();
        lod2.Should().NotBeNull();
        lod3.Should().NotBeNull("large 64x64x64 model with embedded mip3 must build LOD3");
        lod1!.Indices.Length.Should().BeLessThan(lod0.Indices.Length);
        lod2!.Indices.Length.Should().BeLessThan(lod1.Indices.Length);
        lod3!.Indices.Length.Should().BeLessThan(lod2.Indices.Length);
    }

    [Fact(DisplayName = "BuildWithLod builds LOD1 and synthesizes LOD2 on single-mip 16x16x16 models with >= 400 triangles")]
    public void BuildWithLodSynthesizesLod1AndLod2OnSingleMipModerateModels()
    {
        const int size = 16;
        var grid = new byte[size, size, size];
        for (int x = 0; x < size; x++)
            for (int y = 0; y < size; y++)
                for (int z = 0; z < size; z++)
                {
                    bool shell = x == 0 || x == size - 1 || y == 0 || y == size - 1 || z == 0 || z == size - 1;
                    if (shell)
                        grid[x, y, z] = (byte)(1 + ((x + y + z) & 3));
                }

        byte[] raw = KvxAndVoxelDefTests.BuildSyntheticKvx(grid, size * 0.5, size * 0.5, size);
        var kvx = KvxParser.Parse(raw, "checker16_singlemip.kvx")!;
        kvx.Mips[1].Should().BeNull();
        kvx.Mips[2].Should().BeNull();

        var lod0 = VoxelMeshBuilder.BuildWithLod(kvx, out var lod1, out var lod2);
        lod0.Indices.Length.Should().BeGreaterThanOrEqualTo(1200);
        lod1.Should().NotBeNull("16x16x16 single-mip model >= 400 tris must build LOD1");
        lod2.Should().NotBeNull("16x16x16 single-mip model with LOD1 >= 200 tris must synthesize 4x4x4 LOD2");
        lod1!.Indices.Length.Should().BeLessThan(lod0.Indices.Length);
        lod2!.Indices.Length.Should().BeLessThan(lod1.Indices.Length);
    }

    [Fact(DisplayName = "VoxelRenderer effective LOD distances scale with both per-voxel world size and bounding extent, and CanUseFarSpriteFallback handles near-zero roll")]
    public void EffectiveLodDistancesExtentAndRollFallback()
    {
        // 56u standard 1:1 monster vs 10u small spark/casing vs 56u high-res 0.5-scale monster
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1280, zoomFactor: 1.0, voxelWorldSize: 1.0, lod0Triangles: 2000, visibleVoxelCount: 800,
            out double monsterLod1, out double monsterLod2, out double monsterFar, maxWorldExtent: 56.0);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1280, zoomFactor: 1.0, voxelWorldSize: 1.0, lod0Triangles: 800, visibleVoxelCount: 800,
            out double tinyLod1, out double tinyLod2, out double tinyFar, maxWorldExtent: 10.0);
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.ComputeEffectiveLodDistances(
            1280, zoomFactor: 1.0, voxelWorldSize: 0.5, lod0Triangles: 2000, visibleVoxelCount: 800,
            out double hiresLod1, out double hiresLod2, out double hiresFar, maxWorldExtent: 56.0);

        tinyLod1.Should().BeLessThan(monsterLod1 * 0.4, "tiny 10u sparks/casings must switch to LOD1 much closer than 56u monsters");
        tinyLod2.Should().BeLessThan(monsterLod2 * 0.4);
        tinyFar.Should().BeLessThan(monsterFar * 0.4, "tiny objects must reach far 2D sprite fallback much earlier");
        hiresLod1.Should().BeLessThan(monsterLod1 * 0.6, "2x high-res 0.5-scale voxels should step down to 1:1 LOD1 at half the distance");
        hiresLod2.Should().BeLessThan(monsterLod2 * 0.6);
        hiresFar.Should().BeApproximately(monsterFar, 1e-6, "far sprite fallback depends on overall silhouette extent, not sub-voxel density");

        // CanUseFarSpriteFallback allows UseActorRoll actors when roll is near zero and rejects visibly rolled actors
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.CanUseFarSpriteFallback(
            renderDistanceSquared: 4000.0 * 4000.0, farFallbackDistance: 2000.0, maxExtent: 32.0,
            spin: 0, useActorPitch: true, pitchRadians: 0.0, useActorRoll: true, rollRadians: 0.01, pitchFromMomentum: false)
            .Should().BeTrue("near-zero roll must permit far 2D sprite fallback");
        Helion.Render.OpenGL.Renderers.Legacy.World.Voxels.VoxelRenderer.CanUseFarSpriteFallback(
            renderDistanceSquared: 4000.0 * 4000.0, farFallbackDistance: 2000.0, maxExtent: 32.0,
            spin: 0, useActorPitch: true, pitchRadians: 0.0, useActorRoll: true, rollRadians: 0.5, pitchFromMomentum: false)
            .Should().BeFalse("visibly rolled voxel actor must stay 3D");
    }
}
