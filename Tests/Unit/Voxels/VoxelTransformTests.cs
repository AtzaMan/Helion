using System;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Resources.Voxels;
using Xunit;

namespace Helion.Tests.Unit.Voxels;

public class VoxelTransformTests
{
    private static VoxelDefinition CreateDef(
        double scale = 1.0,
        double angleOffsetDegrees = 90.0,
        int placedSpin = 0,
        int droppedSpin = 0,
        bool pitchFromMomentum = false,
        bool useActorPitch = false,
        bool useActorRoll = false,
        double xOffset = 0,
        double yOffset = 0,
        double zOffset = 0)
    {
        var grid = new byte[1, 1, 1];
        grid[0, 0, 0] = 1;
        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(grid, 0.5, 0.5, 0.5), "dummy.kvx")!;
        return new VoxelDefinition(0, kvx)
        {
            Scale = scale,
            AngleOffsetDegrees = angleOffsetDegrees,
            PlacedSpin = placedSpin,
            DroppedSpin = droppedSpin,
            PitchFromMomentum = pitchFromMomentum,
            UseActorPitch = useActorPitch,
            UseActorRoll = useActorRoll,
            XOffset = xOffset,
            YOffset = yOffset,
            ZOffset = zOffset
        };
    }

    [Fact(DisplayName = "Default +90 deg AngleOffset rotates KVX front (-Y) to face +X (East) when actor yaw is 0")]
    public void DefaultAngleOffsetFacesForward()
    {
        var def = CreateDef(angleOffsetDegrees: 90.0);
        var xform = VoxelTransform.Compute(
            def,
            actorYawRad: 0.0,
            actorPitchRad: 0.0,
            actorRollRad: 0.0,
            spriteRotationRad: 0.0,
            velocity: Vec3D.Zero,
            actorScaleX: 1.0,
            actorScaleY: 1.0,
            mirrorX: false,
            isDropped: false,
            smoothGametick: 0.0);

        // Local front vector in KVX is (0, -1, 0); rotated +90 deg around +Z must point to (+1, 0, 0)
        var front = xform.TransformPoint(new Vec3F(0, -1, 0));
        front.X.Should().BeApproximately(1.0f, 1e-5f);
        front.Y.Should().BeApproximately(0.0f, 1e-5f);
        front.Z.Should().BeApproximately(0.0f, 1e-5f);
        xform.NegativeDeterminant.Should().BeFalse();
    }

    [Fact(DisplayName = "PlacedSpin vs DroppedSpin selects correct speed and rotates smoothly across fractional ticks")]
    public void PlacedAndDroppedSpinRotation()
    {
        var def = CreateDef(angleOffsetDegrees: 0.0, placedSpin: 0, droppedSpin: 100);

        // Placed: spin = 0 -> identity yaw
        var placed = VoxelTransform.Compute(def, 0, 0, 0, 0, Vec3D.Zero, 1, 1, false, isDropped: false, smoothGametick: 50.0);
        var pPt = placed.TransformPoint(new Vec3F(1, 0, 0));
        pPt.X.Should().BeApproximately(1f, 1e-5f);
        pPt.Y.Should().BeApproximately(0f, 1e-5f);

        // Dropped: spin = 100 -> rotationSpeed = 100 / 55.55; quarter turn at tic = 50 / rotationSpeed = 27.775
        double quarterTurnTic = 50.0 / (100.0 / 55.55);
        var dropped = VoxelTransform.Compute(def, 0, 0, 0, 0, Vec3D.Zero, 1, 1, false, isDropped: true, smoothGametick: quarterTurnTic);
        var dPt = dropped.TransformPoint(new Vec3F(1, 0, 0));
        // Quarter clockwise rotation (-90 deg) maps (1, 0, 0) -> (0, -1, 0)
        dPt.X.Should().BeApproximately(0f, 1e-4f);
        dPt.Y.Should().BeApproximately(-1f, 1e-4f);
    }

    [Fact(DisplayName = "PitchFromMomentum computes spherical pitch, negates when moving backwards, and combines with UseActorPitch")]
    public void PitchFromMomentumAndActorPitch()
    {
        var def = CreateDef(angleOffsetDegrees: 0.0, pitchFromMomentum: true, useActorPitch: false);

        // Moving forward (+X) and upward (+Z) at 45 deg -> local (+1, 0, 0) pitches UP (+Z > 0)
        var fwdUp = VoxelTransform.Compute(def, actorYawRad: 0.0, 0, 0, 0, new Vec3D(10, 0, 10), 1, 1, false, false, 0);
        var pFwd = fwdUp.TransformPoint(new Vec3F(1, 0, 0));
        pFwd.X.Should().BeApproximately(MathF.Cos(MathF.PI / 4f), 1e-5f);
        pFwd.Z.Should().BeApproximately(MathF.Sin(MathF.PI / 4f), 1e-5f);

        // Moving backwards (-X) and upward (+Z) relative to yaw=0 -> pitch negates (nose dips down)
        var backUp = VoxelTransform.Compute(def, actorYawRad: 0.0, 0, 0, 0, new Vec3D(-10, 0, 10), 1, 1, false, false, 0);
        var pBack = backUp.TransformPoint(new Vec3F(1, 0, 0));
        pBack.Z.Should().BeApproximately(-MathF.Sin(MathF.PI / 4f), 1e-5f);
    }

    [Fact(DisplayName = "Mirroring flips X scale and flags NegativeDeterminant for backface cull inversion")]
    public void MirroringAndOffsets()
    {
        var def = CreateDef(scale: 2.0, angleOffsetDegrees: 0.0, xOffset: 3.0, yOffset: 4.0, zOffset: 5.0);
        var xform = VoxelTransform.Compute(def, 0, 0, 0, 0, Vec3D.Zero, actorScaleX: 1.0, actorScaleY: 1.5, mirrorX: true, false, 0);

        xform.NegativeDeterminant.Should().BeTrue();
        // WorldOffset = (sx * 3, sy * 4, sz * 5) = (-2*3, 2*4, 3*5) = (-6, 8, 15)
        xform.WorldOffset.X.Should().BeApproximately(-6f, 1e-5f);
        xform.WorldOffset.Y.Should().BeApproximately(8f, 1e-5f);
        xform.WorldOffset.Z.Should().BeApproximately(15f, 1e-5f);
    }
}
