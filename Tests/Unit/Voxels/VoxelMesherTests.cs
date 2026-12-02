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

    [Fact(DisplayName = "Solid 2x2x2 cube culls all interior faces and deduplicates shared vertices")]
    public void InteriorFaceCullingAndVertexDedup()
    {
        var cube = new byte[2, 2, 2];
        for (int x = 0; x < 2; x++)
            for (int y = 0; y < 2; y++)
                for (int z = 0; z < 2; z++)
                    cube[x, y, z] = 33;

        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(cube, 1.0, 1.0, 2.0), "cube2.kvx")!;
        var mesh = VoxelMeshBuilder.Build(kvx);

        // Each of the 4 columns has:
        // - Top exposed (1 quad), Bottom exposed (1 quad), 2 outer side faces (1 merged vertical quad each) = 4 quads/col
        // 4 columns * 4 quads = 16 quads = 96 indices (zero interior faces!)
        mesh.Indices.Should().HaveCount(96);
        // Without deduplication 16 quads = 64 vertices; with dedup it's significantly fewer!
        mesh.Vertices.Length.Should().BeLessThan(64);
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
