using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Render.OpenGL.Renderers.Legacy.World;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Resources.Definitions.Decorate.Parser;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Tests.Unit.GameAction;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Composer;
using Helion.World.Entities.Definition.States;
using Helion.ZScript.Runtime;
using Xunit;

namespace Helion.Tests.Unit.Render;

[Collection("GameActions")]
public class SpriteVfxRenderingTests
{
    [Fact]
    public void EntityPackShadeColor_PreservesBlackStencilAndAllModesAsFiniteFloats()
    {
        VertexOptions.EntityPackShadeColor(0, VertexOptions.EntityShadeModeNone).Should().Be(0f);
        VertexOptions.EntityPackShadeColor(0, VertexOptions.EntityShadeModeFreezeTint).Should().Be(0f);

        (uint color, int mode)[] cases =
        [
            (0x60A8FFu, VertexOptions.EntityShadeModeFreezeTint),
            (0x000000u, VertexOptions.EntityShadeModeStencil), // StencilColor Black must remain non-zero & finite!
            (0xFFFFFFu, VertexOptions.EntityShadeModeStencil),
            (0xDDDDFFu, VertexOptions.EntityShadeModeStencil),
            (0xA0A0A0u, VertexOptions.EntityShadeModeShaded),
            (0x000000u, VertexOptions.EntityShadeModeShaded),
            (0xFF0000u, VertexOptions.EntityShadeModeShaded),
        ];

        foreach (var (color, mode) in cases)
        {
            float packed = VertexOptions.EntityPackShadeColor(color, mode);
            float.IsFinite(packed).Should().BeTrue();
            float.IsSubnormal(packed).Should().BeFalse();

            int bits = BitConverter.SingleToInt32Bits(packed);
            ((bits >> 24) & 3).Should().Be(mode);
            ((uint)(bits & 0x00FFFFFF)).Should().Be(color);
        }
    }

    [Fact]
    public void EntityPackOrientation_RoundTripsAllModesFlipVAndAngleAsFiniteFloats()
    {
        VertexOptions.EntityPackOrientation(VertexOptions.EntityOrientYBillboard, false, 0.0).Should().Be(0f);

        (int mode, bool flipV, double angle)[] cases =
        [
            (VertexOptions.EntityOrientYBillboard, false, 1.23),
            (VertexOptions.EntityOrientYBillboard, true, 0.0),
            (VertexOptions.EntityOrientXYBillboard, false, 0.0),
            (VertexOptions.EntityOrientXYBillboard, true, 0.5),
            (VertexOptions.EntityOrientFlatSprite, false, 0.0),
            (VertexOptions.EntityOrientFlatSprite, false, Math.PI / 2.0),
            (VertexOptions.EntityOrientFlatSprite, true, -Math.PI / 4.0),
            (VertexOptions.EntityOrientWallSprite, false, Math.PI * 1.5),
            (VertexOptions.EntityOrientWallSprite, true, Math.PI * 3.25),
        ];

        const double TwoPi = Math.PI * 2.0;
        foreach (var (mode, flipV, angle) in cases)
        {
            float packed = VertexOptions.EntityPackOrientation(mode, flipV, angle);
            float.IsFinite(packed).Should().BeTrue();
            float.IsSubnormal(packed).Should().BeFalse();

            int bits = BitConverter.SingleToInt32Bits(packed);
            (bits & 3).Should().Be(mode);
            (((bits >> 2) & 1) != 0).Should().Be(flipV);

            double unpackedAngle = ((bits >> 8) & 0xFFFF) * (TwoPi / 65536.0);
            double expected = angle % TwoPi;
            if (expected < 0)
                expected += TwoPi;
            double delta = Math.Abs(unpackedAngle - expected);
            if (delta > Math.PI)
                delta = TwoPi - delta;
            delta.Should().BeLessThan(TwoPi / 32768.0);
        }
    }

