using FluentAssertions;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Models;
using Helion.Resources;
using Helion.Resources.Definitions.StatusBar;
using Helion.Resources.Definitions.StatusBar.Enums;
using Helion.Tests.Unit.GameAction.Util;
using Helion.Util.Container;
using Helion.Util.SerializationContexts;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.StatusBar;
using System;
using System.Collections.Generic;
using System.Text.Json;
using Xunit;

namespace Helion.Tests.Unit.GameAction
{
    public partial class Inventory
    {
        private static EntityDefinition CreateCustomPowerupDef(
            int id,
            string name,
            string parentClass,
            PowerupColor? color = null,
            PowerupColorMap? colormap = null,
            int duration = -30,
            bool noScreenBlink = false)
        {
            var def = new EntityDefinition(id, name, null, [parentClass, "Powerup", "Inventory", "Actor"]);
            def.Properties.Powerup.Color = color;
            def.Properties.Powerup.Colormap = colormap;
            def.Properties.Powerup.Duration = duration;
            def.InventoryNoScreenBlink = noScreenBlink;
            return def;
        }

        [Fact(DisplayName = "3-arg neutral grayscale Powerup.Colormap activates non-inverse colormap without fullbright")]
        public void PowerupColormap_Grayscale3Arg_SetsNonInverseColormapWithoutFullbright()
        {
            AssertNoPowerups(Player);

            var def = CreateCustomPowerupDef(
                99001,
                "TestTimeFreezerGray",
                "PowerTimeFreezer",
                colormap: new PowerupColorMap(Color.FromInts(255, 255, 255, 255)),
                duration: -10);

            var powerup = new PowerupBase(Player, def, PowerupType.TimeFreezer);
            Player.Inventory.Powerups.Add(powerup);
            try
            {
                powerup.EffectType.Should().Be(PowerupEffectType.ColorMap);
                powerup.IsInverseColorMap.Should().BeFalse();
                powerup.ColorMapStart.Should().Be(Vec3F.Zero);
                powerup.ColorMapEnd.Should().Be(Vec3F.One);

                Player.DrawInvulnerableColorMap().Should().BeFalse("grayscale colormap must not trigger vanilla InverseMap");
                Player.DrawFullBright().Should().BeFalse("TimeFreezer grayscale must not force fullbright lighting");
                Player.TryGetActivePowerupColorMap(out Vec3F start, out Vec3F end).Should().BeTrue();
                start.Should().Be(Vec3F.Zero);
                end.Should().Be(Vec3F.One);
            }
            finally
            {
                Player.Inventory.RemovePowerup(powerup);
            }
        }

