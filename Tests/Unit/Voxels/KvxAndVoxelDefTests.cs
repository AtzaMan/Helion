using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.Voxels;
using Helion.World.Entities.Definition;
using Xunit;

namespace Helion.Tests.Unit.Voxels;

public class KvxAndVoxelDefTests
{
    /// <summary>
    /// Helper that builds a valid Ken Silverman KVX binary buffer from a 3D color grid (0 = empty, 1..255 = palette color)
    /// matching UZDoom's R_LoadKVX format, with exact per-voxel backface cull masks and optional 6-bit VGA palette.
    /// </summary>
    public static byte[] BuildSyntheticKvx(
        byte[,,] grid,
        double pivotX,
        double pivotY,
        double pivotZ,
        byte[]? vga6BitPalette = null)
    {
        int sx = grid.GetLength(0);
        int sy = grid.GetLength(1);
        int sz = grid.GetLength(2);

        using var slabMs = new MemoryStream();
        int[] offsetX = new int[sx + 1];
        ushort[] offsetXY = new ushort[sx * (sy + 1)];

        for (int x = 0; x < sx; x++)
        {
            offsetX[x] = (int)slabMs.Position;
            for (int y = 0; y < sy; y++)
            {
                offsetXY[x * (sy + 1) + y] = (ushort)(slabMs.Position - offsetX[x]);
                int z = 0;
                while (z < sz)
                {
                    if (grid[x, y, z] == 0)
                    {
                        z++;
                        continue;
                    }

                    int zStart = z;
                    while (z < sz && grid[x, y, z] != 0)
                        z++;
                    int zLen = z - zStart;

                    byte cull = 0;
                    for (int zz = zStart; zz < z; zz++)
                    {
                        if (x == 0 || grid[x - 1, y, zz] == 0) cull |= KvxParser.CullLeft;
                        if (x == sx - 1 || grid[x + 1, y, zz] == 0) cull |= KvxParser.CullRight;
                        if (y == 0 || grid[x, y - 1, zz] == 0) cull |= KvxParser.CullFront;
                        if (y == sy - 1 || grid[x, y + 1, zz] == 0) cull |= KvxParser.CullBack;
                    }
                    if (zStart == 0 || grid[x, y, zStart - 1] == 0) cull |= KvxParser.CullTop;
                    if (z == sz || grid[x, y, z] == 0) cull |= KvxParser.CullBottom;

                    slabMs.WriteByte((byte)zStart);
                    slabMs.WriteByte((byte)zLen);
                    slabMs.WriteByte(cull);
                    for (int zz = zStart; zz < z; zz++)
                        slabMs.WriteByte(grid[x, y, zz]);
                }
            }
            offsetXY[x * (sy + 1) + sy] = (ushort)(slabMs.Position - offsetX[x]);
        }
        offsetX[sx] = (int)slabMs.Position;

        byte[] slabs = slabMs.ToArray();
        int offsetTableBytes = (sx + 1) * 4 + sx * (sy + 1) * 2;
        int numbytes = 24 + offsetTableBytes + slabs.Length;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(numbytes);
        bw.Write(sx);
        bw.Write(sy);
        bw.Write(sz);
        bw.Write((int)Math.Round(pivotX * 256.0));
        bw.Write((int)Math.Round(pivotY * 256.0));
        bw.Write((int)Math.Round(pivotZ * 256.0));

        for (int x = 0; x <= sx; x++)
            bw.Write(offsetX[x] + offsetTableBytes);
        for (int i = 0; i < offsetXY.Length; i++)
            bw.Write(offsetXY[i]);
        bw.Write(slabs);

        if (vga6BitPalette != null)
        {
            vga6BitPalette.Length.Should().Be(768);
            bw.Write(vga6BitPalette);
        }

        bw.Flush();
        return ms.ToArray();
    }

