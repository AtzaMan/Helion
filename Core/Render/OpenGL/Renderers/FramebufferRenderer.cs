using GlmSharp;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Render.OpenGL.Buffer.Array.Vertex;
using Helion.Render.OpenGL.Framebuffer;
using Helion.Render.OpenGL.Shader;
using Helion.Render.OpenGL.Vertex;
using Helion.Window;
using OpenTK.Graphics.OpenGL;
using System;

namespace Helion.Render.OpenGL.Renderers;

public readonly struct FramebufferVertex(Vec2F pos, Vec2F uv)
{
    [VertexAttribute]
    public readonly Vec2F Pos = pos;

    [VertexAttribute]
    public readonly Vec2F UV = uv;
}

public class FramebufferProgram : RenderProgram
{
    private readonly int m_boundTextureLocation;
    private readonly int m_mvpLocation;
    private readonly int m_hdrExpandLocation;
    private readonly int m_hdrHighlightBoostLocation;
    private readonly int m_hdrMaxRatioLocation;

    public FramebufferProgram() : base("Framebuffer")
    {
        m_boundTextureLocation = Uniforms.GetLocation("boundTexture");
        m_mvpLocation = Uniforms.GetLocation("mvp");
        m_hdrExpandLocation = Uniforms.GetLocation("hdrExpand");
        m_hdrHighlightBoostLocation = Uniforms.GetLocation("hdrHighlightBoost");
        m_hdrMaxRatioLocation = Uniforms.GetLocation("hdrMaxRatio");
    }

    public void BoundTexture(TextureUnit unit) => ProgramUniforms.Set(unit, m_boundTextureLocation);
    public void Mvp(mat4 mvp) => ProgramUniforms.Set(mvp, m_mvpLocation);
    public void HdrExpand(int enable) => ProgramUniforms.Set(enable, m_hdrExpandLocation);
    public void HdrHighlightBoost(float boost) => ProgramUniforms.Set(boost, m_hdrHighlightBoostLocation);
    public void HdrMaxRatio(float maxRatio) => ProgramUniforms.Set(maxRatio, m_hdrMaxRatioLocation);

    public override RenderProgram Recreate()
    {
        Dispose();
        return new FramebufferProgram();
    }

    protected override string VertexShader() => @"
        #version 330

        layout(location = 0) in vec2 pos;
        layout(location = 1) in vec2 uv;

        out vec2 uvFrag;

        uniform mat4 mvp;

        void main()
        {
            uvFrag = uv;

            gl_Position = mvp * vec4(pos, 0, 1);
        }
    ";

    protected override string FragmentShader() => @"
        #version 330

        in vec2 uvFrag;

        out vec4 fragColor;

        uniform sampler2D boundTexture;
        uniform int hdrExpand;
        uniform float hdrHighlightBoost;
        uniform float hdrMaxRatio;

        float extendedSrgbToLinear(float c)
        {
            if (c <= 0.0) return 0.0;
            if (c <= 0.04045) return c / 12.92;
            return pow((c + 0.055) / 1.055, 2.4);
        }

        float linearToExtendedSrgb(float c)
        {
            if (c <= 0.0) return 0.0;
            if (c <= 0.0031308) return c * 12.92;
            return 1.055 * pow(c, 1.0 / 2.4) - 0.055;
        }

        void main()
        {
            vec4 src = texture(boundTexture, uvFrag.st);
            if (hdrExpand == 0 || hdrHighlightBoost <= 0.001 || hdrMaxRatio <= 1.01)
            {
                fragColor = vec4(max(src.rgb, vec3(0.0)), 1.0);
                return;
            }

            vec3 lin = vec3(
                extendedSrgbToLinear(src.r),
                extendedSrgbToLinear(src.g),
                extendedSrgbToLinear(src.b));

            float peak = max(lin.r, max(lin.g, lin.b));
            float luma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
            float metric = 0.65 * peak + 0.35 * luma;

            const float knee = 0.65;
            if (metric > knee)
            {
                float t = clamp((metric - knee) / (1.0 - knee), 0.0, 1.0);
                float smoothT = t * t * (3.0 - 2.0 * t);
                float curve = smoothT * sqrt(smoothT);
                float maxScale = 1.0 + (hdrMaxRatio - 1.0) * hdrHighlightBoost;
                float scale = 1.0 + (maxScale - 1.0) * curve;
                lin *= scale;
            }

            fragColor = vec4(
                linearToExtendedSrgb(lin.r),
                linearToExtendedSrgb(lin.g),
                linearToExtendedSrgb(lin.b),
                1.0);
        }
    ";
}