        [Fact(DisplayName = "Named colormaps and 6-arg custom colormaps resolve exact GZDoom endpoints")]
        public void PowerupColormap_NamedAndSixArg_ResolveExactEndpoints()
        {
            AssertNoPowerups(Player);

            var cases = new (string Name, Vec3F Start, Vec3F End, bool IsInverse)[]
            {
                ("GoldMap", Vec3F.Zero, new Vec3F(1.5f, 0.75f, 0f), false),
                ("RedMap", Vec3F.Zero, new Vec3F(1.5f, 0f, 0f), false),
                ("GreenMap", Vec3F.Zero, new Vec3F(0f, 1.5f, 0f), false),
                ("BlueMap", Vec3F.Zero, new Vec3F(0f, 0f, 1.5f), false),
                ("InverseMap", Vec3F.One, Vec3F.Zero, true),
            };

            foreach (var (name, expectedStart, expectedEnd, expectedInverse) in cases)
            {
                var def = CreateCustomPowerupDef(99002, $"Test_{name}", "PowerLightAmp", color: new PowerupColor(name));
                var p = new PowerupBase(Player, def, PowerupType.LightAmp);
                p.EffectType.Should().Be(PowerupEffectType.ColorMap, $"{name} must be a true colormap");
                p.ColorMapStart.Should().Be(expectedStart, $"{name} start endpoint");
                p.ColorMapEnd.Should().Be(expectedEnd, $"{name} end endpoint");
                p.IsInverseColorMap.Should().Be(expectedInverse, $"{name} inverse flag");
            }

            // 6-arg custom non-inverse colormap: DecoratePropertyParser stores (start -> Destination, end -> Source with Source.A=255)
            var custom6 = CreateCustomPowerupDef(
                99003,
                "TestCustom6",
                "PowerTimeFreezer",
                colormap: new PowerupColorMap(
                    source: Color.FromInts(255, 255, 204, 102),
                    destination: Color.FromInts(255, 51, 0, 0)));
            var pCustom6 = new PowerupBase(Player, custom6, PowerupType.TimeFreezer);
            pCustom6.EffectType.Should().Be(PowerupEffectType.ColorMap);
            pCustom6.IsInverseColorMap.Should().BeFalse();
            pCustom6.ColorMapStart.X.Should().BeApproximately(51 / 255f, 1e-5f);
            pCustom6.ColorMapEnd.Y.Should().BeApproximately(204 / 255f, 1e-5f);

            // 6-arg exact inverse (1,1,1) -> (0,0,0) sets IsInverseColorMap
            var inv6 = CreateCustomPowerupDef(
                99004,
                "TestInv6",
                "PowerInvulnerable",
                colormap: new PowerupColorMap(
                    source: Color.FromInts(255, 0, 0, 0),
                    destination: Color.FromInts(255, 255, 255, 255)));
            var pInv6 = new PowerupBase(Player, inv6, PowerupType.Invulnerable);
            pInv6.EffectType.Should().Be(PowerupEffectType.ColorMap);
            pInv6.IsInverseColorMap.Should().BeTrue();
        }

        [Fact(DisplayName = "Named Powerup.Color strings and #RRGGBB hex strings parse into valid screen tints")]
        public void PowerupColor_NamedAndHex_ParseCorrectly()
        {
            var red = new PowerupBase(Player, CreateCustomPowerupDef(99005, "TestRed", "PowerProtection", new PowerupColor("Red", 0.3)), PowerupType.Protection);
            red.EffectType.Should().Be(PowerupEffectType.Color);
            red.DrawColor.Should().Be(Color.FromInts(0, 255, 0, 0));
            red.DrawAlpha.Should().BeApproximately(0.3f, 1e-5f);

            var hex = new PowerupBase(Player, CreateCustomPowerupDef(99006, "TestHex", "PowerDamage", new PowerupColor("#00FF80", 0.25)), PowerupType.Damage);
            hex.EffectType.Should().Be(PowerupEffectType.Color);
            hex.DrawColor.Should().Be(Color.FromInts(0, 0, 255, 128));
            hex.DrawAlpha.Should().BeApproximately(0.25f, 1e-5f);

            var lightBlue = new PowerupBase(Player, CreateCustomPowerupDef(99007, "TestLightBlue", "PowerSpeed", new PowerupColor("Light Blue", 0.4)), PowerupType.Speed);
            lightBlue.EffectType.Should().Be(PowerupEffectType.Color);
            lightBlue.DrawColor.Should().Be(Color.FromInts(0, 173, 216, 230));
            lightBlue.DrawAlpha.Should().BeApproximately(0.4f, 1e-5f);
        }

        [Fact(DisplayName = "+INVENTORY.NOSCREENBLINK prevents powerup visual blinking in final 128 tics")]
        public void PowerupNoScreenBlink_NeverBlinksInFinal128Tics()
        {
            AssertNoPowerups(Player);

            var def = CreateCustomPowerupDef(
                99008,
                "TestNoBlink",
                "PowerTimeFreezer",
                colormap: new PowerupColorMap(Color.FromInts(255, 255, 255, 255)),
                duration: 200,
                noScreenBlink: true);
            var powerup = new PowerupBase(Player, def, PowerupType.TimeFreezer);
            Player.Inventory.Powerups.Add(powerup);
            try
            {
                powerup.NoScreenBlink.Should().BeTrue();
                for (int t = 0; t < 199; t++)
                {
                    World.Tick();
                    powerup.DrawPowerupEffect.Should().BeTrue($"NoScreenBlink powerup must remain visible on tic {t} (remaining={powerup.EffectTicks})");
                }
            }
            finally
            {
                Player.Inventory.RemovePowerup(powerup);
            }
        }

