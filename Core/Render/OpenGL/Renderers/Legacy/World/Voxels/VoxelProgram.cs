using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shader;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;

/// <summary>
/// Instanced 3D voxel shader program reusing Helion's exact Doom lighting, PLAYPAL/COLORMAP,
/// sector colormap/fog, OIT transparency, Spectre fuzz refraction, and reversed-Z depth pipelines.
/// </summary>
public class VoxelProgram : RenderProgramBase
{
    private readonly int m_fuzzFracLocation;
    private readonly int m_fuzzDivLocation;
    private readonly int m_maxDistanceLocation;
    private readonly int m_fadeDistanceLocation;
    private readonly int m_viewPosLocation;
    private readonly int m_fuzzTextureLocation;
    private readonly int m_opaqueTextureLocation;
    private readonly int m_renderFuzzLocation;
    private readonly int m_renderFuzzRefractionColorLocation;
    private readonly int m_colorClampLocation;
    private readonly string m_name;

    public VoxelProgram(string name) : base($"Voxel - {name}")
    {
        m_fuzzFracLocation = Uniforms.GetLocation("fuzzFrac");
        m_fuzzDivLocation = Uniforms.GetLocation("fuzzDiv");
        m_maxDistanceLocation = Uniforms.GetLocation("maxDistanceSquared");
        m_fadeDistanceLocation = Uniforms.GetLocation("fadeDistance");
        m_viewPosLocation = Uniforms.GetLocation("viewPos");
        m_renderFuzzLocation = Uniforms.GetLocation("renderFuzz");
        m_renderFuzzRefractionColorLocation = Uniforms.GetLocation("renderFuzzRefractionColor");
        m_fuzzTextureLocation = Uniforms.GetLocation("fuzzTexture");
        m_opaqueTextureLocation = Uniforms.GetLocation("opaqueTexture");
        m_colorClampLocation = Uniforms.GetLocation("colorClamp");
        m_name = name;
    }

    public void FuzzTexture(TextureUnit unit) => ProgramUniforms.Set(unit, m_fuzzTextureLocation);
    public void OpaqueTexture(TextureUnit unit) => ProgramUniforms.Set(unit, m_opaqueTextureLocation);
    public void FuzzFrac(float frac) => ProgramUniforms.Set(frac, m_fuzzFracLocation);
    public void FuzzDiv(float div) => ProgramUniforms.Set(div, m_fuzzDivLocation);
    public void MaxDistanceSquared(float value) => ProgramUniforms.Set(value, m_maxDistanceLocation);
    public void FadeDistance(float value) => ProgramUniforms.Set(value, m_fadeDistanceLocation);
    public void ViewPos(Vec3F pos) => ProgramUniforms.Set(pos, m_viewPosLocation);
    public void RenderFuzz(bool value) => ProgramUniforms.Set(value, m_renderFuzzLocation);
    public void RenderFuzzRefractionColor(bool value) => ProgramUniforms.Set(value, m_renderFuzzRefractionColorLocation);
    public void ColorClamp(float value) => ProgramUniforms.Set(value, m_colorClampLocation);

    public override RenderProgram Recreate()
    {
        Dispose();
        return new VoxelProgram(m_name);
    }

    protected override string VertexShader() => @"
        #version 330

        layout(location = 0) in vec3 localPos;
        layout(location = 1) in vec2 uv;
        layout(location = 2) in float faceShade;

        layout(location = 3) in vec3 instPos;
        layout(location = 4) in vec3 instPrevPos;
        layout(location = 5) in vec3 instRow0;
        layout(location = 6) in vec3 instRow1;
        layout(location = 7) in vec3 instRow2;
        layout(location = 8) in float surfaceOptions;
        layout(location = 9) in float renderOptions;

        flat out float lightLevelFrag;
        flat out float alphaFrag;
        flat out float fuzzFrag;
        flat out float colorMapTranslationFrag;
        flat out float boundTextureIndex;
        flat out vec3 sectorColorMapIndexFrag;
        flat out vec4 sectorFogColorFrag;
        flat out float fuzzDist;
        flat out float renderDistSquared;

        out vec2 uvFrag;
        out vec3 worldPosFrag;
        out float faceShadeFrag;
        out float dist2D;
        out float dist3D;

        uniform mat4 mvp;
        uniform mat4 mvpNoPitch;
        uniform vec3 viewPos;
        uniform float timeFrac;
        uniform int useSectorFog;
        uniform samplerBuffer sectorColormapTexture;
        uniform samplerBuffer sectorFogTexture;

        float distSquared(vec2 v1, vec2 v2) {
            vec2 delta = v1.xy - v2.xy;
            return (delta.x * delta.x) + (delta.y * delta.y);
        }

        void main()
        {
            int intOptions = floatBitsToInt(surfaceOptions);
            alphaFrag = (intOptions & 0xFF) / 255.0;
            fuzzFrag = (intOptions >> 8) & 1;
            lightLevelFrag = (intOptions >> 10) & 0xFF;
            colorMapTranslationFrag = (intOptions >> 18);

            intOptions = floatBitsToInt(renderOptions);
            int lightIndexInt = (intOptions >> 12) & 0xFFFFF;

            ${SectorColorMapVertexFunction}

            vec3 interpolatedPos = mix(instPrevPos, instPos, timeFrac);
            vec3 rotatedPos = vec3(
                dot(instRow0, localPos),
                dot(instRow1, localPos),
                dot(instRow2, localPos));
            vec3 worldPos = interpolatedPos + rotatedPos;
            worldPosFrag = worldPos;

            gl_Position = mvp * vec4(worldPos, 1.0);
            dist3D = gl_Position.${Depth};
            dist2D = (mvpNoPitch * vec4(worldPos, 1.0)).${Depth};
            fuzzDist = dist3D;
            renderDistSquared = distSquared(viewPos.xy, interpolatedPos.xy);

            uvFrag = uv;
            boundTextureIndex = 0.0;
            faceShadeFrag = faceShade;
        }
    "
    .Replace("${SectorColorMapVertexFunction}", SectorColorMap.VertexFunction("lightIndexInt", "sectorColorMapIndexFrag", "sectorFogColorFrag"))
    .Replace("${Depth}", ShaderVars.Depth);

