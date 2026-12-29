using System;
using GlmSharp;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Shader;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Entities;

/// <summary>
/// Lean standalone shader for instanced, hardware-stenciled projected sprite silhouette shadows.
/// Uses Helion's existing GL_TEXTURE_2D_ARRAY sprite buckets with a single alpha fetch per pixel.
/// </summary>
public sealed class EntityShadowProgram : RenderProgram
{
    public const float ShadowLengthScale = 0.42f;
    public const float ShadowShearScale = 0.16f;
    public const float MaxFlightHeight = 256.0f;
    public const float FloorLift = 0.08f;
    public const float MinSectorLightFactor = 0.25f;
    public const float DistanceFadeFactor = 0.4375f; // 1.0 - 0.75^2: fades across outer 25% of max distance

    private readonly int m_mvpLocation;
    private readonly int m_viewRightNormalLocation;
    private readonly int m_viewPosLocation;
    private readonly int m_timeFracLocation;
    private readonly int m_maxDistanceSquaredLocation;
    private readonly int m_fadeDistanceLocation;
    private readonly int m_shadowAlphaLocation;
    private readonly int m_boundTextureLocation;

    public EntityShadowProgram() : base("Entity - Shadow")
    {
        m_mvpLocation = Uniforms.GetLocation("mvp");
        m_viewRightNormalLocation = Uniforms.GetLocation("viewRightNormal");
        m_viewPosLocation = Uniforms.GetLocation("viewPos");
        m_timeFracLocation = Uniforms.GetLocation("timeFrac");
        m_maxDistanceSquaredLocation = Uniforms.GetLocation("maxDistanceSquared");
        m_fadeDistanceLocation = Uniforms.GetLocation("fadeDistance");
        m_shadowAlphaLocation = Uniforms.GetLocation("shadowAlpha");
        m_boundTextureLocation = Uniforms.GetLocation("boundTexture");
    }

    public void Mvp(mat4 mat) => ProgramUniforms.Set(mat, m_mvpLocation);
    public void ViewRightNormal(Vec2F viewRightNormal) => ProgramUniforms.Set(viewRightNormal, m_viewRightNormalLocation);
    public void ViewPos(Vec3F viewPos) => ProgramUniforms.Set(viewPos, m_viewPosLocation);
    public void TimeFrac(float timeFrac) => ProgramUniforms.Set(timeFrac, m_timeFracLocation);
    public void MaxDistanceSquared(float value) => ProgramUniforms.Set(value, m_maxDistanceSquaredLocation);
    public void FadeDistance(float value) => ProgramUniforms.Set(value, m_fadeDistanceLocation);
    public void ShadowAlpha(float value) => ProgramUniforms.Set(value, m_shadowAlphaLocation);
    public void BoundTexture(TextureUnit unit) => ProgramUniforms.Set(unit, m_boundTextureLocation);

    public override RenderProgram Recreate()
    {
        Dispose();
        return new EntityShadowProgram();
    }