        [Fact(DisplayName = "Multi-powerup Powerup.Color blending uses ZDoom R_AddBlend and skips blinked-off powerups")]
        public void MultiPowerupColorBlending_AndBlinkFallthrough()
        {
            AssertNoPowerups(Player);

            var radsuit = GameActions.CreateEntity(World, "Radsuit", Vec3D.Zero);
            var berserk = GameActions.CreateEntity(World, "Berserk", Vec3D.Zero);
            World.PerformItemPickup(Player, radsuit);
            World.PerformItemPickup(Player, berserk);

            var customBlueDef = CreateCustomPowerupDef(99009, "TestBlueTint", "PowerProtection", new PowerupColor("00 00 FF", 0.25), duration: -120);
            var customBlue = new PowerupBase(Player, customBlueDef, PowerupType.Protection);
            Player.Inventory.Powerups.Add(customBlue);

            try
            {
                // All 3 active: RadSuit (0,255,0 @ 0.125), Berserk (255,0,0 @ 0.5), CustomBlue (0,0,255 @ 0.25)
                Player.Inventory.TryGetBlendedPowerupColor(1f, 1f, out Color blended, out float alpha).Should().BeTrue();
                alpha.Should().BeApproximately(1f - (1f - 0.125f) * (1f - 0.5f) * (1f - 0.25f), 0.002f);
                blended.R.Should().BeGreaterThan(0);
                blended.G.Should().BeGreaterThan(0);
                blended.B.Should().BeGreaterThan(0);

                // In Palette mode without PaletteTrueColorOverlay, Strength/IronFeet are handled by PLAYPAL,
                // while custom mod tints still blend cleanly via excludeVanillaPaletteTypes: true.
                Player.Inventory.TryGetBlendedPowerupColor(1f, 1f, out Color customOnly, out float customAlpha, excludeVanillaPaletteTypes: true).Should().BeTrue();
                customOnly.R.Should().Be(0);
                customOnly.G.Should().Be(0);
                customOnly.B.Should().Be(255);
                customAlpha.Should().BeApproximately(0.25f, 0.002f);

                // Remove Berserk and advance RadSuit to a blink-off frame (EffectTicks == 128 -> DrawPowerupEffect == false)
                Player.Inventory.RemovePowerup(Player.Inventory.GetPowerup(PowerupType.Strength)!);
                var ironFeet = (PowerupBase)Player.Inventory.GetPowerup(PowerupType.IronFeet)!;
                GameActions.TickWorld(World, 35 * 60 - 128);
                ironFeet.DrawPowerupEffect.Should().BeFalse();

                // Even though RadSuit is lower enum and blinked off, customBlue must still render cleanly!
                Player.Inventory.TryGetBlendedPowerupColor(1f, 1f, out Color afterBlink, out float afterBlinkAlpha).Should().BeTrue();
                afterBlink.B.Should().Be(255);
                afterBlink.G.Should().Be(0);
                afterBlinkAlpha.Should().BeApproximately(0.25f, 0.002f);
            }
            finally
            {
                Player.Inventory.RemovePowerup(customBlue);
            }
        }

