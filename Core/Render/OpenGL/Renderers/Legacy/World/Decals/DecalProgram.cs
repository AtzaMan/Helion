using GlmSharp;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shader;
using Helion.Util;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Decals;

/// <summary>
/// Compact OpenGL shader for wall-clipped ZDoom DECALDEF decals supporting shaded alpha-mask decals
/// (blood splatters, scorch marks, cracks, saw slashes), translucent/additive decals, and Doom sector lighting.
/// </summary>
public sealed class DecalProgram : RenderProgram
{
    private readonly int m_mvpLocation;
    private readonly int m_mvpNoPitchLocation;
    private readonly int m_boundTextureLocation;
    private readonly int m_gammaCorrectionLocation;
    private readonly int m_colorMixLocation;
    private readonly int m_extraLightLocation;
    private readonly int m_lightLevelMixLocation;
    private readonly int m_hasInvulnerabilityLocation;

    public DecalProgram() : base("Wall Decals")
    {
        m_mvpLocation = Uniforms.GetLocation("mvp");
        m_mvpNoPitchLocation = Uniforms.GetLocation("mvpNoPitch");
        m_boundTextureLocation = Uniforms.GetLocation("boundTexture");
        m_gammaCorrectionLocation = Uniforms.GetLocation("gammaCorrection");
        m_colorMixLocation = Uniforms.GetLocation("colorMix");
        m_extraLightLocation = Uniforms.GetLocation("extraLight");
        m_lightLevelMixLocation = Uniforms.GetLocation("lightLevelMix");
        m_hasInvulnerabilityLocation = Uniforms.GetLocation("hasInvulnerability");
    }

    public void Mvp(mat4 mat) => ProgramUniforms.Set(mat, m_mvpLocation);
    public void MvpNoPitch(mat4 mat) => ProgramUniforms.Set(mat, m_mvpNoPitchLocation);
    public void BoundTexture(TextureUnit unit) => ProgramUniforms.Set(unit, m_boundTextureLocation);
    public void GammaCorrection(float value) => ProgramUniforms.Set(value, m_gammaCorrectionLocation);
    public void ColorMix(Vec3F mix) => ProgramUniforms.Set(mix, m_colorMixLocation);
    public void ExtraLight(int value) => ProgramUniforms.Set(value, m_extraLightLocation);
    public void LightLevelMix(float value) => ProgramUniforms.Set(value, m_lightLevelMixLocation);
    public void HasInvulnerability(bool value) => ProgramUniforms.Set(value, m_hasInvulnerabilityLocation);

    public override RenderProgram Recreate()
    {
        Dispose();
        return new DecalProgram();
    }

    protected override string VertexShader() => BuildVertexShader();

    public static string BuildVertexShader() => $@"
        #version 330

        layout(location = 0) in vec3 pos;
        layout(location = 1) in vec2 uv;
        layout(location = 2) in vec4 color;
        layout(location = 3) in vec2 lightAndMode; // x = sector light [0..255] or 256 for fullbright, y = isShaded (0 or 1)

        out vec2 uvFrag;
        out vec4 colorFrag;
        flat out float lightFrag;
        flat out float isShadedFrag;
        out float dist2D;

        uniform mat4 mvp;
        uniform mat4 mvpNoPitch;

        void main()
        {{
            vec4 pos4 = vec4(pos, 1.0);
            gl_Position = mvp * pos4;
            dist2D = (mvpNoPitch * pos4).{ShaderVars.Depth};
            uvFrag = uv;
            colorFrag = color;
            lightFrag = lightAndMode.x;
            isShadedFrag = lightAndMode.y;
        }}
    ";

    protected override string FragmentShader() => BuildFragmentShader();

    public static string BuildFragmentShader() => $@"
        #version 330

        in vec2 uvFrag;
        in vec4 colorFrag;
        flat in float lightFrag;
        flat in float isShadedFrag;
        in float dist2D;

        out vec4 fragColor;

        uniform sampler2D boundTexture;
        uniform float gammaCorrection;
        uniform vec3 colorMix;
        uniform int extraLight;
        uniform float lightLevelMix;
        uniform int hasInvulnerability;

        void main()
        {{
            vec4 tex = texture(boundTexture, uvFrag);
            vec4 outCol;
            if (isShadedFrag > 0.5)
            {{
                // ZDoom shaded decal: use alpha if semi-transparent, otherwise grayscale luminance as mask
                float lum = dot(tex.rgb, vec3(0.299, 0.587, 0.114));
                float mask = (tex.a < 0.99) ? tex.a : lum;
                float a = mask * colorFrag.a;
                if (a <= 0.004)
                    discard;
                outCol = vec4(colorFrag.rgb, a);
            }}
            else
            {{
                float a = tex.a * colorFrag.a;
                if (a <= 0.004)
                    discard;
                outCol = vec4(tex.rgb * colorFrag.rgb, a);
            }}

            float effLight;
            if (lightFrag > 255.5)
            {{
                effLight = 1.0;
            }}
            else
            {{
                // Match Helion's Doom distance lighting ramp (LightLevel.FragFunction)
                const int colorMaps = 32;
                int lightNum = int(lightFrag / 8.0);
                int startMap = (30 - lightNum) * 2;
                float lightIndex = min(2560.0 / max(abs(dist2D), 1.0), {Constants.LightBuffer.LightLevelsIndexMax}.0);
                float lightColor = clamp((startMap - lightIndex / 2.0) - float(extraLight), 0.0, 31.0);
                effLight = float(colorMaps - lightColor) / float(colorMaps);
                effLight = mix(clamp(effLight, 0.0, 1.0), 1.0, lightLevelMix);
                effLight = mix(effLight, 1.0, float(hasInvulnerability != 0));
            }}

            outCol.rgb *= effLight * colorMix;
            outCol.rgb = clamp(outCol.rgb + vec3(gammaCorrection), 0.0, 1.0);
            fragColor = outCol;
        }}
    ";
}
