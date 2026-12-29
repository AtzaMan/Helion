using System;
using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Render.OpenGL.Buffer;
using Helion.Render.OpenGL.Buffer.Array.Vertex;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Util;
using Helion.Render.OpenGL.Vertex;
using Helion.Resources.Voxels;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;

/// <summary>
/// Shareable 16x16x1 OpenGL Texture2DArray palette lookup texture used by one or more GLVoxelMesh LODs
/// (or globally shared across all Doom PLAYPAL voxels that lack custom KVX palettes).
/// </summary>
public sealed class GLVoxelPaletteTexture : IDisposable
{
    public readonly int TextureId;
    private readonly Image m_paletteImage;
    private bool m_lastPaletteMode;
    private bool m_disposed;

    public GLVoxelPaletteTexture(string name, Image paletteImage)
    {
        m_paletteImage = paletteImage;
        m_lastPaletteMode = ShaderVars.PaletteColorMode;

        TextureId = GL.GenTexture();
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, TextureId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, TextureId, $"Voxel Palette: {name}");

        UploadPixels(allocate: true);

        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    public void EnsurePaletteModeUpToDate()
    {
        if (m_lastPaletteMode == ShaderVars.PaletteColorMode)
            return;

        m_lastPaletteMode = ShaderVars.PaletteColorMode;
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, TextureId);
        UploadPixels(allocate: false);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    public void Bind()
    {
        EnsurePaletteModeUpToDate();
        GL.BindTexture(TextureTarget.Texture2DArray, TextureId);
    }

