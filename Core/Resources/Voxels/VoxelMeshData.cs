using System;
using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Graphics;

namespace Helion.Resources.Voxels;

/// <summary>
/// Per-vertex mesh data for a compiled KVX voxel model (24 bytes, packed).
/// Coordinates are in Helion local model space (Z-up, right-handed, centered around KVX pivot).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct VoxelMeshVertex : IEquatable<VoxelMeshVertex>
{
    public Vec3F Pos;
    public Vec2F UV;
    public float FaceShade;

    public VoxelMeshVertex(Vec3F pos, Vec2F uv, float faceShade)
    {
        Pos = pos;
        UV = uv;
        FaceShade = faceShade;
    }

    public readonly bool Equals(VoxelMeshVertex other) =>
        Pos.X == other.Pos.X && Pos.Y == other.Pos.Y && Pos.Z == other.Pos.Z &&
        UV.X == other.UV.X && UV.Y == other.UV.Y &&
        FaceShade == other.FaceShade;

    public readonly override bool Equals(object? obj) => obj is VoxelMeshVertex other && Equals(other);

    public readonly override int GetHashCode() =>
        HashCode.Combine(Pos.X, Pos.Y, Pos.Z, UV.X, UV.Y, FaceShade);
}

/// <summary>
/// CPU-side compiled voxel triangle mesh + 16x16 palette texture image ready for GPU upload.
/// </summary>
public sealed class VoxelMeshData
{
    public VoxelMeshVertex[] Vertices { get; }
    public uint[] Indices { get; }
    public Vec3F BoundsMin { get; }
    public Vec3F BoundsMax { get; }

    public VoxelMeshData(VoxelMeshVertex[] vertices, uint[] indices, Vec3F boundsMin, Vec3F boundsMax)
    {
        Vertices = vertices;
        Indices = indices;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
    }
}