    protected override string? FragmentShader() => @"
        #version 330

        in vec2 uvFrag;
        in vec3 worldPosFrag;
        in float faceShadeFrag;
        in float dist2D;
        in float dist3D;
        flat in float fuzzDist;
        flat in float renderDistSquared;
        flat in float lightLevelFrag;
        flat in float alphaFrag;
        flat in float fuzzFrag;
        flat in float colorMapTranslationFrag;
        flat in float boundTextureIndex;

        ${SectorColorMapFragVariables}

        ${OutFragColor}

        uniform int hasInvulnerability;
        uniform float fuzzFrac;
        uniform sampler2DArray boundTexture;
        uniform sampler2DArray brightmapTexture;
        uniform samplerBuffer colormapTexture;
        uniform float lightLevelMix;
        uniform int extraLight;
        uniform vec3 colorMix;
        uniform float distanceOffset;
        uniform float fuzzDiv;
        uniform int paletteIndex;
        uniform int colormapIndex;
        uniform int lightMode;
        uniform float gammaCorrection;
        uniform float maxDistanceSquared;
        uniform float fadeDistance;
        uniform float renderFuzz;
        uniform int renderFuzzRefractionColor;
        uniform ivec2 screenBounds;
        uniform float colorClamp;
        uniform int useSectorFog;

        ${SpotlightFragVariables}
        ${PowerupColormapFragVariables}
        ${OitVariables}
        ${FuzzFunction}

        void main()
        {
            ${LightLevelFragFunction}
            ${SectorColorMapFragFunction}
            ${FragColorFunction}
        }
    "
    .Replace("${LightLevelFragFunction}", LightLevel.SpotlightFragFunction)
    .Replace("${SpotlightFragVariables}", LightLevel.SpotlightFragVariables)
    .Replace("${PowerupColormapFragVariables}", FragFunction.PowerupColormapFragVariables)
    .Replace("${FuzzFunction}", FragFunction.FuzzFunction)
    .Replace("${FragColorFunction}", FragFunction.FragColorFunction(
        FragColorFunctionOptions.Fuzz | FragColorFunctionOptions.Alpha | FragColorFunctionOptions.Colormap,
        ColorMapFetchContext.Entity,
        GetOitOptions(),
        GetPostProcess()))
    .Replace("${SectorColorMapFragVariables}", SectorColorMap.FragVariables)
    .Replace("${SectorColorMapFragFunction}", SectorColorMap.FragFunction)
    .Replace("${OitVariables}", FragFunction.OitFragVariables(GetOitOptions()))
    .Replace("${OutFragColor}", GetOutFragColor());

    private string GetPostProcess()
    {
        string faceShadeCode = ShaderVars.PaletteColorMode
            ? string.Empty
            : "fragColor.rgb *= faceShadeFrag;\n";

        string clearAlpha = GetOitOptions() != OitOptions.None
            ? string.Empty
            : @"
            fragColor.a = mix(0.0, 1.0, float(fragColor.a > 0.5));
            if (fragColor.a <= 0.0)
                discard;
            ";

        string spotlightPost = GetOitOptions() == OitOptions.DirectBlend
            ? "\nfragColor.rgb *= (vec3(1.0) + spotlightColor * (spotlightAmount * 0.25));"
            : LightLevel.SpotlightPostProcess;

        return faceShadeCode + clearAlpha + @"
            float fade = (maxDistanceSquared - renderDistSquared) / fadeDistance;
            fragColor.a = mix(fragColor.a, fragColor.a * fade, float(renderDistSquared > maxDistanceSquared - fadeDistance));
        " + spotlightPost;
    }

    private OitOptions GetOitOptions()
    {
        if (this is VoxelTransparentProgram)
            return OitOptions.OitTransparentPass;
        if (this is VoxelCompositeProgram)
            return OitOptions.OitCompositePass;
        if (this is VoxelFuzzRefractionProgram)
            return OitOptions.OitFuzzRefractionPass;
        if (this is VoxelDirectBlendProgram)
            return OitOptions.DirectBlend;
        return OitOptions.None;
    }

    private string GetOutFragColor() =>
        GetOitOptions() == OitOptions.OitTransparentPass ? "" : "out vec4 fragColor;";
}

sealed class VoxelTransparentProgram : VoxelProgram
{
    public VoxelTransparentProgram() : base("OIT Transparent") { }

    public override RenderProgram Recreate()
    {
        Dispose();
        return new VoxelTransparentProgram();
    }
}

sealed class VoxelCompositeProgram : VoxelProgram
{
    public VoxelCompositeProgram() : base("OIT Composite") { }

    public override RenderProgram Recreate()
    {
        Dispose();
        return new VoxelCompositeProgram();
    }
}

sealed class VoxelFuzzRefractionProgram : VoxelProgram
{
    public VoxelFuzzRefractionProgram() : base("OIT Fuzz Refraction") { }

    public override RenderProgram Recreate()
    {
        Dispose();
        return new VoxelFuzzRefractionProgram();
    }
}

sealed class VoxelDirectBlendProgram : VoxelProgram
{
    public VoxelDirectBlendProgram() : base("Direct Blend") { }

    public override RenderProgram Recreate()
    {
        Dispose();
        return new VoxelDirectBlendProgram();
    }
}