    [Fact]
    public void ImageHasPartialAlpha_DistinguishesSmoothPngFromBinaryCutoutAndUpdatesOnCopy()
    {
        // Binary cutout image (alpha 0, 255, and AlphaFlag=254) -> false
        uint[] binaryPixels = [0x00000000u, 0xFFFFFFFFu, ((uint)Image.AlphaFlag << 24) | 0x00112233u, 0xFF804020u];
        var binaryImg = new Image(binaryPixels, (2, 2), ImageType.Argb, default, Resources.ResourceNamespace.Sprites);
        binaryImg.HasPartialAlpha().Should().BeFalse();

        // Smooth partial-alpha image (alpha = 128) -> true
        uint[] smoothPixels = [0x00000000u, 0x80FFFFFFu, 0xFFFFFFFFu, 0x40102030u];
        var smoothImg = new Image(smoothPixels, (2, 2), ImageType.Argb, default, Resources.ResourceNamespace.Sprites);
        smoothImg.HasPartialAlpha().Should().BeTrue();

        // CopyPixelsFrom propagates HasPartialAlpha across reused fit buffer
        var fitImg = new Image((4, 4), ImageType.Argb);
        fitImg.CopyPixelsFrom(smoothImg);
        fitImg.HasPartialAlpha().Should().BeTrue();

        fitImg.ClearPixels();
        fitImg.CopyPixelsFrom(binaryImg);
        fitImg.HasPartialAlpha().Should().BeFalse();

        // SetPixel invalidates cache
        fitImg.SetPixel(0, 0, new Color(128, 255, 255, 255));
        fitImg.HasPartialAlpha().Should().BeTrue();
    }

