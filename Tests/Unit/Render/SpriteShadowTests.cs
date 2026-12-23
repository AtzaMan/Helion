using System;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Tests.Unit.GameAction;
using Helion.Util.Configs.Components;
using Helion.World.Entities;
using Xunit;

namespace Helion.Tests.Unit.Render;

[Collection("GameActions")]
public class SpriteShadowTests
{
    [Fact]
    public void ShouldRenderSpriteShadow_RespectsModesAndExclusions()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ShouldRenderSpriteShadow_RespectsModesAndExclusions),
            _ => { },
            cacheWorld: false);

        const double maxDistSq = 1536.0 * 1536.0;
        var imp = world.EntityManager.Create("DoomImp", new Vec3D(0, 0, 0))!;
        var barrel = world.EntityManager.Create("ExplosiveBarrel", new Vec3D(64, 0, 0))!;
        var clip = world.EntityManager.Create("Clip", new Vec3D(128, 0, 0))!;
        var blood = world.EntityManager.Create("Blood", new Vec3D(192, 0, 0))!;
        imp.RenderDistanceSquared = 100.0;
        barrel.RenderDistanceSquared = 100.0;
        clip.RenderDistanceSquared = 100.0;
        blood.RenderDistanceSquared = 100.0;
        world.Player.RenderDistanceSquared = 100.0;

        // Off mode always rejects.
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.Off, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(world.Player, SpriteShadowMode.Off, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();

        // MonstersAndPlayers includes monsters and players, excludes props/pickups/blood.
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeTrue();
        EntityRenderer.ShouldRenderSpriteShadow(world.Player, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeTrue();
        EntityRenderer.ShouldRenderSpriteShadow(barrel, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(clip, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(blood, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();

        // All mode adds solid props and inventory pickups, still excludes blood.
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeTrue();
        EntityRenderer.ShouldRenderSpriteShadow(barrel, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeTrue();
        EntityRenderer.ShouldRenderSpriteShadow(clip, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeTrue();
        EntityRenderer.ShouldRenderSpriteShadow(blood, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();

        // Common exclusions.
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, isFlatOrWallSprite: true, false, true, RenderStyle.Normal).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, isSkyOrNoRenderFloor: true, true, RenderStyle.Normal).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, hasValidTexture: false, RenderStyle.Normal).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Add).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.ColorAdd).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Subtract).Should().BeFalse();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Translucent).Should().BeTrue();
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Fuzzy).Should().BeTrue();

        // Distance cutoff and excessive flight height.
        imp.RenderDistanceSquared = maxDistSq + 1.0;
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();
        imp.RenderDistanceSquared = 100.0;
        imp.Position = new Vec3D(0, 0, imp.HighestFloorZ + EntityShadowProgram.MaxFlightHeight + 1.0);
        EntityRenderer.ShouldRenderSpriteShadow(imp, SpriteShadowMode.MonstersAndPlayers, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();
        imp.Position = new Vec3D(0, 0, imp.HighestFloorZ);

        // Corpse, missile, and Hitbox-species actors must be excluded.
        var corpse = world.EntityManager.Create("DoomImp", new Vec3D(256, 0, 0))!;
        corpse.RenderDistanceSquared = 100.0;
        corpse.Flags.SetCorpse();
        EntityRenderer.ShouldRenderSpriteShadow(corpse, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();

        var missile = world.EntityManager.Create("DoomImp", new Vec3D(320, 0, 0))!;
        missile.RenderDistanceSquared = 100.0;
        missile.Flags.SetMissile();
        EntityRenderer.ShouldRenderSpriteShadow(missile, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();

        var hitbox = world.EntityManager.Create("DoomImp", new Vec3D(384, 0, 0))!;
        hitbox.RenderDistanceSquared = 100.0;
        hitbox.ScriptSpecies = "Hitbox";
        EntityRenderer.ShouldRenderSpriteShadow(hitbox, SpriteShadowMode.All, maxDistSq, false, false, true, RenderStyle.Normal).Should().BeFalse();
    }

    [Theory]
    [InlineData(0.0f, 0, 0, 0)]
    [InlineData(0.35f, 1, 0, 128)]
    [InlineData(1.0f, 1, 1, 255)]
    [InlineData(1.5f, 0, 1, 300)]
    public void EntityPackShadowOptions_RoundTripsBitsAsNormalFiniteFloat(float alpha, int flipU, int flipV, int lightLevel)
    {
        float packed = VertexOptions.EntityPackShadowOptions(alpha, flipU, flipV, lightLevel);
        float.IsNormal(packed).Should().BeTrue();
        float.IsFinite(packed).Should().BeTrue();

        int bits = BitConverter.SingleToInt32Bits(packed);
        (bits & 0xFF).Should().Be(Math.Clamp((int)(alpha * 255.0f), 0, 255));
        ((bits >> 8) & 1).Should().Be(flipU & 1);
        ((bits >> 9) & 1).Should().Be(flipV & 1);
        ((bits >> 10) & 0xFF).Should().Be(Math.Clamp(lightLevel, 0, 255));
        ((bits >> 24) & 1).Should().Be(1);
    }

    [Fact]
    public void ComputeShadowQuad_ProjectsGroundedAirborneLiftAndFadeCorrectly()
    {
        // Camera looking along +Y => viewRightNormal = (+1, 0), forward = (0, +1).
        Vec2F right = new(1, 0);
        Vec2F viewPos = new(0, 0);
        float maxDistSq = 1000f * 1000f;

        // Grounded entity at (0, 200, 10), floor = 10, width = 40 (offsetXY=20), height = 56 (offsetZ=0).
        EntityShadowProgram.ComputeShadowQuad(
            pos: new(0, 200, 10),
            prevPos: new(0, 200, 10),
            curFloorZ: 10,
            prevFloorZ: 10,
            timeFrac: 0.5f,
            viewRightNormal: right,
            viewPosXY: viewPos,
            offsetXY: 20,
            offsetZ: 0,
            worldWidth: 40,
            worldHeight: 56,
            baseAlpha: 1.0f,
            shadowAlpha: 0.5f,
            lightLevel: 255,
            maxDistanceSquared: maxDistSq,
            out Vec3F footLeft,
            out Vec3F footRight,
            out Vec3F headLeft,
            out Vec3F headRight,
            out float groundedAlpha);

        footLeft.Should().Be(new Vec3F(-20, 200, 10 + EntityShadowProgram.FloorLift));
        footRight.Should().Be(new Vec3F(20, 200, 10 + EntityShadowProgram.FloorLift));
        headLeft.X.Should().BeApproximately(-20 + 56 * EntityShadowProgram.ShadowShearScale, 1e-4f);
        headLeft.Y.Should().BeApproximately(200 + 56 * EntityShadowProgram.ShadowLengthScale, 1e-4f);
        headLeft.Z.Should().BeApproximately(10 + EntityShadowProgram.FloorLift, 1e-4f);
        headRight.X.Should().BeApproximately(20 + 56 * EntityShadowProgram.ShadowShearScale, 1e-4f);
        groundedAlpha.Should().BeApproximately(0.5f, 1e-4f);

        // Moving lift + airborne entity: interpPos=(0, 200, 138), interpFloor=10 (height=128 -> 50% fade).
        EntityShadowProgram.ComputeShadowQuad(
            pos: new(0, 200, 148),
            prevPos: new(0, 200, 128),
            curFloorZ: 20,
            prevFloorZ: 0,
            timeFrac: 0.5f,
            viewRightNormal: right,
            viewPosXY: viewPos,
            offsetXY: 20,
            offsetZ: 0,
            worldWidth: 40,
            worldHeight: 56,
            baseAlpha: 1.0f,
            shadowAlpha: 0.5f,
            lightLevel: 255,
            maxDistanceSquared: maxDistSq,
            out Vec3F airFootLeft,
            out _,
            out _,
            out _,
            out float airAlpha);

        airFootLeft.Z.Should().BeApproximately(10 + EntityShadowProgram.FloorLift, 1e-4f);
        airFootLeft.Y.Should().BeApproximately(200 + 128 * EntityShadowProgram.ShadowLengthScale, 1e-4f);
        airAlpha.Should().BeApproximately(0.25f, 1e-4f);

        // Outer 25% distance fade (dist = 875 => distSq = 765625, midway between 750^2=562500 and 1000^2=1000000).
        EntityShadowProgram.ComputeShadowQuad(
            pos: new(0, 875, 0),
            prevPos: new(0, 875, 0),
            curFloorZ: 0,
            prevFloorZ: 0,
            timeFrac: 1.0f,
            viewRightNormal: right,
            viewPosXY: viewPos,
            offsetXY: 20,
            offsetZ: 0,
            worldWidth: 40,
            worldHeight: 56,
            baseAlpha: 1.0f,
            shadowAlpha: 0.5f,
            lightLevel: 255,
            maxDistanceSquared: maxDistSq,
            out _,
            out _,
            out _,
            out _,
            out float distAlpha);

        distAlpha.Should().BeLessThan(0.35f).And.BeGreaterThan(0.2f);
    }
}
