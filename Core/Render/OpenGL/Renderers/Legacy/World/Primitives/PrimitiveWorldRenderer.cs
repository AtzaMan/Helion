using System;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Vertex;
using Helion.Util.Container;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Primitives;

/// <summary>
/// Renders solid lines and triangles.
/// </summary>
public class PrimitiveWorldRenderer : IDisposable
{
    private readonly DynamicArray<PrimitiveVbo> m_drawItems = [];
    private readonly DynamicArray<PrimitiveVbo> m_drawItemsTransparent = [];
    private readonly RenderProgramHandle<PrimitiveShader> m_program = new(new PrimitiveShader());
    private readonly PrimitiveVbo m_particleVbo;
    private bool m_hasParticles;
    private bool m_disposed;

    public bool HasOpaque;
    public bool HasTransparent;

    public PrimitiveWorldRenderer()
    {
        var values = Enum.GetValues<PrimitiveRenderType>();
        SetupVbo(values, m_drawItems);
        SetupVbo(values, m_drawItemsTransparent);
        m_particleVbo = new PrimitiveVbo(m_program, "Primitive Particles", 1);
    }

    private void SetupVbo(PrimitiveRenderType[] values, DynamicArray<PrimitiveVbo> items)
    {
        foreach (var value in values)
        {
            int lineWidth = 2;
            if (value == PrimitiveRenderType.Rail)
                lineWidth = 5;

            var data = new PrimitiveVbo(m_program, $"Primitive {value}", lineWidth);
            items.Add(data);
        }
    }

    ~PrimitiveWorldRenderer()
    {
        Dispose(false);
    }

    public void AddSegment(Seg3F segment, Vec3F color, float alpha, PrimitiveRenderType type)
    {
        PrimitiveVertex start = new(segment.Start, color, alpha);
        PrimitiveVertex end = new(segment.End, color, alpha);

        bool transparent = alpha < 1;

        var vboData = transparent ? m_drawItemsTransparent[(int)type] : m_drawItems[(int)type];
        vboData.Pipeline.Vbo.Add(start);
        vboData.Pipeline.Vbo.Add(end);
        if (transparent)
            HasTransparent |= true;
        else
            HasOpaque |= true;
    }

    public void AddParticleQuad(in Vec3F center, in Vec3F rightHalf, in Vec3F upHalf, in Vec3F color, float alpha)
    {
        Vec3F bl = center - rightHalf - upHalf;
        Vec3F br = center + rightHalf - upHalf;
        Vec3F tr = center + rightHalf + upHalf;
        Vec3F tl = center - rightHalf + upHalf;

        var vbo = m_particleVbo.Pipeline.Vbo;
        vbo.Add(new PrimitiveVertex(bl, color, alpha));
        vbo.Add(new PrimitiveVertex(br, color, alpha));
        vbo.Add(new PrimitiveVertex(tr, color, alpha));
        vbo.Add(new PrimitiveVertex(bl, color, alpha));
        vbo.Add(new PrimitiveVertex(tr, color, alpha));
        vbo.Add(new PrimitiveVertex(tl, color, alpha));
        m_hasParticles = true;
    }

    public void RenderAll(RenderInfo renderInfo)
    {
        RenderOpaque(renderInfo);
        RenderTransparent(renderInfo);
    }

    public void RenderOpaque(RenderInfo renderInfo)
    {
        if (HasOpaque)
            Render(renderInfo, m_drawItems);
    }

    public void RenderTransparent(RenderInfo renderInfo)
    {
        if (HasTransparent)
            Render(renderInfo, m_drawItemsTransparent);
        if (m_hasParticles)
            RenderParticles(renderInfo);
    }

    public void Clear()
    {
        if (HasOpaque)
            Clear(m_drawItems);
        if (HasTransparent)
            Clear(m_drawItemsTransparent);
        if (m_hasParticles)
        {
            m_particleVbo.Pipeline.Clear();
            m_hasParticles = false;
        }
        HasOpaque = false;
        HasTransparent = false;
    }

    private void RenderParticles(RenderInfo renderInfo)
    {
        if (m_particleVbo.Pipeline.Empty)
            return;

        var program = m_program.Program;
        program.Bind();
        program.Mvp(renderInfo.Uniforms.Mvp);

        GL.Disable(EnableCap.CullFace);
        GL.DepthMask(false);
        m_particleVbo.Pipeline.Vbo.UploadIfNeeded();
        m_particleVbo.Pipeline.Bind();
        m_particleVbo.Pipeline.DrawArrays(PrimitiveType.Triangles);
        m_particleVbo.Pipeline.Unbind();
        GL.DepthMask(true);
        GL.Enable(EnableCap.CullFace);

        program.Unbind();
    }

    private static void Clear(DynamicArray<PrimitiveVbo> items)
    {
        for (int i = 0; i < items.Length; i++)
            items[i].Pipeline.Clear();
    }

    private void Render(RenderInfo renderInfo, DynamicArray<PrimitiveVbo> items)
    {
        var program = m_program.Program;
        program.Bind();
        program.Mvp(renderInfo.Uniforms.Mvp);

        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item.Pipeline.Empty)
                continue;

            GL.LineWidth(item.LineWidth);

            item.Pipeline.Vbo.UploadIfNeeded();
            item.Pipeline.Bind();
            item.Pipeline.DrawArrays(PrimitiveType.Lines);
            item.Pipeline.Unbind();
        }

        GL.LineWidth(1); // Any automap drawing should return to normal afterwards.

        program.Unbind();
    }

    protected virtual void Dispose(bool disposing)
    {
        if (m_disposed)
            return;

        DisposeDrawItems(m_drawItems);
        DisposeDrawItems(m_drawItemsTransparent);
        m_particleVbo.Pipeline.Dispose();

        m_program.Dispose();

        m_disposed = true;
    }

    private static void DisposeDrawItems(DynamicArray<PrimitiveVbo> items)
    {
        for (int i = 0; i < items.Count; i++)
            items[i].Pipeline.Dispose();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