    /// <summary>
    /// Pure C# mirror of the vertex shader's projected floor-shadow quad and alpha calculation
    /// for deterministic unit testing without an OpenGL context.
    /// </summary>
    public static void ComputeShadowQuad(
        in Vec3F pos,
        in Vec3F prevPos,
        float curFloorZ,
        float prevFloorZ,
        float timeFrac,
        in Vec2F viewRightNormal,
        in Vec2F viewPosXY,
        float offsetXY,
        float offsetZ,
        float worldWidth,
        float worldHeight,
        float baseAlpha,
        float shadowAlpha,
        int lightLevel,
        float maxDistanceSquared,
        out Vec3F footLeft,
        out Vec3F footRight,
        out Vec3F headLeft,
        out Vec3F headRight,
        out float finalAlpha)
    {
        float interpX = prevPos.X + (pos.X - prevPos.X) * timeFrac;
        float interpY = prevPos.Y + (pos.Y - prevPos.Y) * timeFrac;
        float interpZ = prevPos.Z + (pos.Z - prevPos.Z) * timeFrac;
        float interpFloorZ = prevFloorZ + (curFloorZ - prevFloorZ) * timeFrac;

        float dx = interpX - viewPosXY.X;
        float dy = interpY - viewPosXY.Y;
        float distSq = dx * dx + dy * dy;

        float fadeDist = MathF.Max(1e-4f, maxDistanceSquared * DistanceFadeFactor);
        float distFade = Math.Clamp((maxDistanceSquared - distSq) / fadeDist, 0.0f, 1.0f);

        float heightAboveFloor = MathF.Max(0.0f, interpZ - interpFloorZ);
        float heightFade = 1.0f - Math.Clamp(heightAboveFloor / MaxFlightHeight, 0.0f, 1.0f);
        float lightFactor = Math.Clamp(MinSectorLightFactor + (1.0f - MinSectorLightFactor) * (lightLevel / 255.0f), MinSectorLightFactor, 1.0f);
        finalAlpha = shadowAlpha * baseAlpha * heightFade * distFade * lightFactor;

        Vec2F right = viewRightNormal;
        Vec2F forward = new(-right.Y, right.X);
        Vec2F shadowDir = new(
            forward.X * ShadowLengthScale + right.X * ShadowShearScale,
            forward.Y * ShadowLengthScale + right.Y * ShadowShearScale);

        float z = interpFloorZ + FloorLift;
        float footVert = Math.Clamp(heightAboveFloor + offsetZ, 0.0f, MaxFlightHeight);
        float headVert = Math.Clamp(heightAboveFloor + offsetZ + worldHeight, 0.0f, MaxFlightHeight);

        float baseLeftX = interpX - right.X * offsetXY;
        float baseLeftY = interpY - right.Y * offsetXY;
        float baseRightX = baseLeftX + right.X * worldWidth;
        float baseRightY = baseLeftY + right.Y * worldWidth;

        footLeft = new(baseLeftX + shadowDir.X * footVert, baseLeftY + shadowDir.Y * footVert, z);
        footRight = new(baseRightX + shadowDir.X * footVert, baseRightY + shadowDir.Y * footVert, z);
        headLeft = new(baseLeftX + shadowDir.X * headVert, baseLeftY + shadowDir.Y * headVert, z);
        headRight = new(baseRightX + shadowDir.X * headVert, baseRightY + shadowDir.Y * headVert, z);
    }

    protected override string VertexShader() => @"
        #version 330

        layout(location = 0) in vec3 pos;
        layout(location = 1) in vec3 prevPos;
        layout(location = 2) in vec2 floorZ;
        layout(location = 3) in float offsetXYZ;
        layout(location = 4) in float textureInfo;
        layout(location = 5) in float arrayIndex;
        layout(location = 6) in vec2 scale;
        layout(location = 7) in float shadowOptions;

        out vec2 uvFrag;
        flat out float boundTextureIndex;
        flat out float shadowAlphaFrag;

        uniform mat4 mvp;
        uniform vec2 viewRightNormal;
        uniform vec3 viewPos;
        uniform float timeFrac;
        uniform float maxDistanceSquared;
        uniform float fadeDistance;
        uniform float shadowAlpha;
        uniform float textureUpscaleFactor;
        uniform sampler2DArray boundTexture;

        const float ShadowLengthScale = 0.42;
        const float ShadowShearScale = 0.16;
        const float MaxFlightHeight = 256.0;
        const float FloorLift = 0.08;
        const float MinSectorLightFactor = 0.25;

