using System;
using System.Collections.Generic;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.Voxels;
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
}
