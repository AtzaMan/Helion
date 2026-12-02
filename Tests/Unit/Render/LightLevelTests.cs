using System;
using FluentAssertions;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Xunit;

namespace Helion.Tests.Unit.Render;

public class LightLevelTests
{
    [Fact]
    public void SpotlightUpdatesPaletteLightIndexAfterDeclaration()
    {
        string shader = LightLevel.SpotlightFragFunction;
        int declarationIndex = shader.IndexOf("int lightColorIndex = ", StringComparison.Ordinal);
        int spotlightUpdateIndex = shader.IndexOf(
            "lightColorIndex = min(lightColorIndex, int(lightColor));",
            StringComparison.Ordinal);

        declarationIndex.Should().BeGreaterThanOrEqualTo(0);
        spotlightUpdateIndex.Should().BeGreaterThan(declarationIndex);
    }

    [Fact]
    public void SpotlightAddsLightAfterColorMappingAndGamma()
    {
        string shader = FragFunction.FragColorFunction(
            FragColorFunctionOptions.None,
            postProcess: LightLevel.SpotlightPostProcess);
        int gammaIndex = shader.IndexOf(FragFunction.GammaCorrection(), StringComparison.Ordinal);
        int spotlightIndex = shader.IndexOf(LightLevel.SpotlightPostProcess.Trim(), StringComparison.Ordinal);

        gammaIndex.Should().BeGreaterThanOrEqualTo(0);
        spotlightIndex.Should().BeGreaterThan(gammaIndex);
    }
}