        [Fact(DisplayName = "DrawFullBright does not early-return on blinking LightAmp and HasLightAmp respects blink-off")]
        public void DrawFullBright_And_HasLightAmp_RespectBlinkOff()
        {
            AssertNoPowerups(Player);

            var infrared = GameActions.CreateEntity(World, "Infrared", Vec3D.Zero);
            World.PerformItemPickup(Player, infrared);
            Player.HasLightAmp().Should().BeTrue();
            Player.DrawFullBright().Should().BeTrue();

            // Advance Infrared to a blink-off tic (EffectTicks == 128 -> DrawPowerupEffect == false)
            GameActions.TickWorld(World, 35 * 120 - 128);
            var lightAmp = Player.Inventory.GetPowerup(PowerupType.LightAmp)!;
            lightAmp.DrawPowerupEffect.Should().BeFalse();
            Player.HasLightAmp().Should().BeFalse("LightAmp must respect blink-off in Palette mode and 3D HUD voxels");
            Player.DrawFullBright().Should().BeFalse();

            // While LightAmp is blinked off, a solid InvulnerabilitySphere must still grant DrawFullBright() == true!
            var invul = GameActions.CreateEntity(World, "InvulnerabilitySphere", Vec3D.Zero);
            World.PerformItemPickup(Player, invul);
            Player.DrawInvulnerableColorMap().Should().BeTrue();
            Player.DrawFullBright().Should().BeTrue("solid Invulnerability must not be masked by a blinking LightAmp");
        }

        [Fact(DisplayName = "PaletteUtil.GetPalette checks Strength and IronFeet independently")]
        public void PaletteUtil_ChecksStrengthAndIronFeetIndependently()
        {
            AssertNoPowerups(Player);
            double prevBerserk = World.Config.Game.BerserkIntensity.Value;
            double prevRad = World.Config.Game.RadSuitIntensity.Value;
            try
            {
                World.Config.Game.BerserkIntensity.Set(0.0);
                World.Config.Game.RadSuitIntensity.Set(1.0);

                var berserk = GameActions.CreateEntity(World, "Berserk", Vec3D.Zero);
                var radsuit = GameActions.CreateEntity(World, "Radsuit", Vec3D.Zero);
                World.PerformItemPickup(Player, berserk);
                World.PerformItemPickup(Player, radsuit);
                Player.BonusCount = 0;

                // Even with Berserk present (lower PowerupType enum) and intensity 0, RadSuit green palette must activate.
                PaletteUtil.GetPalette(World.Config, Player).Should().Be(PaletteIndex.Green);
            }
            finally
            {
                World.Config.Game.BerserkIntensity.Set(prevBerserk);
                World.Config.Game.RadSuitIntensity.Set(prevRad);
            }
        }

