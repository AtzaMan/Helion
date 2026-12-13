using System;
using System.IO;
using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Render.OpenGL.Buffer;
using Helion.Render.OpenGL.Buffer.Array.Vertex;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;
using Helion.Render.OpenGL.Util;
using Helion.Render.OpenGL.Vertex;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Models;
using Helion.Resources.Voxels;
using OpenTK.Graphics.OpenGL;
using SixLabors.ImageSharp.PixelFormats;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Models;

public enum ModelSkinShadeMode : byte
{
    None = 0,
    Stencil = 1,
    Shaded = 2,
}

/// <summary>
/// Owns GPU buffers (VAO + static mesh VBO + static IBO + dynamic instance VBO) and 1-layer Texture2DArray
/// skin texture for a single resolved MD3/MD2 surface frame (+ optional palette translation).
/// Uses the exact same vertex attribute layout (locations 0..9) as <see cref="GLVoxelMesh"/> so it renders
/// directly through <see cref="VoxelProgram"/> with full Doom lighting, fog, OIT, and spotlight support.
/// </summary>
public sealed class GLModelMesh : IDisposable
{
    public readonly VertexArrayObject Vao;
    public readonly StaticVertexBuffer<VoxelMeshVertex> MeshVbo;
    public readonly ElementBufferObject MeshIbo;
    public readonly StreamVertexBuffer<VoxelInstanceVertex> InstanceVbo;
    public readonly int SkinTextureId;
    public readonly int IndexCount;
    public readonly bool HasSemiTransparency;
    public readonly bool IsFlatPlane;
    public readonly Vec3F BoundsMin;
    public readonly Vec3F BoundsMax;

    private readonly Image? m_skinImage;
    private bool m_lastPaletteMode;
    private object? m_lastUploadTag;
    private int m_lastUploadGeneration;
    private int m_lastUploadCount;
    private bool m_disposed;