    private unsafe void UploadPixels(bool allocate)
    {
        fixed (uint* ptr = m_paletteImage.GetGlTexturePixels(ShaderVars.PaletteColorMode))
        {
            IntPtr dataPtr = new(ptr);
            if (allocate)
            {
                GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, 16, 16, 1, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);
            }
            GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, 0, 16, 16, 1,
                PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, dataPtr);
        }
    }

    ~GLVoxelPaletteTexture()
    {
        Dispose(false);
    }

    private void Dispose(bool disposing)
    {
        if (m_disposed)
            return;

        if (TextureId != 0)
        {
            if (disposing)
                GL.DeleteTexture(TextureId);
            else
                Helion.Render.OpenGL.Texture.GLTexture.EnqueueDeferredDelete(TextureId);
        }

        m_disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Owns GPU buffers (VAO + static mesh VBO + static IBO, plus either a borrowed shared instance VBO
/// or a fallback per-mesh instance VBO) and references a 16x16x1 Texture2DArray palette texture
/// for a single compiled KVX voxel model. Zero CPU vertex/index arrays are retained after upload.
/// </summary>
public sealed class GLVoxelMesh : IDisposable
{
    private static readonly int MeshVertexStride = Marshal.SizeOf<VoxelMeshVertex>();
    private static readonly int InstanceVertexStride = Marshal.SizeOf<VoxelInstanceVertex>();

    public readonly VertexArrayObject Vao;
    public readonly int PaletteTextureId;
    public readonly int IndexCount;
    public readonly Vec3F BoundsMin;
    public readonly Vec3F BoundsMax;

    private readonly GLVoxelPaletteTexture m_paletteTexture;
    private readonly bool m_ownsPaletteTexture;
    private readonly int m_sharedInstanceVboId;
    private int m_meshVboId;
    private int m_meshIboId;
    private int m_localInstanceVboId;
    private object? m_lastUploadTag;
    private int m_lastUploadGeneration;
    private int m_lastUploadCount;
    private bool m_disposed;

    public GLVoxelMesh(string name, VoxelMeshData mesh, Image paletteImage)
        : this(name, mesh, new GLVoxelPaletteTexture(name, paletteImage), ownsPaletteTexture: true, sharedInstanceVboId: 0)
    {
    }

    public unsafe GLVoxelMesh(string name, VoxelMeshData mesh, GLVoxelPaletteTexture paletteTexture, bool ownsPaletteTexture = false, int sharedInstanceVboId = 0)
    {
        IndexCount = mesh.Indices.Length;
        BoundsMin = mesh.BoundsMin;
        BoundsMax = mesh.BoundsMax;
        m_paletteTexture = paletteTexture;
        m_ownsPaletteTexture = ownsPaletteTexture;
        m_sharedInstanceVboId = sharedInstanceVboId;
        PaletteTextureId = paletteTexture.TextureId;

        Vao = new VertexArrayObject($"Voxel VAO: {name}", VertexArrayType.Legacy);
        m_meshVboId = GL.GenBuffer();
        m_meshIboId = GL.GenBuffer();
        int instanceVboId = sharedInstanceVboId > 0 ? sharedInstanceVboId : (m_localInstanceVboId = GL.GenBuffer());

        // Configure VAO bindings once: locations 0..2 from mesh VBO (divisor 0), locations 3..9 from instance VBO (divisor 1)
        Vao.Bind();

        GL.BindBuffer(BufferTarget.ArrayBuffer, m_meshVboId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Buffer, m_meshVboId, $"Voxel VBO: {name}");
        if (mesh.Vertices.Length > 0)
        {
            fixed (VoxelMeshVertex* vPtr = mesh.Vertices)
            {
                GL.BufferData(BufferTarget.ArrayBuffer, mesh.Vertices.Length * MeshVertexStride, new IntPtr(vPtr), BufferUsageHint.StaticDraw);
            }
        }

        // loc 0: vec3 localPos
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, MeshVertexStride, 0);
        GL.VertexAttribDivisor(0, 0);
        // loc 1: vec2 uv
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, MeshVertexStride, 12);
        GL.VertexAttribDivisor(1, 0);
        // loc 2: float faceShade
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, MeshVertexStride, 20);
        GL.VertexAttribDivisor(2, 0);

        GL.BindBuffer(BufferTarget.ElementArrayBuffer, m_meshIboId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Buffer, m_meshIboId, $"Voxel IBO: {name}");
        if (mesh.Indices.Length > 0)
        {
            fixed (uint* iPtr = mesh.Indices)
            {
                GL.BufferData(BufferTarget.ElementArrayBuffer, mesh.Indices.Length * sizeof(uint), new IntPtr(iPtr), BufferUsageHint.StaticDraw);
            }
        }

        GL.BindBuffer(BufferTarget.ArrayBuffer, instanceVboId);
        if (m_localInstanceVboId != 0 && GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Buffer, m_localInstanceVboId, $"Voxel InstVBO: {name}");

        // loc 3: vec3 instPos
        GL.EnableVertexAttribArray(3);
        GL.VertexAttribPointer(3, 3, VertexAttribPointerType.Float, false, InstanceVertexStride, 0);
        GL.VertexAttribDivisor(3, 1);
        // loc 4: vec3 instPrevPos
        GL.EnableVertexAttribArray(4);
        GL.VertexAttribPointer(4, 3, VertexAttribPointerType.Float, false, InstanceVertexStride, 12);
        GL.VertexAttribDivisor(4, 1);
        // loc 5: vec3 instRow0
        GL.EnableVertexAttribArray(5);
        GL.VertexAttribPointer(5, 3, VertexAttribPointerType.Float, false, InstanceVertexStride, 24);
        GL.VertexAttribDivisor(5, 1);
        // loc 6: vec3 instRow1
        GL.EnableVertexAttribArray(6);
        GL.VertexAttribPointer(6, 3, VertexAttribPointerType.Float, false, InstanceVertexStride, 36);
        GL.VertexAttribDivisor(6, 1);
        // loc 7: vec3 instRow2
        GL.EnableVertexAttribArray(7);
        GL.VertexAttribPointer(7, 3, VertexAttribPointerType.Float, false, InstanceVertexStride, 48);
        GL.VertexAttribDivisor(7, 1);
        // loc 8: float surfaceOptions
        GL.EnableVertexAttribArray(8);
        GL.VertexAttribPointer(8, 1, VertexAttribPointerType.Float, false, InstanceVertexStride, 60);
        GL.VertexAttribDivisor(8, 1);
        // loc 9: float renderOptions
        GL.EnableVertexAttribArray(9);
        GL.VertexAttribPointer(9, 1, VertexAttribPointerType.Float, false, InstanceVertexStride, 64);
        GL.VertexAttribDivisor(9, 1);

        Vao.Unbind();
        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, 0);
    }

    public static GLVoxelMesh Create(VoxelDefinition def, Palette doomPalette, PaletteColorLookup colorLookup, GLVoxelPaletteTexture? sharedPalette = null, int sharedInstanceVboId = 0)
    {
        var meshData = def.Data.CachedMesh ?? VoxelMeshBuilder.Build(def.Data);
        return Create(def, meshData, doomPalette, colorLookup, sharedPalette, sharedInstanceVboId);
    }

    public static GLVoxelMesh Create(VoxelDefinition def, VoxelMeshData meshData, Palette doomPalette, PaletteColorLookup colorLookup, GLVoxelPaletteTexture? sharedPalette = null, int sharedInstanceVboId = 0)
    {
        if (sharedPalette != null)
            return new GLVoxelMesh(def.Data.Name, meshData, sharedPalette, ownsPaletteTexture: false, sharedInstanceVboId: sharedInstanceVboId);
        var palImg = VoxelMeshBuilder.BuildPaletteImage(def.Data, doomPalette, colorLookup);
        return new GLVoxelMesh(def.Data.Name, meshData, new GLVoxelPaletteTexture(def.Data.Name, palImg), ownsPaletteTexture: true, sharedInstanceVboId: sharedInstanceVboId);
    }

    public void EnsurePaletteModeUpToDate() => m_paletteTexture.EnsurePaletteModeUpToDate();

    public void BindPaletteTexture() => m_paletteTexture.Bind();

    public void DrawBaseInstance(int baseInstance, int instanceCount)
    {
        if (IndexCount == 0 || instanceCount <= 0)
            return;

        Vao.Bind();
        GL.DrawElementsInstancedBaseInstance(PrimitiveType.Triangles, IndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero, instanceCount, baseInstance);
        Vao.Unbind();
    }

    public unsafe void DrawInstances(ReadOnlySpan<VoxelInstanceVertex> instances, object? uploadTag = null, int uploadGeneration = 0)
    {
        if (IndexCount == 0 || instances.Length == 0)
            return;

        int targetVbo = m_sharedInstanceVboId > 0 ? m_sharedInstanceVboId : m_localInstanceVboId;
        bool canReuse = m_sharedInstanceVboId == 0 &&
            uploadTag != null &&
            ReferenceEquals(m_lastUploadTag, uploadTag) &&
            m_lastUploadGeneration == uploadGeneration &&
            m_lastUploadCount == instances.Length;

        if (!canReuse)
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, targetVbo);
            fixed (VoxelInstanceVertex* ptr = instances)
            {
                GL.BufferData(BufferTarget.ArrayBuffer, instances.Length * InstanceVertexStride, new IntPtr(ptr), BufferUsageHint.StreamDraw);
            }
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            if (m_sharedInstanceVboId == 0)
            {
                m_lastUploadTag = uploadTag;
                m_lastUploadGeneration = uploadGeneration;
                m_lastUploadCount = instances.Length;
            }
        }

        Vao.Bind();
        GL.DrawElementsInstanced(PrimitiveType.Triangles, IndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero, instances.Length);
        Vao.Unbind();
    }

    ~GLVoxelMesh()
    {
        Dispose(false);
    }

    private void Dispose(bool disposing)
    {
        if (m_disposed)
            return;

        if (disposing)
        {
            Vao.Dispose();
            if (m_meshVboId != 0)
            {
                GL.DeleteBuffer(m_meshVboId);
                m_meshVboId = 0;
            }
            if (m_meshIboId != 0)
            {
                GL.DeleteBuffer(m_meshIboId);
                m_meshIboId = 0;
            }
            if (m_localInstanceVboId != 0)
            {
                GL.DeleteBuffer(m_localInstanceVboId);
                m_localInstanceVboId = 0;
            }
            if (m_ownsPaletteTexture)
                m_paletteTexture.Dispose();
        }

        m_disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