    [Fact]
    public void DecorateParserAndComposer_ParseRenderStylesStencilColorsAndSpriteOrientationFlags()
    {
        const string decorate = """
            ACTOR BaseDecal
            {
                +FLATSPRITE
                +FORCEXYBILLBOARD
                RenderStyle Stencil
                StencilColor Black
                States
                {
                Spawn:
                    FLBL A 4
                    Loop
                }
            }

            ACTOR IceDecal : BaseDecal
            {
                StencilColor "DD DD FF"
            }

            ACTOR WallSign : BaseDecal
            {
                -FLATSPRITE
                +WALLSPRITE
                +SPRITEFLIP
                RenderStyle AddStencil
                StencilColor "FF 00 00"
            }

            ACTOR ShadedSmoke
            {
                +FORCEXYBILLBOARD
                RenderStyle Shaded
                StencilColor "A0 A0 A0"
                Alpha 1.0
                Scale 0.4
                States
                {
                Spawn:
                    SMO2 A 4
                    Loop
                }
            }

            Actor ShadedSmoke2 : ShadedSmoke { StencilColor "DD DD DD" Scale 0.7 Alpha 0.5 VSpeed 2.5
                States {
                Spawn:
                    SMO2 A 6
                    Wait
                }
            }

            ACTOR AddShadedGlow
            {
                RenderStyle AddShaded
                StencilColor "FF FF FF"
            }

            ACTOR DarkenCloud
            {
                RenderStyle Subtract
            }
            """;

        var parser = new DecorateParser("vfx_test.dec", _ => null);
        parser.Parse(decorate).Should().BeTrue();

        var baseActor = parser.ActorDefinitions.First(d => d.Name == "BaseDecal");
        baseActor.Properties.RenderStyle.Should().Be(RenderStyle.Stencil);
        baseActor.Properties.StencilColor.Should().Be(0x000000);
        baseActor.Flags.FlatSprite.Should().BeTrue();
        baseActor.Flags.ForceXYBillboard.Should().BeTrue();

        var iceActor = parser.ActorDefinitions.First(d => d.Name == "IceDecal");
        iceActor.Properties.StencilColor.Should().Be(0xDDDDFF);

        var wallActor = parser.ActorDefinitions.First(d => d.Name == "WallSign");
        wallActor.Properties.RenderStyle.Should().Be(RenderStyle.AddStencil);
        wallActor.Properties.StencilColor.Should().Be(0xFF0000);
        wallActor.Flags.FlatSprite.Should().BeFalse();
        wallActor.Flags.WallSprite.Should().BeTrue();
        wallActor.Flags.SpriteFlip.Should().BeTrue();

        var smokeActor = parser.ActorDefinitions.First(d => d.Name == "ShadedSmoke");
        smokeActor.Properties.RenderStyle.Should().Be(RenderStyle.Shaded);
        smokeActor.Properties.StencilColor.Should().Be(0xA0A0A0);

        var smoke2Actor = parser.ActorDefinitions.First(d => d.Name == "ShadedSmoke2");
        smoke2Actor.Properties.StencilColor.Should().Be(0xDDDDDD);
        smoke2Actor.Properties.Scale.Should().BeApproximately(0.7, 1e-5);
        smoke2Actor.Properties.Alpha.Should().BeApproximately(0.5, 1e-5);
        smoke2Actor.Properties.VSpeed.Should().BeApproximately(2.5, 1e-5);

        var addShaded = parser.ActorDefinitions.First(d => d.Name == "AddShadedGlow");
        addShaded.Properties.RenderStyle.Should().Be(RenderStyle.AddShaded);

        var subActor = parser.ActorDefinitions.First(d => d.Name == "DarkenCloud");
        subActor.Properties.RenderStyle.Should().Be(RenderStyle.Subtract);

        // Verify DefinitionFlagApplier propagates render flags into EntityDefinition.RenderFlags
        var composed = new EntityDefinition(1, "WallSign", null, []);
        DefinitionFlagApplier.Apply(composed, baseActor.Flags, baseActor.FlagProperties);
        (composed.RenderFlags & (int)ZScriptRenderFlags.FlatSprite).Should().NotBe(0);
        (composed.RenderFlags & (int)ZScriptRenderFlags.ForceXyBillboard).Should().NotBe(0);

        DefinitionFlagApplier.Apply(composed, wallActor.Flags, wallActor.FlagProperties);
        (composed.RenderFlags & (int)ZScriptRenderFlags.FlatSprite).Should().Be(0);
        (composed.RenderFlags & (int)ZScriptRenderFlags.WallSprite).Should().NotBe(0);
        (composed.RenderFlags & (int)ZScriptRenderFlags.XFlip).Should().NotBe(0);
    }

    [Fact]
    public void FragColorFunction_GeneratesStencilShadedAndDirectBlendShaderCode()
    {
        string entityOitFrag = FragFunction.FragColorFunction(
            FragColorFunctionOptions.Fuzz | FragColorFunctionOptions.Alpha | FragColorFunctionOptions.Colormap |
            FragColorFunctionOptions.Brightmaps | FragColorFunctionOptions.EntityShade,
            ColorMapFetchContext.Entity,
            OitOptions.OitTransparentPass);

        entityOitFrag.Should().Contain("shadeColorFrag.a > 2.5");
        entityOitFrag.Should().Contain("shadeColorFrag.a > 1.5");
        entityOitFrag.Should().Contain("dot(fragColor.rgb, vec3(0.299, 0.587, 0.114))");

        string directBlendFrag = FragFunction.FragColorFunction(
            FragColorFunctionOptions.Fuzz | FragColorFunctionOptions.Alpha | FragColorFunctionOptions.Colormap |
            FragColorFunctionOptions.Brightmaps | FragColorFunctionOptions.EntityShade,
            ColorMapFetchContext.Entity,
            OitOptions.DirectBlend);

        directBlendFrag.Should().Contain("fragColor.rgb = min(fragColor.rgb, vec3(colorClamp));");
        directBlendFrag.Should().NotContain("gammaCorrection");
    }