/// <summary>
/// Final presentation shader writing Helion's offscreen main framebuffer into a Windows DXGI
/// Flip-Model interop surface (performing Y-flip for Direct3D top-down orientation and, when HDR
/// is active, decoding extended sRGB into linear Windows scRGB where 1.0 = 80 nits).
/// </summary>
public class HdrPresentProgram : RenderProgram
{
    private readonly int m_boundTextureLocation;
    private readonly int m_isHdrLocation;
    private readonly int m_paperWhiteScaleLocation;
    private readonly int m_peakLinearLocation;

    public HdrPresentProgram() : base("HdrPresent")
    {
        m_boundTextureLocation = Uniforms.GetLocation("boundTexture");
        m_isHdrLocation = Uniforms.GetLocation("isHdr");
        m_paperWhiteScaleLocation = Uniforms.GetLocation("paperWhiteScale");
        m_peakLinearLocation = Uniforms.GetLocation("peakLinear");
    }

    public void BoundTexture(TextureUnit unit) => ProgramUniforms.Set(unit, m_boundTextureLocation);
    public void IsHdr(int enable) => ProgramUniforms.Set(enable, m_isHdrLocation);
    public void PaperWhiteScale(float scale) => ProgramUniforms.Set(scale, m_paperWhiteScaleLocation);
    public void PeakLinear(float peak) => ProgramUniforms.Set(peak, m_peakLinearLocation);

    public override RenderProgram Recreate()
    {
        Dispose();
        return new HdrPresentProgram();
    }

    protected override string VertexShader() => @"
        #version 330

        layout(location = 0) in vec2 pos;
        layout(location = 1) in vec2 uv;

        out vec2 uvFrag;

        void main()
        {
            // Flip Y when presenting OpenGL's bottom-up framebuffer into a top-down D3D11 DXGI texture.
            uvFrag = vec2(uv.x, 1.0 - uv.y);
            gl_Position = vec4(pos, 0.0, 1.0);
        }
    ";

    protected override string FragmentShader() => @"
        #version 330

        in vec2 uvFrag;

        out vec4 fragColor;

        uniform sampler2D boundTexture;
        uniform int isHdr;
        uniform float paperWhiteScale;
        uniform float peakLinear;

        float extendedSrgbToLinear(float c)
        {
            if (c <= 0.0) return 0.0;
            if (c <= 0.04045) return c / 12.92;
            return pow((c + 0.055) / 1.055, 2.4);
        }

        void main()
        {
            vec4 src = texture(boundTexture, uvFrag.st);
            if (isHdr == 0)
            {
                fragColor = vec4(clamp(src.rgb, 0.0, 1.0), 1.0);
                return;
            }

            vec3 lin = vec3(
                extendedSrgbToLinear(src.r),
                extendedSrgbToLinear(src.g),
                extendedSrgbToLinear(src.b)) * paperWhiteScale;

            float maxCh = max(lin.r, max(lin.g, lin.b));
            float shoulderStart = max(paperWhiteScale, peakLinear * 0.85);
            if (maxCh > shoulderStart && maxCh > 1e-5)
            {
                float headroom = peakLinear - shoulderStart;
                float compressed = headroom > 1e-4
                    ? shoulderStart + headroom * ((maxCh - shoulderStart) / ((maxCh - shoulderStart) + headroom))
                    : peakLinear;
                lin *= (compressed / maxCh);
            }

            fragColor = vec4(lin, 1.0);
        }
    ";
}

public class FramebufferRenderer : IDisposable
{
    private readonly VertexPipeline<FramebufferVertex> m_pipeline;
    private readonly FramebufferProgram m_program = new();
    private readonly HdrPresentProgram m_hdrPresentProgram = new();
    private bool m_disposed;

