using System;

namespace Helion.Resources.Voxels;

/// <summary>
/// Resolved runtime voxel model binding (combines parsed KVX geometry + VOXELDEF transform/behavior options).
/// Ported from UZDoom FVoxelDef (voxels.h).
/// </summary>
public sealed class VoxelDefinition
{
    public int VoxelId { get; }
    public KvxVoxelData Data { get; }

    public double Scale { get; init; } = 1.0;
    public int PlacedSpin { get; init; }
    public int DroppedSpin { get; init; }

    /// <summary>
    /// Base yaw angle offset in degrees (UZDoom convention: default 90.0; VOXELDEF AngleOffset = X stores X + 90.0).
    /// </summary>
    public double AngleOffsetDegrees { get; init; } = 90.0;

    /// <summary>Base yaw angle offset in radians.</summary>
    public double AngleOffsetRadians => AngleOffsetDegrees * (Math.PI / 180.0);

    public double XOffset { get; init; }
    public double YOffset { get; init; }
    public double ZOffset { get; init; }
    public bool OverridePalette { get; init; }
    public bool PitchFromMomentum { get; init; }
    public bool UseActorPitch { get; init; }
    public bool UseActorRoll { get; init; }

    public VoxelDefinition(int voxelId, KvxVoxelData data)
    {
        VoxelId = voxelId;
        Data = data;
    }
}