    [Fact]
    public void EntityActionFunctions_FadePrecisionAndRenderFlagMutationWorkInWorld()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(EntityActionFunctions_FadePrecisionAndRenderFlagMutationWorkInWorld),
            _ => { },
            cacheWorld: false);

        var entity = world.EntityManager.Create("Clip", new Vec3D(0, 0, 0));
        entity.Should().NotBeNull();

        // Fine-grained A_FadeOut(0.005) must not be clamped up to 0.01f
        entity!.Alpha = 1.0f;
        var fadeOut = EntityActionFunctions.Find("A_FadeOut")!;
        var fadeIn = EntityActionFunctions.Find("A_FadeIn")!;
        var changeFlag = EntityActionFunctions.Find("A_ChangeFlag")!;
        var setRenderStyle = EntityActionFunctions.Find("A_SetRenderStyle")!;

        var origArgs = entity.FrameState.Frame.Args;
        try
        {
            entity.FrameState.Frame.Args = new FrameArgs(["0.005"]);
            fadeOut(entity);
            entity.Alpha.Should().BeApproximately(0.995f, 1e-5f);

            entity.FrameState.Frame.Args = new FrameArgs(["0.002"]);
            fadeIn(entity);
            entity.Alpha.Should().BeApproximately(0.997f, 1e-5f);

            // Runtime A_ChangeFlag for sprite orientation & flip flags
            entity.FrameState.Frame.Args = new FrameArgs(["FLATSPRITE", "1"]);
            changeFlag(entity);
            (entity.RenderFlags & (int)ZScriptRenderFlags.FlatSprite).Should().NotBe(0);

            entity.FrameState.Frame.Args = new FrameArgs(["SPRITEFLIP", "1"]);
            changeFlag(entity);
            (entity.RenderFlags & (int)ZScriptRenderFlags.XFlip).Should().NotBe(0);

            entity.FrameState.Frame.Args = new FrameArgs(["YFLIP", "1"]);
            changeFlag(entity);
            (entity.RenderFlags & (int)ZScriptRenderFlags.YFlip).Should().NotBe(0);

            entity.FrameState.Frame.Args = new FrameArgs(["FLATSPRITE", "0"]);
            changeFlag(entity);
            (entity.RenderFlags & (int)ZScriptRenderFlags.FlatSprite).Should().Be(0);

            // Runtime A_SetRenderStyle for Stencil, Shaded, Subtract, AddStencil, AddShaded
            entity.FrameState.Frame.Args = new FrameArgs(["0.75", "STYLE_Stencil"]);
            setRenderStyle(entity);
            entity.RenderStyle.Should().Be(RenderStyle.Stencil);
            entity.Alpha.Should().BeApproximately(0.75f, 1e-5f);

            entity.FrameState.Frame.Args = new FrameArgs(["0.5", "STYLE_Shaded"]);
            setRenderStyle(entity);
            entity.RenderStyle.Should().Be(RenderStyle.Shaded);
            entity.Alpha.Should().BeApproximately(0.5f, 1e-5f);

            entity.FrameState.Frame.Args = new FrameArgs(["0.6", "STYLE_Subtract"]);
            setRenderStyle(entity);
            entity.RenderStyle.Should().Be(RenderStyle.Subtract);

            entity.FrameState.Frame.Args = new FrameArgs(["0.8", "STYLE_AddStencil"]);
            setRenderStyle(entity);
            entity.RenderStyle.Should().Be(RenderStyle.AddStencil);

            entity.FrameState.Frame.Args = new FrameArgs(["0.9", "STYLE_AddShaded"]);
            setRenderStyle(entity);
            entity.RenderStyle.Should().Be(RenderStyle.AddShaded);

            // A_SetBlend with ZDoom space-separated hex ("FF 00 00") must produce red, not default white
            var setBlend = EntityActionFunctions.Find("A_SetBlend")!;
            entity.FrameState.Frame.Args = new FrameArgs(["FF 00 00", "0.7", "15"]);
            setBlend(entity);
            var fade = world.AcsExecutor.Hud.ActiveFade;
            fade.Should().NotBeNull();
            fade!.R.Should().Be(255);
            fade.G.Should().Be(0);
            fade.B.Should().Be(0);
            fade.StartAlpha.Should().BeApproximately(0.7f, 1e-5f);
        }
        finally
        {
            entity.FrameState.Frame.Args = origArgs;
        }
    }

    [Fact]
    public void ShouldRenderHealthBar_ShowsEnemiesAndBarrelsOnlyAndExcludesBodyPartsAndHitboxes()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ShouldRenderHealthBar_ShowsEnemiesAndBarrelsOnlyAndExcludesBodyPartsAndHitboxes),
            _ => { },
            cacheWorld: false);

        // Enemies (including Lost Soul without COUNTKILL and BossBrain without ISMONSTER) and ExplosiveBarrel must render health bars.
        var imp = world.EntityManager.Create("DoomImp", new Vec3D(0, 0, 0))!;
        var lostSoul = world.EntityManager.Create("LostSoul", new Vec3D(64, 0, 0))!;
        var bossBrain = world.EntityManager.Create("BossBrain", new Vec3D(128, 0, 0))!;
        var barrel = world.EntityManager.Create("ExplosiveBarrel", new Vec3D(192, 0, 0))!;

        EntityRenderer.ShouldRenderHealthBar(imp, 0).Should().BeTrue();
        EntityRenderer.ShouldRenderHealthBar(lostSoul, 0).Should().BeTrue();
        EntityRenderer.ShouldRenderHealthBar(bossBrain, 0).Should().BeTrue();
        EntityRenderer.ShouldRenderHealthBar(barrel, 0).Should().BeTrue();

        // Missing/null placeholder sprite must never render a health bar.
        EntityRenderer.ShouldRenderHealthBar(imp, 0, hasValidSprite: false).Should().BeFalse();

        // HealthLimit respects both default Properties.Health and ScriptSpawnHealthOverride.
        EntityRenderer.ShouldRenderHealthBar(barrel, 50).Should().BeFalse();
        barrel.ScriptSpawnHealthOverride = 100;
        EntityRenderer.ShouldRenderHealthBar(barrel, 50).Should().BeTrue();
        barrel.ScriptSpawnHealthOverride = 0;

        // PlayerPawn must never render an enemy health bar.
        EntityRenderer.ShouldRenderHealthBar(world.Player, 0).Should().BeFalse();

        // Shootable non-monster body part / gib / severed head must NOT render a health bar.
        var gib = world.EntityManager.Create("Clip", new Vec3D(256, 0, 0))!;
        gib.Flags.SetShootable();
        gib.Properties.Health = 40;
        EntityRenderer.ShouldRenderHealthBar(gib, 0).Should().BeFalse();

        // Shootable corpse (even if IsMonster were set) must NOT render a health bar.
        var corpse = world.EntityManager.Create("DoomImp", new Vec3D(320, 0, 0))!;
        corpse.Flags.SetCorpse();
        EntityRenderer.ShouldRenderHealthBar(corpse, 0).Should().BeFalse();

        // Shootable Hitbox species actor (even if IsMonster or Solid) must NOT render a health bar.
        var hitbox = world.EntityManager.Create("DoomImp", new Vec3D(384, 0, 0))!;
        hitbox.ScriptSpecies = "Hitbox";
        EntityRenderer.ShouldRenderHealthBar(hitbox, 0).Should().BeFalse();

        // Shootable missile / thrown projectile must NOT render a health bar.
        var missile = world.EntityManager.Create("ExplosiveBarrel", new Vec3D(448, 0, 0))!;
        missile.Flags.SetMissile();
        EntityRenderer.ShouldRenderHealthBar(missile, 0).Should().BeFalse();
    }
}
