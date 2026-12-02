using System;
using Helion.Geometry.Vectors;
using Helion.World.Entities;
using Helion.ZScript.Runtime;

namespace Helion.Resources.Voxels;

/// <summary>
/// Computed 3x3 orientation+scale matrix and world-space offset for a voxel instance.
/// Ported from UZDoom FSpriteModelFrame::ObjectToWorldMatrix (E:\source\repos\UZDoom\src\r_data\models.cpp).
/// </summary>
public readonly struct VoxelTransformResult
{
    public readonly Vec3F Row0;
    public readonly Vec3F Row1;
    public readonly Vec3F Row2;
    public readonly Vec3F WorldOffset;
    public readonly bool NegativeDeterminant;

    public VoxelTransformResult(Vec3F row0, Vec3F row1, Vec3F row2, Vec3F worldOffset, bool negativeDeterminant)
    {
        Row0 = row0;
        Row1 = row1;
        Row2 = row2;
        WorldOffset = worldOffset;
        NegativeDeterminant = negativeDeterminant;
    }

    public Vec3F TransformPoint(Vec3F localPos) => new(
        Row0.X * localPos.X + Row0.Y * localPos.Y + Row0.Z * localPos.Z + WorldOffset.X,
        Row1.X * localPos.X + Row1.Y * localPos.Y + Row1.Z * localPos.Z + WorldOffset.Y,
        Row2.X * localPos.X + Row2.Y * localPos.Y + Row2.Z * localPos.Z + WorldOffset.Z);
}

public static class VoxelTransform
{
    private const double EqualEpsilon = 1e-6;

    public static VoxelTransformResult Compute(
        Entity entity,
        VoxelDefinition def,
        int worldGametick,
        double tickFraction,
        bool worldPaused = false)
    {
        bool interpolateAngles = (entity.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0;

        double actorYaw = interpolateAngles
            ? entity.PrevAngleRadians + ZScriptMath.DeltaAngleRadians(entity.PrevAngleRadians, entity.AngleRadians) * tickFraction
            : entity.AngleRadians;

        double actorPitch = interpolateAngles
            ? entity.PrevPitchRadians + (entity.PitchRadians - entity.PrevPitchRadians) * tickFraction
            : entity.PitchRadians;

        double actorRoll = interpolateAngles
            ? entity.PrevRollRadians + (entity.RollRadians - entity.PrevRollRadians) * tickFraction
            : entity.RollRadians;

        double scaleX = entity.Scale.X > 0 ? entity.Scale.X : 1.0;
        double scaleY = entity.Scale.Y > 0 ? entity.Scale.Y : 1.0;
        bool mirrorX = entity.Flags.Mirror() || (entity.RenderFlags & (int)ZScriptRenderFlags.XFlip) != 0;

        return Compute(
            def,
            actorYaw,
            actorPitch,
            actorRoll,
            entity.SpriteRotationRadians,
            entity.Velocity,
            scaleX,
            scaleY,
            mirrorX,
            entity.Flags.Dropped(),
            worldPaused ? worldGametick : worldGametick + tickFraction);
    }

    public static VoxelTransformResult Compute(
        VoxelDefinition def,
        double actorYawRad,
        double actorPitchRad,
        double actorRollRad,
        double spriteRotationRad,
        in Vec3D velocity,
        double actorScaleX,
        double actorScaleY,
        bool mirrorX,
        bool isDropped,
        double smoothGametick)
    {
        // 1. Pitch (PitchFromMomentum + UseActorPitch)
        double pitch = 0.0;
        if (def.PitchFromMomentum)
        {
            double vx = velocity.X;
            double vy = velocity.Y;
            double vz = velocity.Z;
            double lenSq = vx * vx + vy * vy + vz * vz;
            if (lenSq > EqualEpsilon)
            {
                double xyLen = Math.Sqrt(vx * vx + vy * vy);
                double momPitch = Math.Atan2(vz, xyLen);
                if (xyLen > EqualEpsilon)
                {
                    double forwardDot = (vx * Math.Cos(actorYawRad) + vy * Math.Sin(actorYawRad)) / xyLen;
                    if (forwardDot < 0.0)
                        momPitch = -momPitch;
                }
                else
                {
                    momPitch = Math.Abs(momPitch);
                }
                pitch += momPitch;
            }
        }

        if (def.UseActorPitch)
            pitch += actorPitchRad;

        // 2. Roll
        double roll = def.UseActorRoll ? actorRollRad : 0.0;

        // 3. Spin (PlacedSpin / DroppedSpin) matching UZDoom models.cpp:
        //    rotationSpeed = spin / 55.55; turns = tic / (200.0 / rotationSpeed);
        double spinRad = 0.0;
        int spin = isDropped ? def.DroppedSpin : def.PlacedSpin;
        if (spin != 0)
        {
            double rotationSpeed = spin / 55.55;
            double turns = smoothGametick / (200.0 / rotationSpeed);
            turns -= Math.Floor(turns);
            spinRad = turns * (Math.PI * 2.0);
        }

        // Total yaw around +Z: actor yaw + spriteRotation + VOXELDEF angleoffset (+90 deg base) - spin
        double yaw = actorYawRad + spriteRotationRad + def.AngleOffsetRadians - spinRad;

        // 4. Scale factors (mirroring flips local X)
        double sx = actorScaleX * def.Scale * (mirrorX ? -1.0 : 1.0);
        double sy = actorScaleX * def.Scale;
        double sz = actorScaleY * def.Scale;
        bool negDet = (sx * sy * sz) < 0.0;

        // 5. Build R = Rz(yaw) * Ry(-pitch) * Rx(roll) * Diag(sx, sy, sz)
        //    Ry(-pitch) lifts +X toward +Z for positive pitch in Helion's right-handed Z-up frame.
        double cz = Math.Cos(yaw), szz = Math.Sin(yaw);
        double cy = Math.Cos(-pitch), syy = Math.Sin(-pitch);
        double cx = Math.Cos(roll), sxx = Math.Sin(roll);

        // R_rot = Rz(yaw) * Ry(-pitch) * Rx(roll)
        double r00 = cz * cy;
        double r01 = cz * syy * sxx - szz * cx;
        double r02 = cz * syy * cx + szz * sxx;

        double r10 = szz * cy;
        double r11 = szz * syy * sxx + cz * cx;
        double r12 = szz * syy * cx - cz * sxx;

        double r20 = -syy;
        double r21 = cy * sxx;
        double r22 = cy * cx;

        var row0 = new Vec3F((float)(r00 * sx), (float)(r01 * sy), (float)(r02 * sz));
        var row1 = new Vec3F((float)(r10 * sx), (float)(r11 * sy), (float)(r12 * sz));
        var row2 = new Vec3F((float)(r20 * sx), (float)(r21 * sy), (float)(r22 * sz));

        // VOXELDEF offsets in rotated/scaled space
        Vec3F worldOffset = Vec3F.Zero;
        if (def.XOffset != 0 || def.YOffset != 0 || def.ZOffset != 0)
        {
            float ox = (float)def.XOffset;
            float oy = (float)def.YOffset;
            float oz = (float)def.ZOffset;
            worldOffset = new Vec3F(
                row0.X * ox + row0.Y * oy + row0.Z * oz,
                row1.X * ox + row1.Y * oy + row1.Z * oz,
                row2.X * ox + row2.Y * oy + row2.Z * oz);
        }

        return new VoxelTransformResult(row0, row1, row2, worldOffset, negDet);
    }
}