        [Fact(DisplayName = "PowerupModel save/load round-trip preserves custom colormaps, NoScreenBlink, and upgrades legacy saves")]
        public void PowerupModel_RoundTripAndLegacyUpgrade()
        {
            // 1. Round-trip GoldMap and Grayscale + NoScreenBlink via WorldModelSerializationContext (AOT JSON)
            var goldDef = CreateCustomPowerupDef(99010, "TestGoldVision", "PowerLightAmp", color: new PowerupColor("GoldMap"));
            var grayDef = CreateCustomPowerupDef(99011, "TestGrayFreeze", "PowerTimeFreezer",
                colormap: new PowerupColorMap(Color.FromInts(255, 255, 255, 255)), noScreenBlink: true);

            var goldOrig = new PowerupBase(Player, goldDef, PowerupType.LightAmp);
            var grayOrig = new PowerupBase(Player, grayDef, PowerupType.TimeFreezer);

            var worldModel = new WorldModel
            {
                Players =
                [
                    new PlayerModel
                    {
                        Inventory = new InventoryModel
                        {
                            Powerups = [goldOrig.ToPowerupModel(), grayOrig.ToPowerupModel()]
                        }
                    }
                ]
            };

            string json = JsonSerializer.Serialize(worldModel, WorldModelSerializationContext.Default.WorldModel);
            var deserialized = JsonSerializer.Deserialize(json, WorldModelSerializationContext.Default.WorldModel)!;
            deserialized.Players[0].Inventory.Powerups.Count.Should().Be(2);

            var goldRestored = new PowerupBase(Player, goldDef, deserialized.Players[0].Inventory.Powerups[0]);
            goldRestored.EffectType.Should().Be(PowerupEffectType.ColorMap);
            goldRestored.IsInverseColorMap.Should().BeFalse();
            goldRestored.ColorMapStart.Should().Be(Vec3F.Zero);
            goldRestored.ColorMapEnd.Should().Be(new Vec3F(1.5f, 0.75f, 0f));

            var grayRestored = new PowerupBase(Player, grayDef, deserialized.Players[0].Inventory.Powerups[1]);
            grayRestored.EffectType.Should().Be(PowerupEffectType.ColorMap);
            grayRestored.IsInverseColorMap.Should().BeFalse();
            grayRestored.ColorMapStart.Should().Be(Vec3F.Zero);
            grayRestored.ColorMapEnd.Should().Be(Vec3F.One);
            grayRestored.NoScreenBlink.Should().BeTrue();

            // 2. Legacy save without ColorMapStart/End fields:
            //    a) Vanilla InvulnerabilitySphere (EffectType=ColorMap, PowerInvulnerable has no own visual) -> IsInverseColorMap=true
            var invulDef = World.EntityManager.DefinitionComposer.GetByExactName("PowerInvulnerable")!;
            var legacyInvul = new PowerupBase(Player, invulDef, new PowerupModel
            {
                Name = "PowerInvulnerable",
                PowerupType = (int)PowerupType.Invulnerable,
                EffectType = (int)PowerupEffectType.ColorMap,
                Tics = 500,
                EffectTics = 500,
                DrawPowerupEffect = true,
                DrawEffectActive = true
            });
            legacyInvul.EffectType.Should().Be(PowerupEffectType.ColorMap);
            legacyInvul.IsInverseColorMap.Should().BeTrue();

            //    b) Legacy GoldMap saved as PowerupEffectType.Color -> upgrades to true GoldMap colormap
            var legacyGold = new PowerupBase(Player, goldDef, new PowerupModel
            {
                Name = goldDef.Name,
                PowerupType = (int)PowerupType.LightAmp,
                EffectType = (int)PowerupEffectType.Color,
                Tics = 500,
                EffectTics = 500,
                DrawPowerupEffect = true,
                DrawEffectActive = true
            });
            legacyGold.EffectType.Should().Be(PowerupEffectType.ColorMap);
            legacyGold.ColorMapEnd.Should().Be(new Vec3F(1.5f, 0.75f, 0f));

            //    c) Legacy 1.0,1.0,1.0 grayscale saved as PowerupEffectType.None -> upgrades to grayscale colormap + NoScreenBlink
            var legacyGray = new PowerupBase(Player, grayDef, new PowerupModel
            {
                Name = grayDef.Name,
                PowerupType = (int)PowerupType.TimeFreezer,
                EffectType = (int)PowerupEffectType.None,
                Tics = 500,
                EffectTics = 500,
                DrawPowerupEffect = true,
                DrawEffectActive = true
            });
            legacyGray.EffectType.Should().Be(PowerupEffectType.ColorMap);
            legacyGray.ColorMapEnd.Should().Be(Vec3F.One);
            legacyGray.NoScreenBlink.Should().BeTrue();
        }

