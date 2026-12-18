using System;
using FluentAssertions;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Xunit;

namespace Helion.Tests.Unit.Render;

[Collection("GameActions")]
public class LightLevelTests
{
    [Fact]
    public void SpotlightPaletteModeUpdatesLightIndexAndTintsMultiplicativelyBeforeGamma()
    {
        bool previousMode = ShaderVars.PaletteColorMode;
        try
        {
            ShaderVars.PaletteColorMode = true;

            string lightShader = LightLevel.SpotlightFragFunction;
            int declarationIndex = lightShader.IndexOf("int lightColorIndex = ", StringComparison.Ordinal);
            int spotlightUpdateIndex = lightShader.IndexOf(
                "int boostedLightColorIndex = min(lightColorIndex, int(boostedLightColor));",
                StringComparison.Ordinal);

            declarationIndex.Should().BeGreaterThanOrEqualTo(0);
            spotlightUpdateIndex.Should().BeGreaterThan(declarationIndex);
            lightShader.Should().Contain("hasInvulnerability == 0");
            lightShader.Should().Contain("spotlightPaletteTint");

            string fragShader = FragFunction.FragColorFunction(
                FragColorFunctionOptions.Colormap | FragColorFunctionOptions.Spotlight);
            int tintIndex = fragShader.IndexOf("fragColor.rgb *= spotlightPaletteTint;", StringComparison.Ordinal);
            int gammaIndex = fragShader.IndexOf(FragFunction.GammaCorrection(), StringComparison.Ordinal);

            tintIndex.Should().BeGreaterThanOrEqualTo(0);
            gammaIndex.Should().BeGreaterThan(tintIndex);
            fragShader.Should().NotContain("fragColor.rgb += spotlightColor");
        }
        finally
        {
            ShaderVars.PaletteColorMode = previousMode;
        }
    }

    [Fact]
    public void SpotlightTrueColorModeModulatesAlbedoPreGammaWithoutAdditiveWash()
    {
        bool previousMode = ShaderVars.PaletteColorMode;
        try
        {
            ShaderVars.PaletteColorMode = false;

            string lightShader = LightLevel.SpotlightFragFunction;
            lightShader.Should().Contain("vec3 spotlightLight = vec3(0.0);");
            lightShader.Should().Contain("spotlightLight = spotlightColor * spotlightAmount;");
            lightShader.Should().NotContain("lightColor = max(0.0, lightColor -",
                "TrueColor spotlights must preserve ambient sector lightLevel and apply colored spotlightLight multiplicatively");

            string wallFrag = FragFunction.FragColorFunction(
                FragColorFunctionOptions.Brightmaps | FragColorFunctionOptions.Spotlight);
            int blendIndex = wallFrag.IndexOf("vec3(lightLevel) + spotlightLight", StringComparison.Ordinal);
            int gammaIndex = wallFrag.IndexOf(FragFunction.GammaCorrection(), StringComparison.Ordinal);

            blendIndex.Should().BeGreaterThanOrEqualTo(0);
            gammaIndex.Should().BeGreaterThan(blendIndex);
            wallFrag.Should().NotContain("fragColor.rgb += spotlightColor");

            string voxelFrag = FragFunction.FragColorFunction(FragColorFunctionOptions.Spotlight);
            voxelFrag.Should().Contain("fragColor.rgb *= clamp(vec3(lightLevel) + spotlightLight, vec3(0.0), vec3(1.0));");

            string floodFillFrag = FragFunction.FragColorFunction(FragColorFunctionOptions.Brightmaps);
            floodFillFrag.Should().NotContain("spotlightLight");
            floodFillFrag.Should().NotContain("spotlightPaletteTint");
        }
        finally
        {
            ShaderVars.PaletteColorMode = previousMode;
        }
    }
}
