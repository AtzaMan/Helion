using Helion.Render.OpenGL.Buffer.Array.Vertex;
using Helion.Render.OpenGL.Shader;
using Helion.Render.OpenGL.Texture.Legacy;
using OpenTK.Graphics.OpenGL;
using System;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Data;

public class RenderWorldData : IDisposable
{
    public GLLegacyTexture Texture;
    public GLLegacyTexture? BrightmapTexture;
    public VertexPipeline<DynamicVertex> Pipeline;
    public int RenderCount;
    private readonly GLLegacyTexture? m_nullHeightmapTexture;

    public RenderWorldData(IRenderProgramHandle program, GLLegacyTexture? nullHeightmapTexture = null)
    {
        Pipeline = new(program, new DynamicVertexBuffer<DynamicVertex>("DynamicVertex"), "DynamicVertex");
        Texture = null!;
        m_nullHeightmapTexture = nullHeightmapTexture;
    }

    public RenderWorldData(GLLegacyTexture texture, IRenderProgramHandle program, GLLegacyTexture? brightmapTexture = null, GLLegacyTexture? nullHeightmapTexture = null)
    {
        Pipeline = new(program, new DynamicVertexBuffer<DynamicVertex>("DynamicVertex"), "DynamicVertex");
        Texture = null!;
        m_nullHeightmapTexture = nullHeightmapTexture;
        Set(texture, brightmapTexture);
    }

    public void Set(GLLegacyTexture texture, GLLegacyTexture? brightmapTexture = null)
    {
        Texture = texture;
        BrightmapTexture = brightmapTexture;
    }

    ~RenderWorldData()
    {
        ReleaseUnmanagedResources();
    }

    public void Clear()
    {
        Pipeline.Clear();
    }

    public bool Draw()
    {
        if (Pipeline.Empty)
            return false;

        // We are doing binding manually since apparently these are all
        // coming up in the memory profiler as a bunch of new 'actions'.
        // We don't want GC pressure if there's a lot of textures, since
        // this means we get O(N) actions for N used textures.
        GL.ActiveTexture(BindTextures.BoundTexture);
        Texture.Bind();
        RenderProgram.SetBoundTextureUpscaleFactor(Texture.UploadUpscaleFactor);
        GL.ActiveTexture(BindTextures.BrightmapTexture);
        if (BrightmapTexture != null)
            BrightmapTexture.Bind();
        else
            GL.BindTexture(Texture.Target, 0);

        var heightmapTexture = Texture.HeightmapArrayTexture ?? Texture.ParentArrayTexture?.HeightmapArrayTexture ?? m_nullHeightmapTexture;
        GL.ActiveTexture(BindTextures.HeightmapTexture);
        if (heightmapTexture != null)
            heightmapTexture.Bind();
        else
            GL.BindTexture(Texture.Target, 0);

        Pipeline.Bind(true);
        Pipeline.Vbo.Upload();
        Pipeline.DrawArrays();
        Pipeline.Unbind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        Texture.Unbind();
        return true;
    }

    public void Dispose()
    {
        ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }

    private void ReleaseUnmanagedResources()
    {
        Pipeline.Dispose();
    }

    public override string ToString()
    {
        return Texture.Name;
    }
}