        [Fact(DisplayName = "Image.GetGlTexturePixels preserves PNG partial alpha in Palette mode while keeping binary indexed patches")]
        public void Image_GetGlTexturePixels_PreservesPartialAlphaInPaletteMode()
        {
            // 1. HUD Graphics PNG with mixed opaque (255), partial-alpha (128), and transparent (0) pixels:
            uint opaqueRed = 0xFFFF0000u;
            uint semiGreen = 0x8000FF00u;
            uint transparent = 0x00000000u;
            var hudImg = new Image(
                [opaqueRed, semiGreen, transparent, semiGreen],
                new Dimension(2, 2),
                ImageType.PaletteWithArgb,
                Vec2I.Zero,
                ResourceNamespace.Graphics,
                indices: [176, 112, 0, 112]);

            uint[] hudPixels = hudImg.GetGlTexturePixels(indexedSupported: true);
            hudPixels.Should().Equal(opaqueRed, semiGreen, transparent, semiGreen);

            // 2. Binary-alpha HUD patch (no partial alpha): must still use AlphaFlag indexed colormap lookup
            var binaryHudImg = new Image(
                [opaqueRed, transparent],
                new Dimension(2, 1),
                ImageType.PaletteWithArgb,
                Vec2I.Zero,
                ResourceNamespace.Graphics,
                indices: [176, 0]);

            uint[] binaryPixels = binaryHudImg.GetGlTexturePixels(indexedSupported: true);
            (binaryPixels[0] >> 24).Should().Be(Image.AlphaFlag);
            ((binaryPixels[0] >> 16) & 0xFF).Should().Be(176);
            binaryPixels[1].Should().Be(0u);

            // 3. World Sprite PNG with both opaque core and soft-alpha edge:
            //    opaque pixel uses indexed AlphaFlag, partial-alpha pixel keeps true RGBA!
            var spriteImg = new Image(
                [opaqueRed, semiGreen, transparent],
                new Dimension(3, 1),
                ImageType.PaletteWithArgb,
                Vec2I.Zero,
                ResourceNamespace.Sprites,
                indices: [176, 112, 0]);

            uint[] spritePixels = spriteImg.GetGlTexturePixels(indexedSupported: true);
            (spritePixels[0] >> 24).Should().Be(Image.AlphaFlag);
            ((spritePixels[0] >> 16) & 0xFF).Should().Be(176);
            spritePixels[1].Should().Be(semiGreen);
            spritePixels[2].Should().Be(0u);
        }

        [Fact(DisplayName = "StatusBarConditionResolver.PowerupPercent uses custom powerup duration instead of hardcoded vanilla ticks")]
        public void StatusBarConditionResolver_PowerupPercent_UsesCustomDuration()
        {
            AssertNoPowerups(Player);

            // Custom 60-second (2100-tic) Invulnerable powerup (vanilla Invulnerable is 30s / 1050 tics)
            var customInvulDef = CreateCustomPowerupDef(99012, "TestLongInvul", "PowerInvulnerable", duration: -60);
            var powerup = new PowerupBase(Player, customInvulDef, PowerupType.Invulnerable);
            powerup.SetEffectTics(1050); // exactly 50% of 2100 tics (would be 100% under old hardcoded 1050)
            Player.Inventory.Powerups.Add(powerup);

            try
            {
                var resolver = new StatusBarConditionResolver(
                    new Dictionary<int, EntityDefinition>(),
                    new Dictionary<int, EntityDefinition>(),
                    new Dictionary<int, EntityDefinition>());
                var context = new StatusBarContext(World, Player, World.MapInfo, new StatusBarLayoutDef(), false, false, false, 60, null, false, true);

                var defGe50 = new StatusBarGraphicDef
                {
                    Conditions = [new StatusBarConditionDef { Condition = StatusBarConditionType.PowerupDurationPercentGe, Param = 50, Param2 = 0 }]
                };
                var defGe75 = new StatusBarGraphicDef
                {
                    Conditions = [new StatusBarConditionDef { Condition = StatusBarConditionType.PowerupDurationPercentGe, Param = 75, Param2 = 0 }]
                };

                resolver.Evaluate(context, defGe50).Should().BeTrue("1050 / 2100 tics is 50%");
                resolver.Evaluate(context, defGe75).Should().BeFalse("1050 / 2100 tics is 50%, not >= 75%");
            }
            finally
            {
                Player.Inventory.RemovePowerup(powerup);
            }
        }
    }
}