        void main()
        {
            vec3 interpolatedPos = mix(prevPos, pos, timeFrac);
            float interpFloorZ = mix(floorZ.y, floorZ.x, timeFrac);

            vec2 toEntity = interpolatedPos.xy - viewPos.xy;
            float distSq = dot(toEntity, toEntity);
            if (distSq >= maxDistanceSquared) {
                gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
                shadowAlphaFrag = 0.0;
                uvFrag = vec2(0.0);
                boundTextureIndex = 0.0;
                return;
            }

            int opts = floatBitsToInt(shadowOptions);
            float baseAlpha = float(opts & 0xFF) / 255.0;
            int flipU = (opts >> 8) & 1;
            int flipV = (opts >> 9) & 1;
            float lightLevel = float((opts >> 10) & 0xFF);

            float heightAboveFloor = max(0.0, interpolatedPos.z - interpFloorZ);
            float heightFade = 1.0 - clamp(heightAboveFloor / MaxFlightHeight, 0.0, 1.0);
            float distFade = clamp((maxDistanceSquared - distSq) / max(fadeDistance, 0.0001), 0.0, 1.0);
            float lightFactor = clamp(MinSectorLightFactor + (1.0 - MinSectorLightFactor) * (lightLevel / 255.0), MinSectorLightFactor, 1.0);
            float finalAlpha = shadowAlpha * baseAlpha * heightFade * distFade * lightFactor;

            if (finalAlpha <= 0.004) {
                gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
                shadowAlphaFrag = 0.0;
                uvFrag = vec2(0.0);
                boundTextureIndex = 0.0;
                return;
            }

            int intOffset = floatBitsToInt(offsetXYZ);
            float offsetXYOption = float((intOffset >> 16) & 0x3FFF);
            float offsetZ = float(intOffset & 0x3FFF);
            float offsetXYSign = float(((intOffset >> 31) & 1) > 0);
            float offsetZSign = float(((intOffset >> 30) & 1) > 0);
            offsetXYOption = mix(offsetXYOption, -offsetXYOption, offsetXYSign) * scale.x;
            offsetZ = mix(offsetZ, -offsetZ, offsetZSign) * scale.y;

            int intTex = floatBitsToInt(textureInfo);
            ivec2 textureDim = ivec2((intTex >> 16) & 0xFFFF, intTex & 0xFFFF);
            ivec2 boundTextureSize = textureSize(boundTexture, 0).xy;
            vec2 logicalBoundSize = vec2(boundTextureSize) / max(textureUpscaleFactor, 1.0);
            float calcU = textureDim.x / logicalBoundSize.x;
            float calcV = textureDim.y / logicalBoundSize.y;

            float worldWidth = textureDim.x * scale.x;
            float worldHeight = textureDim.y * scale.y;

            float xSelect = float(gl_VertexID & 1);
            float ySelect = float(gl_VertexID >> 1);

            vec2 forward2D = vec2(-viewRightNormal.y, viewRightNormal.x);
            vec2 shadowDir = forward2D * ShadowLengthScale + viewRightNormal * ShadowShearScale;

            float vertHeight = clamp(heightAboveFloor + offsetZ + worldHeight * ySelect, 0.0, MaxFlightHeight);
            vec2 cornerXY = interpolatedPos.xy
                + viewRightNormal * (worldWidth * xSelect - offsetXYOption)
                + shadowDir * vertHeight;

            gl_Position = mvp * vec4(cornerXY, interpFloorZ + FloorLift, 1.0);

            float leftU = mix(0.0, calcU, float(flipU));
            float rightU = mix(calcU, 0.0, float(flipU));
            float bottomV = mix(calcV, 0.0, float(flipV));
            float topV = mix(0.0, calcV, float(flipV));
            uvFrag = vec2(mix(leftU, rightU, xSelect), mix(bottomV, topV, ySelect));
            boundTextureIndex = arrayIndex;
            shadowAlphaFrag = finalAlpha;
        }
    ";

    protected override string FragmentShader() => @"
        #version 330

        in vec2 uvFrag;
        flat in float boundTextureIndex;
        flat in float shadowAlphaFrag;

        out vec4 fragColor;

        uniform sampler2DArray boundTexture;

        void main()
        {
            if (texture(boundTexture, vec3(uvFrag, boundTextureIndex)).a <= 0.5)
                discard;
            fragColor = vec4(0.0, 0.0, 0.0, shadowAlphaFrag);
        }
    ";
}
