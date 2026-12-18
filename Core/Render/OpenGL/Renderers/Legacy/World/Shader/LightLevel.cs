using Helion.Util;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Shader;

public enum LightLevelOptions
{
    Default = 0,
    NoDist
}

public enum VertexLightBufferOptions
{
    Default = 0,
    LightLevelAdd
}

public static class LightLevel
{
    public static string VertexVariables(LightLevelOptions options) =>
        $"flat out float lightLevelFrag;{((options & LightLevelOptions.NoDist) != 0 ? "" : "out float dist2D;")}uniform mat4 mvpNoPitch;uniform float distanceOffset;";

    public static string VertexLightBufferVariables => "uniform usamplerBuffer sectorLightTexture;";

    public static string VertexLightBuffer(VertexLightBufferOptions options) =>
@"int texBufferIndex = int(lightLevelBufferIndex);
float lightLevelBufferValue = float(texelFetch(sectorLightTexture, texBufferIndex).r);
lightLevelFrag = clamp(lightLevelBufferValue" + ((options & VertexLightBufferOptions.LightLevelAdd) != 0 ? 
        " + vertexLightLevelFrag + lightLevelAddValue * (1 - sectorFogColorFrag.a) " : " + vertexLightLevelFrag") + ", 0.0, 256.0);";

    public static string VertexDist(string posVariable) => $"dist2D = (mvpNoPitch * {posVariable}).{ShaderVars.Depth};";

    public static string FragVariables(LightLevelOptions options) =>
$"flat in float lightLevelFrag;{((options & LightLevelOptions.NoDist) != 0 ? "" : "in float dist2D;")}uniform float lightLevelMix;uniform int extraLight;uniform float distanceOffset;uniform samplerBuffer colormapTexture;uniform int lightMode;uniform float gammaCorrection;";

    public static string SpotlightFragVariables =>
        "uniform int spotlightActive;uniform vec3 spotlightPosition;uniform vec3 spotlightDirection;uniform float spotlightRange;uniform float spotlightInnerCos;uniform float spotlightOuterCos;uniform vec3 spotlightColor;" +
        "uniform int pointLightCount;uniform vec4 pointLightPosRadius[32];uniform vec4 pointLightColor[32];";

    // Light projection calculation is: (projection >> LIGHTSCALESHIFT) / distance
    // 160 * 65536 / 4096 / distance
    // 160 = (projection) half screen width (320).
    // 65536 = fixed point
    // 4096 = LIGHTSCALESHIFT.
    // 160 * 65536 / 4096 = 2560

    // 47 = MAXLIGHTSCALE - 1
    // startmap from R_ExecuteSetViewSize in r_main
    public static string FragFunction =>
$@"
const int colorMaps = 32;
float lightLevel = lightLevelFrag;
int lightNum = int(lightLevel / 8);
int startMap = (30 - lightNum) * 2;
float lightIndex = min(2560 / abs(dist2D), {Constants.LightBuffer.LightLevelsIndexMax});
float lightColor = clamp((startMap - lightIndex / 2) - extraLight, 0, 31);
// Directly set the index when extraLight < 0 to the absolute value
int lightColorIndex = int(mix(lightColor, {ShaderUniforms.ExtraLightFixedIndex} + extraLight, float(extraLight < -{Constants.LightBuffer.LightLevelsIndexMax})));
"
+ (ShaderVars.PaletteColorMode ? "" :
@"
float useLightIndex = lightColor;
useLightIndex = mix(lightColorIndex, lightColor, lightMode);
lightLevel = float(colorMaps - useLightIndex) / colorMaps;
lightLevel = mix(clamp(lightLevel, 0.0, 1.0), 1.0, lightLevelMix);
lightLevel = mix(lightLevel, 1, hasInvulnerability);"
);