    [Fact(DisplayName = "KvxParser decodes dimensions, 24.8 pivots, slab columns, and 6-bit VGA palette expansion")]
    public void ParseValidKvxWithPalette()
    {
        var grid = new byte[2, 2, 3];
        grid[0, 0, 0] = 42;
        grid[0, 0, 1] = 42;
        grid[1, 1, 2] = 17;

        var vgaPal = new byte[768];
        vgaPal[42 * 3 + 0] = 63; // -> 255
        vgaPal[42 * 3 + 1] = 32; // -> (32<<2)|(32>>4) = 130
        vgaPal[42 * 3 + 2] = 0;  // -> 0

        byte[] bytes = BuildSyntheticKvx(grid, pivotX: 1.0, pivotY: 1.5, pivotZ: 3.0, vgaPal);
        var kvx = KvxParser.Parse(bytes, "test.kvx");

        kvx.Should().NotBeNull();
        kvx!.PrimaryMip.SizeX.Should().Be(2);
        kvx.PrimaryMip.SizeY.Should().Be(2);
        kvx.PrimaryMip.SizeZ.Should().Be(3);
        kvx.PrimaryMip.PivotX.Should().BeApproximately(1.0, 1e-4);
        kvx.PrimaryMip.PivotY.Should().BeApproximately(1.5, 1e-4);
        kvx.PrimaryMip.PivotZ.Should().BeApproximately(3.0, 1e-4);

        // Verify slab at (0, 0): ztop=0, zleng=2, cull includes all 6 sides, colors=[42, 42]
        var col00 = kvx.PrimaryMip.GetColumnSlabs(0, 0);
        col00.Length.Should().Be(5);
        col00[0].Should().Be(0);
        col00[1].Should().Be(2);
        col00[3].Should().Be(42);
        col00[4].Should().Be(42);

        // Verify 6-bit VGA -> 8-bit RGB expansion
        kvx.HasCustomPalette.Should().BeTrue();
        kvx.Palette![42 * 3 + 0].Should().Be(255);
        kvx.Palette[42 * 3 + 1].Should().Be(130);
        kvx.Palette[42 * 3 + 2].Should().Be(0);

        // OverridePalette removes embedded palette
        var overridden = kvx.CloneWithPaletteOverride(overridePalette: true);
        overridden.HasCustomPalette.Should().BeFalse();
        kvx.HasCustomPalette.Should().BeTrue();
    }

    [Fact(DisplayName = "KvxParser safely rejects truncated or malformed KVX data")]
    public void RejectMalformedKvx()
    {
        KvxParser.Parse(ReadOnlySpan<byte>.Empty, "empty.kvx").Should().BeNull();
        KvxParser.Parse(new byte[20], "tiny.kvx").Should().BeNull();

        var badDim = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(badDim.AsSpan(0), 60);
        BinaryPrimitives.WriteInt32LittleEndian(badDim.AsSpan(4), 300); // > 256
        BinaryPrimitives.WriteInt32LittleEndian(badDim.AsSpan(8), 4);
        BinaryPrimitives.WriteInt32LittleEndian(badDim.AsSpan(12), 4);
        KvxParser.Parse(badDim, "baddim.kvx").Should().BeNull();
    }

