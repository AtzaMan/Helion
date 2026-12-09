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
/// Owns GPU buffers (VAO + static mesh VBO + static IBO + dynamic instance VBO) and 16x16x1 Texture2DArray
/// palette texture for a single compiled KVX voxel model.
/// </summary>
public sealed class GLVoxelMesh : IDisposable
{
    public readonly VertexArrayObject Vao;
    public readonly StaticVertexBuffer<VoxelMeshVertex> MeshVbo;
    public readonly ElementBufferObject MeshIbo;
    public readonly DynamicVertexBuffer<VoxelInstanceVertex> InstanceVbo;
    public readonly int PaletteTextureId;
    public readonly int IndexCount;
    public readonly Vec3F BoundsMin;
    public readonly Vec3F BoundsMax;

    private readonly Image m_paletteImage;
    private bool m_lastPaletteMode;
    private object? m_lastUploadTag;
    private int m_lastUploadGeneration;
    private int m_lastUploadCount;
    private bool m_disposed;

    public unsafe GLVoxelMesh(string name, VoxelMeshData mesh, Image paletteImage)
    {
        IndexCount = mesh.Indices.Length;
        BoundsMin = mesh.BoundsMin;
        BoundsMax = mesh.BoundsMax;
        m_paletteImage = paletteImage;
        m_lastPaletteMode = ShaderVars.PaletteColorMode;

        Vao = new VertexArrayObject($"Voxel VAO: {name}", VertexArrayType.Legacy);
        MeshVbo = new StaticVertexBuffer<VoxelMeshVertex>($"Voxel VBO: {name}", Math.Max(1, mesh.Vertices.Length));
        MeshIbo = new ElementBufferObject($"Voxel IBO: {name}", Math.Max(1, mesh.Indices.Length));
        InstanceVbo = new DynamicVertexBuffer<VoxelInstanceVertex>($"Voxel InstVBO: {name}", 32);

        if (mesh.Vertices.Length > 0)
            MeshVbo.Add(mesh.Vertices);
        if (mesh.Indices.Length > 0)
            MeshIbo.Add(mesh.Indices);

        // Configure VAO bindings once: locations 0..2 from MeshVbo (divisor 0), locations 3..9 from InstanceVbo (divisor 1)
        Vao.Bind();

        MeshVbo.Bind();
        MeshVbo.Upload();
        int meshStride = Marshal.SizeOf<VoxelMeshVertex>();
        // loc 0: vec3 localPos
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, meshStride, 0);
        GL.VertexAttribDivisor(0, 0);
        // loc 1: vec2 uv
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, meshStride, 12);
        GL.VertexAttribDivisor(1, 0);
        // loc 2: float faceShade
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, meshStride, 20);
        GL.VertexAttribDivisor(2, 0);

        MeshIbo.Bind();
        MeshIbo.Upload();

        InstanceVbo.Bind();
        int instStride = Marshal.SizeOf<VoxelInstanceVertex>();
        // loc 3: vec3 instPos
        GL.EnableVertexAttribArray(3);
        GL.VertexAttribPointer(3, 3, VertexAttribPointerType.Float, false, instStride, 0);
        GL.VertexAttribDivisor(3, 1);
        // loc 4: vec3 instPrevPos
        GL.EnableVertexAttribArray(4);
        GL.VertexAttribPointer(4, 3, VertexAttribPointerType.Float, false, instStride, 12);
        GL.VertexAttribDivisor(4, 1);
        // loc 5: vec3 instRow0
        GL.EnableVertexAttribArray(5);
        GL.VertexAttribPointer(5, 3, VertexAttribPointerType.Float, false, instStride, 24);
        GL.VertexAttribDivisor(5, 1);
        // loc 6: vec3 instRow1
        GL.EnableVertexAttribArray(6);
        GL.VertexAttribPointer(6, 3, VertexAttribPointerType.Float, false, instStride, 36);
        GL.VertexAttribDivisor(6, 1);
        // loc 7: vec3 instRow2
        GL.EnableVertexAttribArray(7);
        GL.VertexAttribPointer(7, 3, VertexAttribPointerType.Float, false, instStride, 48);
        GL.VertexAttribDivisor(7, 1);
        // loc 8: float surfaceOptions
        GL.EnableVertexAttribArray(8);
        GL.VertexAttribPointer(8, 1, VertexAttribPointerType.Float, false, instStride, 60);
        GL.VertexAttribDivisor(8, 1);
        // loc 9: float renderOptions
        GL.EnableVertexAttribArray(9);
        GL.VertexAttribPointer(9, 1, VertexAttribPointerType.Float, false, instStride, 64);
        GL.VertexAttribDivisor(9, 1);

        Vao.Unbind();
        MeshVbo.Unbind();
        InstanceVbo.Unbind();
        MeshIbo.Unbind();

        // Upload 16x16x1 Texture2DArray palette lookup texture (Nearest, ClampToEdge) so FragFunction.FragColorFunction works directly.
        PaletteTextureId = GL.GenTexture();
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, PaletteTextureId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, PaletteTextureId, $"Voxel Palette: {name}");

        UploadPaletteTexturePixels(allocate: true);

        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    public static GLVoxelMesh Create(VoxelDefinition def, Palette doomPalette, PaletteColorLookup colorLookup)
    {
        var meshData = def.Data.CachedMesh ?? VoxelMeshBuilder.Build(def.Data);
        return Create(def, meshData, doomPalette, colorLookup);
    }

    public static GLVoxelMesh Create(VoxelDefinition def, VoxelMeshData meshData, Palette doomPalette, PaletteColorLookup colorLookup)
    {
        var palImg = VoxelMeshBuilder.BuildPaletteImage(def.Data, doomPalette, colorLookup);
        return new GLVoxelMesh(def.Data.Name, meshData, palImg);
    }

    public void EnsurePaletteModeUpToDate()
    {
        if (m_lastPaletteMode == ShaderVars.PaletteColorMode)
            return;

        m_lastPaletteMode = ShaderVars.PaletteColorMode;
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, PaletteTextureId);
        UploadPaletteTexturePixels(allocate: false);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    public void BindPaletteTexture()
    {
        EnsurePaletteModeUpToDate();
        GL.BindTexture(TextureTarget.Texture2DArray, PaletteTextureId);
    }

    public void DrawInstances(ReadOnlySpan<VoxelInstanceVertex> instances, object? uploadTag = null, int uploadGeneration = 0)
    {
        if (IndexCount == 0 || instances.Length == 0)
            return;

        bool canReuse = uploadTag != null &&
            ReferenceEquals(m_lastUploadTag, uploadTag) &&
            m_lastUploadGeneration == uploadGeneration &&
            m_lastUploadCount == instances.Length;

        if (!canReuse)
        {
            InstanceVbo.Clear();
            InstanceVbo.Data.EnsureCapacity(instances.Length);
            instances.CopyTo(InstanceVbo.Data.Data.AsSpan(0, instances.Length));
            InstanceVbo.Data.Length = instances.Length;
            InstanceVbo.SetNotUploaded();

            InstanceVbo.Bind();
            InstanceVbo.Upload();

            m_lastUploadTag = uploadTag;
            m_lastUploadGeneration = uploadGeneration;
            m_lastUploadCount = instances.Length;
        }

        Vao.Bind();
        MeshIbo.DrawElementsInstanced(instances.Length);
        Vao.Unbind();
    }

    private unsafe void UploadPaletteTexturePixels(bool allocate)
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
            MeshVbo.Dispose();
            MeshIbo.Dispose();
            InstanceVbo.Dispose();
        }

        if (PaletteTextureId != 0)
        {
            if (disposing)
                GL.DeleteTexture(PaletteTextureId);
            else
                Helion.Render.OpenGL.Texture.GLTexture.EnqueueDeferredDelete(PaletteTextureId);
        }

        m_disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