    public FramebufferRenderer()
    {
        m_pipeline = new(
            [
                new RenderProgramHandle<FramebufferProgram>(m_program),
                new RenderProgramHandle<HdrPresentProgram>(m_hdrPresentProgram)
            ],
            new StaticVertexBuffer<FramebufferVertex>("Framebuffer"),
            "Framebuffer");
        UploadVertices();
    }

    ~FramebufferRenderer()
    {
        Dispose(false);
    }

    private void UploadVertices()
    {
        FramebufferVertex topLeft = new((-1, 1), (0, 1));
        FramebufferVertex topRight = new((1, 1), (1, 1));
        FramebufferVertex bottomLeft = new((-1, -1), (0, 0));
        FramebufferVertex bottomRight = new((1, -1), (1, 0));

        m_pipeline.Vbo.Bind();
        m_pipeline.Vbo.Add(topLeft);
        m_pipeline.Vbo.Add(bottomLeft);
        m_pipeline.Vbo.Add(topRight);
        m_pipeline.Vbo.Add(topRight);
        m_pipeline.Vbo.Add(bottomLeft);
        m_pipeline.Vbo.Add(bottomRight);
        m_pipeline.Vbo.Upload();
        m_pipeline.Vbo.Unbind();
    }

    public void Render(GLFramebuffer buffer, mat4 mvp, bool hdrExpand = false, float hdrHighlightBoost = 0.0f, float hdrMaxRatio = 1.0f)
    {
        bool blendWasEnabled = GL.IsEnabled(EnableCap.Blend);
        if (blendWasEnabled)
            GL.Disable(EnableCap.Blend);

        m_program.Bind();

        GL.ActiveTexture(BindTextures.BoundTexture);
        buffer.ColorAttachment0.Bind();
        m_program.BoundTexture(BindTextures.BoundTexture);
        m_program.Mvp(mvp);
        m_program.HdrExpand(hdrExpand ? 1 : 0);
        m_program.HdrHighlightBoost(hdrHighlightBoost);
        m_program.HdrMaxRatio(hdrMaxRatio);

        m_pipeline.Bind();
        m_pipeline.DrawArrays();
        m_pipeline.Unbind();

        m_program.Unbind();

        if (blendWasEnabled)
            GL.Enable(EnableCap.Blend);
    }

    public void RenderPresent(GLFramebuffer sourceBuffer, int targetFbo, Dimension targetDimension, bool isHdr, float paperWhiteNits, float peakNits)
    {
        if (sourceBuffer.ColorAttachment0 == null || !targetDimension.HasPositiveArea)
            return;

        bool depthWasEnabled = GL.IsEnabled(EnableCap.DepthTest);
        bool blendWasEnabled = GL.IsEnabled(EnableCap.Blend);
        bool scissorWasEnabled = GL.IsEnabled(EnableCap.ScissorTest);

        if (depthWasEnabled) GL.Disable(EnableCap.DepthTest);
        if (blendWasEnabled) GL.Disable(EnableCap.Blend);
        if (scissorWasEnabled) GL.Disable(EnableCap.ScissorTest);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
        GL.Viewport(0, 0, targetDimension.Width, targetDimension.Height);

        m_hdrPresentProgram.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        sourceBuffer.ColorAttachment0.Bind();
        m_hdrPresentProgram.BoundTexture(BindTextures.BoundTexture);
        m_hdrPresentProgram.IsHdr(isHdr ? 1 : 0);
        float paperScale = paperWhiteNits / HdrColorMath.ScRgbReferenceWhiteNits;
        float peakLinear = MathF.Max(paperScale, peakNits / HdrColorMath.ScRgbReferenceWhiteNits);
        m_hdrPresentProgram.PaperWhiteScale(paperScale);
        m_hdrPresentProgram.PeakLinear(peakLinear);

        m_pipeline.Bind();
        m_pipeline.DrawArrays();
        m_pipeline.Unbind();

        m_hdrPresentProgram.Unbind();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);

        if (scissorWasEnabled) GL.Enable(EnableCap.ScissorTest);
        if (blendWasEnabled) GL.Enable(EnableCap.Blend);
        if (depthWasEnabled) GL.Enable(EnableCap.DepthTest);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (m_disposed)
            return;

        m_pipeline.Dispose();
        m_program.Dispose();
        m_hdrPresentProgram.Dispose();

        m_disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