    [Fact(DisplayName = "VOXELDEF parses multi-sprite bindings, angle offset (+90 deg), spins, offsets, and flags")]
    public void ParseVoxelDefAndResolveVoxelManager()
    {
        const string voxelDefText = """
            // Standard ammo clip with custom spin and angle offset
            CLIPA0 CLIPB0 = "voxels/clipa.kvx"
            {
                Scale = 0.85
                PlacedSpin = 30
                DroppedSpin = 90
                AngleOffset = -90
                XOffset = 1.5
                YOffset = -2.0
                ZOffset = 4.0
                OverridePalette
                PitchFromMomentum
                UseActorPitch
                UseActorRoll
            }

            /* 4-char all-frames wildcard with unified Spin */
            STIM = "stimpack"
            {
                Spin = 45
            }

            // Unbind implicit voxel
            SHELA0 = "none"
            """;

        var def = new VoxelDefDefinition();
        def.Parse(voxelDefText);
        def.Entries.Should().HaveCount(3);

        var clipRule = def.Entries[0];
        clipRule.Bindings.Should().HaveCount(2);
        clipRule.Bindings[0].Should().Be(new VoxelSpriteBinding("CLIP", 0));
        clipRule.Bindings[1].Should().Be(new VoxelSpriteBinding("CLIP", 1));
        clipRule.VoxelName.Should().Be("voxels/clipa.kvx");
        clipRule.Scale.Should().BeApproximately(0.85, 1e-6);
        clipRule.PlacedSpin.Should().Be(30);
        clipRule.DroppedSpin.Should().Be(90);
        clipRule.AngleOffsetDegrees.Should().BeApproximately(0.0, 1e-6); // -90 + 90 == 0
        clipRule.XOffset.Should().BeApproximately(1.5, 1e-6);
        clipRule.YOffset.Should().BeApproximately(-2.0, 1e-6);
        clipRule.ZOffset.Should().BeApproximately(4.0, 1e-6);
        clipRule.OverridePalette.Should().BeTrue();
        clipRule.PitchFromMomentum.Should().BeTrue();
        clipRule.UseActorPitch.Should().BeTrue();
        clipRule.UseActorRoll.Should().BeTrue();

        var stimRule = def.Entries[1];
        stimRule.Bindings.Should().ContainSingle(b => b.Sprite == "STIM" && b.Frame == null);
        stimRule.PlacedSpin.Should().Be(45);
        stimRule.DroppedSpin.Should().Be(45);
        stimRule.AngleOffsetDegrees.Should().BeApproximately(90.0, 1e-6); // default +90

        // Wire into VoxelManager with implicit + explicit resolution
        var singleVoxel = new byte[1, 1, 1];
        singleVoxel[0, 0, 0] = 10;
        var pal = new byte[768];
        pal[30] = 63;
        byte[] kvxBytes = BuildSyntheticKvx(singleVoxel, 0.5, 0.5, 1.0, pal);

        var raw = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["voxels/clipa.kvx"] = kvxBytes,
            ["voxels/stimpack.kvx"] = kvxBytes,
            ["voxels/shela.kvx"] = kvxBytes,
            ["voxels/mediA.kvx"] = kvxBytes // implicit binding!
        };

        var frameTable = new EntityFrameTable();
        int clipIdx = frameTable.GetSpriteIndex("CLIP");
        int stimIdx = frameTable.GetSpriteIndex("STIM");
        int shelIdx = frameTable.GetSpriteIndex("SHEL");
        int mediIdx = frameTable.GetSpriteIndex("MEDI");

        var mgr = new VoxelManager();
        mgr.LoadFromMemory(raw, def, frameTable);

        mgr.HasAnyVoxels.Should().BeTrue();

        // Explicit CLIP frame A & B
        var clipA = mgr.GetVoxel(clipIdx, 0);
        clipA.Should().NotBeNull();
        clipA!.Scale.Should().BeApproximately(0.85, 1e-6);
        clipA.Data.HasCustomPalette.Should().BeFalse("OverridePalette drops embedded palette");
        mgr.GetVoxel(clipIdx, 1).Should().BeSameAs(clipA);
        mgr.GetVoxel(clipIdx, 2).Should().BeNull();

        // Explicit STIM all 29 frames
        mgr.GetVoxel(stimIdx, 0).Should().NotBeNull();
        mgr.GetVoxel(stimIdx, 12).Should().NotBeNull();
        mgr.GetVoxel(stimIdx, 0)!.PlacedSpin.Should().Be(45);

        // Unbound SHEL frame A
        mgr.GetVoxel(shelIdx, 0).Should().BeNull();

        // Implicit MEDI frame A with default +90 angle offset & embedded palette retained
        var mediA = mgr.GetVoxel(mediIdx, 0);
        mediA.Should().NotBeNull();
        mediA!.AngleOffsetDegrees.Should().BeApproximately(90.0, 1e-6);
        mediA.Data.HasCustomPalette.Should().BeTrue();
    }
}