    public static string SpotlightFragFunction => FragFunction
    .Replace(
        "float lightColor = clamp((startMap - lightIndex / 2) - extraLight, 0, 31);",
        @"float lightColor = clamp((startMap - lightIndex / 2) - extraLight, 0, 31);
float spotlightAmount = 0.0;
" + (ShaderVars.PaletteColorMode ? "vec3 spotlightPaletteTint = vec3(1.0);\nvec3 dynLightAccum = vec3(0.0);" : "vec3 spotlightLight = vec3(0.0);") + @"
if (spotlightActive != 0) {
    vec3 toFragment = worldPosFrag - spotlightPosition;
    float distanceToLight = length(toFragment);
    float effectiveRange = spotlightRange * 2.0;
    if (distanceToLight > 0.001 && distanceToLight < effectiveRange) {
        float coneDot = dot(spotlightDirection, toFragment / distanceToLight);
        float cone = smoothstep(spotlightOuterCos, spotlightInnerCos, coneDot);
        float attenuation = 1.0 - (distanceToLight / effectiveRange);
        spotlightAmount = cone * attenuation;"
        + (ShaderVars.PaletteColorMode ? "\n        dynLightAccum += spotlightColor * spotlightAmount;" : "\n        spotlightLight = spotlightColor * spotlightAmount;") + @"
    }
}
if (pointLightCount > 0) {
    for (int pli = 0; pli < pointLightCount; pli++) {
        vec4 plpr = pointLightPosRadius[pli];
        vec3 plDiff = worldPosFrag - plpr.xyz;
        float plDistSq = dot(plDiff, plDiff);
        float plRad = plpr.w;
        if (plDistSq < plRad * plRad) {
            float plAtten = 1.0 - (sqrt(plDistSq) / plRad);
            plAtten = plAtten * plAtten * 0.85;
            vec4 plc = pointLightColor[pli];"
            + (ShaderVars.PaletteColorMode ? "\n            dynLightAccum += plc.rgb * (plAtten * plc.a);" : "\n            spotlightLight += plc.rgb * (plAtten * plc.a);") + @"
        }
    }
}")
    .Replace(
        $"int lightColorIndex = int(mix(lightColor, {ShaderUniforms.ExtraLightFixedIndex} + extraLight, float(extraLight < -{Constants.LightBuffer.LightLevelsIndexMax})));",
        $@"int lightColorIndex = int(mix(lightColor, {ShaderUniforms.ExtraLightFixedIndex} + extraLight, float(extraLight < -{Constants.LightBuffer.LightLevelsIndexMax})));"
        + (ShaderVars.PaletteColorMode ? @"
if (hasInvulnerability == 0 && lightColorIndex >= 0 && lightColorIndex < colorMaps) {
    float dynMax = max(dynLightAccum.r, max(dynLightAccum.g, dynLightAccum.b));
    float dynMin = min(dynLightAccum.r, min(dynLightAccum.g, dynLightAccum.b));
    if (dynMax > 0.001) {
        // Palette rendering consumes the colormap index instead of lightLevel.
        float boostedLightColor = max(0.0, lightColor - (31.0 * min(1.0, dynMax)));
        int boostedLightColorIndex = min(lightColorIndex, int(boostedLightColor));
        if (boostedLightColorIndex < lightColorIndex) {
            float ambientLevel = clamp(float(colorMaps - lightColorIndex) / float(colorMaps), 0.0, 1.0);
            float litLevel = clamp(float(colorMaps - boostedLightColorIndex) / float(colorMaps), 0.001, 1.0);
            float addedLevel = max(0.0, litLevel - ambientLevel);
            vec3 posDyn = max(dynLightAccum, vec3(0.0));
            spotlightPaletteTint = clamp((vec3(ambientLevel) + (posDyn / dynMax) * addedLevel) / litLevel, 0.0, 1.0);
        }
        lightColor = boostedLightColor;
        lightColorIndex = boostedLightColorIndex;
    } else if (dynMin < -0.001) {
        float darkLightColor = min(31.0, lightColor + (31.0 * min(1.0, -dynMin)));
        lightColor = darkLightColor;
        lightColorIndex = max(lightColorIndex, int(darkLightColor));
    }
}" : ""));
}
