using System;
using System.Collections.Concurrent;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Render.Common.Textures;
using Helion.Resources;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Texture;

public enum TextureContext
{
    Default,
    WorldArray,
    WorldSprites,
    Hud
}

public enum TextureUpscaleCategory
{
    None = 0,
    Textures = 1,
    Sprites = 2,
    Hud = 3
}

public abstract class GLTexture : IRenderableTextureHandle, IDisposable
{
    private static readonly ConcurrentQueue<int> s_deferredDeletes = new();
    private static int s_glThreadId;

    public int Index => TextureId;
    public Box2I Area => (Vec2I.Zero, Dimension.Vector);
    public Box2F UV => (Vec2F.Zero, Vec2F.One);
    public Dimension Dimension { get; }
    public Dimension LogicalDimension { get; set; }
    public Vec2D TextureScale { get; set; } = Vec2D.One;
    public Vec2I Offset { get; }
    public readonly int TextureId;
    public string Name;
    public readonly Vec2F UVInverse;
    public readonly ResourceNamespace Namespace;
    public readonly TextureTarget Target;
    public readonly int TransparentPixelCount;
    public readonly bool HasPartialAlpha;
    public readonly TextureContext Context;
    private readonly bool m_ownsTexture;
    private bool m_disposed;

    public int Width => Dimension.Width;
    public int Height => Dimension.Height;

    public int BlankRowsFromTop;
    public int BlankRowsFromBottom;
    public int UploadUpscaleFactor = 1;
    public bool IsDisposed => m_disposed;

    public static int PendingDeferredDeleteCount => s_deferredDeletes.Count;

    public static void RegisterGlThread() => s_glThreadId = Environment.CurrentManagedThreadId;
    public static bool IsOnGlThread() => s_glThreadId == 0 || Environment.CurrentManagedThreadId == s_glThreadId;

    public static void EnqueueDeferredDelete(int textureId)
    {
        if (textureId > 0)
            s_deferredDeletes.Enqueue(textureId);
    }

    public static void FlushDeferredDeletes()
    {
        if (s_deferredDeletes.IsEmpty)
            return;

        int glThread = s_glThreadId;
        if (glThread == 0 || Environment.CurrentManagedThreadId != glThread)
            return;

        while (s_deferredDeletes.TryDequeue(out int textureId))
        {
            if (textureId > 0)
                GL.DeleteTexture(textureId);
        }
    }

    public static int DrainDeferredDeletes(Action<int>? onDelete = null)
    {
        int count = 0;
        while (s_deferredDeletes.TryDequeue(out int textureId))
        {
            if (textureId > 0)
            {
                onDelete?.Invoke(textureId);
                count++;
            }
        }
        return count;
    }

    protected GLTexture(int textureId, string name, Dimension dimension, Vec2I offset, ResourceNamespace ns, TextureTarget target, 
        int transparentPixelCount, int blankRowsFromTop, int blankRowsFromBottom, bool ownsTexture = true, TextureContext textureContext = TextureContext.Default, bool hasPartialAlpha = false)
    {
        TextureId = textureId;
        Name = name;
        Dimension = dimension;
        LogicalDimension = dimension;
        Offset = offset;
        Namespace = ns;
        UVInverse = Vec2F.One / dimension.Vector.Float;
        Target = target;
        TransparentPixelCount = transparentPixelCount;
        HasPartialAlpha = hasPartialAlpha;
        BlankRowsFromTop = blankRowsFromTop;
        BlankRowsFromBottom = blankRowsFromBottom;
        m_ownsTexture = ownsTexture;
        Context = textureContext;
        if (s_glThreadId == 0 && textureId > 0)
            s_glThreadId = Environment.CurrentManagedThreadId;
    }

    ~GLTexture()
    {
        // Never invoke OpenGL from the GC finalizer thread (no active GL context -> 0xC0000005).
        ReleaseUnmanagedResources(disposing: false);
    }

    public void Dispose()
    {
        ReleaseUnmanagedResources(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Marks this texture disposed and defers GL.DeleteTexture until the start of the next frame
    /// on the OpenGL render thread (safe when replacing textures mid-frame or off the GL thread).
    /// </summary>
    public void DeferDispose()
    {
        ReleaseUnmanagedResources(disposing: false);
        GC.SuppressFinalize(this);
    }

    protected virtual void ReleaseUnmanagedResources(bool disposing)
    {
        if (m_disposed)
            return;

        m_disposed = true;

        if (!m_ownsTexture || TextureId <= 0)
            return;

        if (disposing && s_glThreadId != 0 && Environment.CurrentManagedThreadId == s_glThreadId)
            GL.DeleteTexture(TextureId);
        else
            s_deferredDeletes.Enqueue(TextureId);
    }
}
