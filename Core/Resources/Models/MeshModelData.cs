using System;
using System.Collections.Generic;
using Helion.Geometry.Vectors;
using Helion.Resources.Voxels;

namespace Helion.Resources.Models;

/// <summary>
/// A single triangulated surface of a 3D model at a specific animation frame.
/// Reuses <see cref="VoxelMeshData"/> (<see cref="VoxelMeshVertex"/> = pos/uv/faceShade + triangle indices)
/// so instanced rendering shares Helion's exact lighting, fog, OIT, and spotlight shader pipeline.
/// </summary>
public sealed class MeshModelSurface
{
    public string Name { get; }
    public string DefaultSkin { get; }
    public VoxelMeshData[] Frames { get; }

    public MeshModelSurface(string name, string defaultSkin, VoxelMeshData[] frames)
    {
        Name = name;
        DefaultSkin = defaultSkin;
        Frames = frames;
    }

    public VoxelMeshData GetFrame(int frameIndex)
    {
        if (Frames.Length == 0)
            return new VoxelMeshData([], [], Vec3F.Zero, Vec3F.Zero);
        return Frames[Math.Clamp(frameIndex, 0, Frames.Length - 1)];
    }
}

/// <summary>
/// Parsed MD3 or MD2 3D model containing named frames and one or more triangulated surfaces.
/// </summary>
public sealed class MeshModelData
{
    public string SourcePath { get; }
    public int FrameCount { get; }
    public string[] FrameNames { get; }
    public MeshModelSurface[] Surfaces { get; }
    public Vec3F BoundsMin { get; }
    public Vec3F BoundsMax { get; }
    private readonly Dictionary<string, int> m_frameNameToIndex;

    public MeshModelData(string sourcePath, int frameCount, string[] frameNames, MeshModelSurface[] surfaces, Vec3F boundsMin, Vec3F boundsMax)
    {
        SourcePath = sourcePath;
        FrameCount = frameCount;
        FrameNames = frameNames;
        Surfaces = surfaces;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;

        m_frameNameToIndex = new Dictionary<string, int>(frameNames.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < frameNames.Length; i++)
        {
            if (!string.IsNullOrEmpty(frameNames[i]) && !m_frameNameToIndex.ContainsKey(frameNames[i]))
                m_frameNameToIndex[frameNames[i]] = i;
        }
    }

    public int FindFrameIndex(string? frameName)
    {
        if (string.IsNullOrEmpty(frameName))
            return 0;
        return m_frameNameToIndex.TryGetValue(frameName, out int idx) ? idx : 0;
    }
}
