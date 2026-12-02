using OpenTK.Graphics.OpenGL;
using System;

namespace Helion.Render.OpenGL.Textures;

public abstract class GLTexture : IDisposable
{
    protected int Name;
    private bool m_disposed;

    protected GLTexture()
    {
        Name = GL.GenTexture();
    }

    ~GLTexture()
    {
        Dispose(false);
    }

    public abstract void Bind();
    public abstract void Unbind();

    protected virtual void Dispose(bool disposing)
    {
        if (m_disposed)
            return;

        m_disposed = true;

        if (Name > 0)
        {
            if (disposing)
                GL.DeleteTexture(Name);
            else
                Texture.GLTexture.EnqueueDeferredDelete(Name);
            Name = 0;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
