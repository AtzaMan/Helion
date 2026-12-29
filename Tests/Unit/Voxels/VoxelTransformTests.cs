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

    [Fact(DisplayName = "UseActorPitch with default +90 deg AngleOffset pitches KVX front up/down without sideways roll")]
    public void UseActorPitchTiltsFrontUpDownNotSideways()
    {
        var def = CreateDef(angleOffsetDegrees: 90.0, useActorPitch: true, useActorRoll: true);
        double pitchUp30 = Math.PI / 6.0; // +30 deg looking up (Helion PitchRadians > 0 = up)

        // Actor facing East (yaw = 0): KVX front (0, -1, 0) pitches up toward (+cos30, 0, +sin30),
        // KVX left (+1, 0, 0) stays completely level at (0, +1, 0), top (0, 0, +1) tilts back (-sin30, 0, +cos30).
        var east = VoxelTransform.Compute(def, actorYawRad: 0.0, actorPitchRad: pitchUp30, actorRollRad: 0.0,
            0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0);

        var front = east.TransformPoint(new Vec3F(0, -1, 0));
        front.X.Should().BeApproximately(MathF.Cos(MathF.PI / 6f), 1e-5f);
        front.Y.Should().BeApproximately(0f, 1e-5f);
        front.Z.Should().BeApproximately(MathF.Sin(MathF.PI / 6f), 1e-5f);

        var left = east.TransformPoint(new Vec3F(1, 0, 0));
        left.X.Should().BeApproximately(0f, 1e-5f);
        left.Y.Should().BeApproximately(1f, 1e-5f);
        left.Z.Should().BeApproximately(0f, 1e-5f);

        var top = east.TransformPoint(new Vec3F(0, 0, 1));
        top.X.Should().BeApproximately(-MathF.Sin(MathF.PI / 6f), 1e-5f);
        top.Y.Should().BeApproximately(0f, 1e-5f);
        top.Z.Should().BeApproximately(MathF.Cos(MathF.PI / 6f), 1e-5f);

        // Actor facing North (yaw = +90 deg) pitching down -30 deg: KVX front pitches toward (0, +cos30, -sin30),
        // KVX left stays level at (-1, 0, 0) with Z == 0.
        var northDown = VoxelTransform.Compute(def, actorYawRad: Math.PI / 2.0, actorPitchRad: -pitchUp30, actorRollRad: 0.0,
            0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0);

        var nFront = northDown.TransformPoint(new Vec3F(0, -1, 0));
        nFront.X.Should().BeApproximately(0f, 1e-5f);
        nFront.Y.Should().BeApproximately(MathF.Cos(MathF.PI / 6f), 1e-5f);
        nFront.Z.Should().BeApproximately(-MathF.Sin(MathF.PI / 6f), 1e-5f);

        var nLeft = northDown.TransformPoint(new Vec3F(1, 0, 0));
        nLeft.Z.Should().BeApproximately(0f, 1e-5f);

        // Custom AngleOffset = 180 (stored as 270 deg, e.g. Doom EXP Wraith authored facing +Y):
        // Local front (0, +1, 0) also pitches up cleanly toward (+cos30, 0, +sin30) with zero roll.
        var def180 = CreateDef(angleOffsetDegrees: 270.0, useActorPitch: true);
        var wraithUp = VoxelTransform.Compute(def180, actorYawRad: 0.0, actorPitchRad: pitchUp30, actorRollRad: 0.0,
            0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0);
        var wFront = wraithUp.TransformPoint(new Vec3F(0, 1, 0));
        wFront.X.Should().BeApproximately(MathF.Cos(MathF.PI / 6f), 1e-5f);
        wFront.Y.Should().BeApproximately(0f, 1e-5f);
        wFront.Z.Should().BeApproximately(MathF.Sin(MathF.PI / 6f), 1e-5f);
        wraithUp.TransformPoint(new Vec3F(-1, 0, 0)).Z.Should().BeApproximately(0f, 1e-5f);
    }

    [Fact(DisplayName = "UseActorRoll and AlignToPlane slope alignment align KVX up vector to sloped floor normal")]
    public void UseActorRollAndSlopeAlignmentMatchFloorNormal()
    {
        var def = CreateDef(angleOffsetDegrees: 90.0, useActorPitch: true, useActorRoll: true);
        double slope30 = Math.PI / 6.0;
        // Floor sloping up toward +X has normal (-sin30, 0, cos30).
        // Facing North (+90 deg): AlignToPlane sets Pitch = 0, Roll = -30 deg.
        var sideways = VoxelTransform.Compute(def, actorYawRad: Math.PI / 2.0, actorPitchRad: 0.0, actorRollRad: -slope30,
            0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0);
        var up = sideways.TransformPoint(new Vec3F(0, 0, 1));
        up.X.Should().BeApproximately(-MathF.Sin(MathF.PI / 6f), 1e-5f);
        up.Y.Should().BeApproximately(0f, 1e-5f);
        up.Z.Should().BeApproximately(MathF.Cos(MathF.PI / 6f), 1e-5f);

        // PitchFromMomentum with default +90 deg AngleOffset also pitches KVX front (0, -1, 0) upward without rolling.
        var missileDef = CreateDef(angleOffsetDegrees: 90.0, pitchFromMomentum: true);
        var missileUp = VoxelTransform.Compute(missileDef, actorYawRad: 0.0, 0.0, 0.0, 0.0,
            new Vec3D(10, 0, 10), 1.0, 1.0, false, false, 0.0);
        var mFront = missileUp.TransformPoint(new Vec3F(0, -1, 0));
        mFront.X.Should().BeApproximately(MathF.Cos(MathF.PI / 4f), 1e-5f);
        mFront.Y.Should().BeApproximately(0f, 1e-5f);
        mFront.Z.Should().BeApproximately(MathF.Sin(MathF.PI / 4f), 1e-5f);
        missileUp.TransformPoint(new Vec3F(1, 0, 0)).Z.Should().BeApproximately(0f, 1e-5f);
    }

    [Fact(DisplayName = "RollCenter (+ROLLCENTER) pivots actor roll around vertical midpoint instead of floor/foot pivot")]
    public void RollCenterPivotsAroundVerticalMidpointInsteadOfFeet()
    {
        // Build a 1x1x36 voxel whose KVX pivot is at the feet (PivotZ = 36),
        // so local Z spans [0, 36] with vertical midpoint centerZ = 18.
        var grid = new byte[1, 1, 36];
        for (int z = 0; z < 36; z++)
            grid[0, 0, z] = 1;
        var kvx = KvxParser.Parse(KvxAndVoxelDefTests.BuildSyntheticKvx(grid, 0.5, 0.5, 36.0), "tall_roll.kvx")!;
        var def = new VoxelDefinition(0, kvx)
        {
            Scale = 1.0,
            AngleOffsetDegrees = 90.0,
            UseActorPitch = true,
            UseActorRoll = true
        };

        // Zero roll -> zero world offset even when rollCenter is enabled
        var zeroRoll = VoxelTransform.Compute(def, 0.0, 0.0, 0.0, 0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0, rollCenter: true);
        zeroRoll.WorldOffset.Should().Be(Vec3F.Zero);

        // Without rollCenter, rolling 180 deg around feet plunges the head (0,0,36) underground to Z = -36
        var footPivot180 = VoxelTransform.Compute(def, 0.0, 0.0, Math.PI, 0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0, rollCenter: false);
        footPivot180.TransformPoint(new Vec3F(0, 0, 36)).Z.Should().BeApproximately(-36f, 1e-4f);

        // With rollCenter = true, rolling 180 deg keeps vertical midpoint (0,0,18) fixed at Z = 18,
        // head lands cleanly on the floor at Z = 0, and feet rise to Z = 36.
        var centerPivot180 = VoxelTransform.Compute(def, 0.0, 0.0, Math.PI, 0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0, rollCenter: true);
        var mid180 = centerPivot180.TransformPoint(new Vec3F(0, 0, 18));
        mid180.X.Should().BeApproximately(0f, 1e-4f);
        mid180.Y.Should().BeApproximately(0f, 1e-4f);
        mid180.Z.Should().BeApproximately(18f, 1e-4f);
        centerPivot180.TransformPoint(new Vec3F(0, 0, 36)).Z.Should().BeApproximately(0f, 1e-4f);
        centerPivot180.TransformPoint(new Vec3F(0, 0, 0)).Z.Should().BeApproximately(36f, 1e-4f);

        // At 90 deg roll with rollCenter = true, midpoint stays at (0, 0, 18) and both ends lie at Z = 18
        var centerPivot90 = VoxelTransform.Compute(def, 0.0, 0.0, Math.PI * 0.5, 0.0, Vec3D.Zero, 1.0, 1.0, false, false, 0.0, rollCenter: true);
        var mid90 = centerPivot90.TransformPoint(new Vec3F(0, 0, 18));
        mid90.X.Should().BeApproximately(0f, 1e-4f);
        mid90.Y.Should().BeApproximately(0f, 1e-4f);
        mid90.Z.Should().BeApproximately(18f, 1e-4f);
        centerPivot90.TransformPoint(new Vec3F(0, 0, 36)).Z.Should().BeApproximately(18f, 1e-4f);
        centerPivot90.TransformPoint(new Vec3F(0, 0, 0)).Z.Should().BeApproximately(18f, 1e-4f);

        // Vertical scaling (actorScaleY = 2.0) scales the center pivot cleanly (mid at Z = 36, head at Z = 0 on 180 deg roll)
        var scaled180 = VoxelTransform.Compute(def, 0.0, 0.0, Math.PI, 0.0, Vec3D.Zero, 1.0, 2.0, false, false, 0.0, rollCenter: true);
        scaled180.TransformPoint(new Vec3F(0, 0, 18)).Z.Should().BeApproximately(36f, 1e-4f);
        scaled180.TransformPoint(new Vec3F(0, 0, 36)).Z.Should().BeApproximately(0f, 1e-4f);
    }
}