    public unsafe GLModelMesh(string name, VoxelMeshData mesh, Image? skinImage, bool hasSemiTransparency)
    {
        IndexCount = mesh.Indices.Length;
        BoundsMin = mesh.BoundsMin;
        BoundsMax = mesh.BoundsMax;
        IsFlatPlane = (mesh.BoundsMax.Z - mesh.BoundsMin.Z) < 0.25f ||
                      (mesh.BoundsMax.X - mesh.BoundsMin.X) < 0.25f ||
                      (mesh.BoundsMax.Y - mesh.BoundsMin.Y) < 0.25f;
        m_skinImage = skinImage;
        HasSemiTransparency = hasSemiTransparency;
        m_lastPaletteMode = ShaderVars.PaletteColorMode;

        Vao = new VertexArrayObject($"Model VAO: {name}", VertexArrayType.Legacy);
        MeshVbo = new StaticVertexBuffer<VoxelMeshVertex>($"Model VBO: {name}", Math.Max(1, mesh.Vertices.Length));
        MeshIbo = new ElementBufferObject($"Model IBO: {name}", Math.Max(1, mesh.Indices.Length));
        InstanceVbo = new StreamVertexBuffer<VoxelInstanceVertex>($"Model InstVBO: {name}", 32);

        if (mesh.Vertices.Length > 0)
            MeshVbo.Add(mesh.Vertices);
        if (mesh.Indices.Length > 0)
            MeshIbo.Add(mesh.Indices);

        Vao.Bind();

        MeshVbo.Bind();
        MeshVbo.Upload();
        int meshStride = Marshal.SizeOf<VoxelMeshVertex>();
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, meshStride, 0);
        GL.VertexAttribDivisor(0, 0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, meshStride, 12);
        GL.VertexAttribDivisor(1, 0);
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, meshStride, 20);
        GL.VertexAttribDivisor(2, 0);

        MeshIbo.Bind();
        MeshIbo.Upload();

        InstanceVbo.Bind();
        int instStride = Marshal.SizeOf<VoxelInstanceVertex>();
        GL.EnableVertexAttribArray(3);
        GL.VertexAttribPointer(3, 3, VertexAttribPointerType.Float, false, instStride, 0);
        GL.VertexAttribDivisor(3, 1);
        GL.EnableVertexAttribArray(4);
        GL.VertexAttribPointer(4, 3, VertexAttribPointerType.Float, false, instStride, 12);
        GL.VertexAttribDivisor(4, 1);
        GL.EnableVertexAttribArray(5);
        GL.VertexAttribPointer(5, 3, VertexAttribPointerType.Float, false, instStride, 24);
        GL.VertexAttribDivisor(5, 1);
        GL.EnableVertexAttribArray(6);
        GL.VertexAttribPointer(6, 3, VertexAttribPointerType.Float, false, instStride, 36);
        GL.VertexAttribDivisor(6, 1);
        GL.EnableVertexAttribArray(7);
        GL.VertexAttribPointer(7, 3, VertexAttribPointerType.Float, false, instStride, 48);
        GL.VertexAttribDivisor(7, 1);
        GL.EnableVertexAttribArray(8);
        GL.VertexAttribPointer(8, 1, VertexAttribPointerType.Float, false, instStride, 60);
        GL.VertexAttribDivisor(8, 1);
        GL.EnableVertexAttribArray(9);
        GL.VertexAttribPointer(9, 1, VertexAttribPointerType.Float, false, instStride, 64);
        GL.VertexAttribDivisor(9, 1);

        Vao.Unbind();
        MeshVbo.Unbind();
        InstanceVbo.Unbind();
        MeshIbo.Unbind();

        SkinTextureId = GL.GenTexture();
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, SkinTextureId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, SkinTextureId, $"Model Skin: {name}");

        UploadSkinTexturePixels(allocate: true);

        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        var wrap = IsFlatPlane ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)wrap);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)wrap);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    public static GLModelMesh Create(
        ResolvedModelPart part,
        ArchiveCollection archives,
        byte[]? translationTable = null,
        ModelSkinShadeMode shadeMode = ModelSkinShadeMode.None,
        uint shadeColor = 0)
    {
        var surf = part.Model.Surfaces[Math.Clamp(part.SurfaceIndex, 0, part.Model.Surfaces.Length - 1)];
        var meshData = surf.GetFrame(part.ModelFrameIndex);
        Image? skin = LoadSkinImage(archives, part.SkinPath, translationTable, shadeMode, shadeColor, out bool hasSemiTransparency);
        return new GLModelMesh($"{part.Model.SourcePath}:{part.SurfaceIndex}:{part.ModelFrameIndex}", meshData, skin, hasSemiTransparency);
    }

    public static Image? LoadSkinImage(
        ArchiveCollection archives,
        string skinPath,
        byte[]? translationTable,
        ModelSkinShadeMode shadeMode,
        uint shadeColor,
        out bool hasSemiTransparency)
    {
        hasSemiTransparency = false;
        if (string.IsNullOrEmpty(skinPath))
            return null;

        Entry? entry = archives.FindEntryByPath(skinPath);
        if (entry == null)
        {
            // Fallback to lump stem lookup in Textures/Graphics/Sprites
            string stem = Path.GetFileNameWithoutExtension(skinPath);
            if (!string.IsNullOrEmpty(stem))
                entry = archives.FindEntry(stem);
        }
        if (entry == null)
            return null;

        byte[] raw = entry.ReadData();
        if (raw.Length == 0)
            return null;

        Image? img = null;
        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            using var sharp = SixLabors.ImageSharp.Image.Load<Rgba32>(ms);
            int w = sharp.Width;
            int h = sharp.Height;
            uint[] pixels = new uint[w * h];

            if (shadeMode != ModelSkinShadeMode.None)
            {
                uint sr = (shadeColor >> 16) & 0xFF;
                uint sg = (shadeColor >> 8) & 0xFF;
                uint sb = shadeColor & 0xFF;
                uint rgbBits = (sr << 16) | (sg << 8) | sb;
                bool isShaded = shadeMode == ModelSkinShadeMode.Shaded;
                bool semiTransparent = isShaded;

                sharp.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < h; y++)
                    {
                        var row = accessor.GetRowSpan(y);
                        int rowOff = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            Rgba32 p = row[x];
                            if (p.A == 0)
                            {
                                pixels[rowOff + x] = 0;
                                continue;
                            }

                            int outA;
                            if (isShaded)
                            {
                                // ZDoom STYLE_Shaded / STYLE_AddShaded: grayscale luminance acts as alpha mask
                                // filled with StencilColor (e.g. Brutal Doom floor/ceiling scorch craters and water blood).
                                double lum = p.R * 0.299 + p.G * 0.587 + p.B * 0.114;
                                outA = p.A == 255
                                    ? (int)Math.Round(lum)
                                    : (int)Math.Round(lum * (p.A / 255.0));
                                outA = Math.Clamp(outA, 0, 255);
                            }
                            else
                            {
                                outA = p.A;
                            }

                            if (outA <= 0)
                            {
                                pixels[rowOff + x] = 0;
                                continue;
                            }

                            if (outA < 250)
                                semiTransparent = true;
                            if (outA == Image.AlphaFlag)
                                outA = 255;

                            pixels[rowOff + x] = ((uint)outA << 24) | rgbBits;
                        }
                    }
                });

                hasSemiTransparency = semiTransparent;
                return new Image(pixels, (w, h), ImageType.Rgba, default, ResourceNamespace.Materials, alwaysTrueColor: true);
            }

            ushort[] indices = new ushort[w * h];
            var palette = archives.Palette;
            var colorLookup = archives.PaletteColorLookup;
            var palLayer = palette.DefaultLayer;

            bool semiTransparentNormal = false;
            sharp.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    int rowOff = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        Rgba32 p = row[x];
                        if (p.A == 0)
                        {
                            pixels[rowOff + x] = 0;
                            indices[rowOff + x] = Image.TransparentIndex;
                            continue;
                        }

                        if (p.A < 250)
                            semiTransparentNormal = true;

                        int nearest = colorLookup.GetIndex(Color.FromInts(255, p.R, p.G, p.B));
                        if (translationTable != null && (uint)nearest < (uint)translationTable.Length)
                        {
                            byte mapped = translationTable[nearest];
                            indices[rowOff + x] = mapped;
                            Color c = palLayer[mapped];
                            pixels[rowOff + x] = ((uint)p.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
                        }
                        else
                        {
                            indices[rowOff + x] = (ushort)nearest;
                            pixels[rowOff + x] = ((uint)p.A << 24) | ((uint)p.R << 16) | ((uint)p.G << 8) | p.B;
                        }
                    }
                }
            });

            hasSemiTransparency = semiTransparentNormal;
            img = new Image(pixels, (w, h), ImageType.PaletteWithArgb, default, ResourceNamespace.Materials, indices);
        }
        catch
        {
            // Fallback to Helion's Doom-patch/flat image retriever
            img = archives.ImageRetriever.GetByFullPath(entry.Path.FullPath, ResourceNamespace.Materials);
        }

        return img;
    }

    public void BindSkinTexture()
    {
        if (m_lastPaletteMode != ShaderVars.PaletteColorMode)
        {
            m_lastPaletteMode = ShaderVars.PaletteColorMode;
            GL.ActiveTexture(BindTextures.BoundTexture);
            GL.BindTexture(TextureTarget.Texture2DArray, SkinTextureId);
            UploadSkinTexturePixels(allocate: false);
            return;
        }
        GL.BindTexture(TextureTarget.Texture2DArray, SkinTextureId);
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

    private unsafe void UploadSkinTexturePixels(bool allocate)
    {
        if (m_skinImage == null)
        {
            uint white = 0xFFFFFFFFu;
            if (allocate)
            {
                GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, 1, 1, 1, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);
            }
            GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, 0, 1, 1, 1,
                PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, (IntPtr)(&white));
            return;
        }

        int w = m_skinImage.Width;
        int h = m_skinImage.Height;
        fixed (uint* ptr = m_skinImage.GetGlTexturePixels(ShaderVars.PaletteColorMode))
        {
            IntPtr dataPtr = new(ptr);
            if (allocate)
            {
                GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, w, h, 1, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);
            }
            GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, 0, w, h, 1,
                PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, dataPtr);
        }
    }

    public void Dispose()
    {
        if (m_disposed)
            return;
        m_disposed = true;

        Vao.Dispose();
        MeshVbo.Dispose();
        MeshIbo.Dispose();
        InstanceVbo.Dispose();
        if (SkinTextureId != 0)
            GL.DeleteTexture(SkinTextureId);
    }
}
