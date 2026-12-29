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
        bool worldPaused = false,
        bool allowAngleInterpolation = true)
    {
        bool interpolateAngles = allowAngleInterpolation && (entity.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0;

        double actorYaw = interpolateAngles
            ? entity.PrevAngleRadians + ZScriptMath.DeltaAngleRadians(entity.PrevAngleRadians, entity.AngleRadians) * tickFraction
            : entity.AngleRadians;

        double actorPitch = interpolateAngles
            ? entity.PrevPitchRadians + ZScriptMath.DeltaAngleRadians(entity.PrevPitchRadians, entity.PitchRadians) * tickFraction
            : entity.PitchRadians;

        double actorRoll = interpolateAngles
            ? entity.PrevRollRadians + ZScriptMath.DeltaAngleRadians(entity.PrevRollRadians, entity.RollRadians) * tickFraction
            : entity.RollRadians;

        double scaleX = entity.Scale.X > 0 ? entity.Scale.X : 1.0;
        double scaleY = entity.Scale.Y > 0 ? entity.Scale.Y : 1.0;
        bool mirrorX = entity.Flags.Mirror() || (entity.RenderFlags & (int)ZScriptRenderFlags.XFlip) != 0;
        bool rollCenter = (entity.RenderFlags & (int)ZScriptRenderFlags.RollCenter) != 0;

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
            worldPaused ? worldGametick : worldGametick + tickFraction,
            rollCenter);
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
        double smoothGametick,
        bool rollCenter = false)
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

        // 4. Scale factors (mirroring flips local KVX X left-right)
        double sx = actorScaleX * def.Scale * (mirrorX ? -1.0 : 1.0);
        double sy = actorScaleX * def.Scale;
        double sz = actorScaleY * def.Scale;
        bool negDet = (sx * sy * sz) < 0.0;

        // 5. Match UZDoom FSpriteModelFrame::ObjectToWorldMatrix rotation order:
        //      R_actor = Rz(actorYaw + spriteRotation) * Ry(-pitch) * Rx(roll)
        //      M_model = R_actor * Rz(-spin) * Scale * T(offset) * Rz(angleOffset)
        //    Applying Rz(angleOffset) INSIDE Ry(-pitch) * Rx(roll) rotates KVX's native front (-Y)
        //    to actor-forward (+X) before pitch and roll are applied, so pitch tilts nose up/down
        //    instead of rolling the voxel sideways.
        double actorYaw = actorYawRad + spriteRotationRad;
        double cz = Math.Cos(actorYaw), szz = Math.Sin(actorYaw);
        double cy = Math.Cos(-pitch), syy = Math.Sin(-pitch);
        double cx = Math.Cos(roll), sxx = Math.Sin(roll);

        // R_actor = Rz(actorYaw) * Ry(-pitch) * Rx(roll)
        double a00 = cz * cy;
        double a01 = cz * syy * sxx - szz * cx;
        double a02 = cz * syy * cx + szz * sxx;

        double a10 = szz * cy;
        double a11 = szz * syy * sxx + cz * cx;
        double a12 = szz * syy * cx - cz * sxx;

        double a20 = -syy;
        double a21 = cy * sxx;
        double a22 = cy * cx;

        // R_model = R_actor * Rz(angleOffset - spin)
        double modelYaw = def.AngleOffsetRadians - spinRad;
        double cm = Math.Cos(modelYaw), sm = Math.Sin(modelYaw);

        double r00 = a00 * cm + a01 * sm;
        double r01 = -a00 * sm + a01 * cm;
        double r02 = a02;

        double r10 = a10 * cm + a11 * sm;
        double r11 = -a10 * sm + a11 * cm;
        double r12 = a12;

        double r20 = a20 * cm + a21 * sm;
        double r21 = -a20 * sm + a21 * cm;
        double r22 = a22;

        var row0 = new Vec3F((float)(r00 * sx), (float)(r01 * sy), (float)(r02 * sz));
        var row1 = new Vec3F((float)(r10 * sx), (float)(r11 * sy), (float)(r12 * sz));
        var row2 = new Vec3F((float)(r20 * sx), (float)(r21 * sy), (float)(r22 * sz));

        // VOXELDEF offsets live in actor-facing space before model AngleOffset (matching UZDoom models.cpp)
        Vec3F worldOffset = Vec3F.Zero;
        if (def.XOffset != 0 || def.YOffset != 0 || def.ZOffset != 0)
        {
            double cs = Math.Cos(-spinRad), ss = Math.Sin(-spinRad);
            double o00 = (a00 * cs + a01 * ss) * sx;
            double o01 = (-a00 * ss + a01 * cs) * sy;
            double o02 = a02 * sz;

            double o10 = (a10 * cs + a11 * ss) * sx;
            double o11 = (-a10 * ss + a11 * cs) * sy;
            double o12 = a12 * sz;

            double o20 = (a20 * cs + a21 * ss) * sx;
            double o21 = (-a20 * ss + a21 * cs) * sy;
            double o22 = a22 * sz;

            double ox = def.XOffset;
            double oy = def.YOffset;
            double oz = def.ZOffset;
            worldOffset = new Vec3F(
                (float)(o00 * ox + o01 * oy + o02 * oz),
                (float)(o10 * ox + o11 * oy + o12 * oz),
                (float)(o20 * ox + o21 * oy + o22 * oz));
        }

        // Honor +ROLLCENTER (RF_ROLLCENTER): pivot actor roll around the voxel's vertical midpoint
        // rather than its floor/foot pivot so rolling actors spin in place instead of vaulting vertically.
        if (rollCenter && roll != 0.0)
        {
            double centerZ;
            if (def.Data.CachedMesh is { } mesh)
            {
                centerZ = 0.5 * (mesh.BoundsMin.Z + mesh.BoundsMax.Z);
            }
            else
            {
                var mip = def.Data.PrimaryMip;
                centerZ = mip.PivotZ - mip.SizeZ * 0.5;
            }

            double czScaled = centerZ * sz;
            worldOffset = new Vec3F(
                worldOffset.X + (float)(-a02 * czScaled),
                worldOffset.Y + (float)(-a12 * czScaled),
                worldOffset.Z + (float)((1.0 - a22) * czScaled));
        }

        return new VoxelTransformResult(row0, row1, row2, worldOffset, negDet);
    }
}
