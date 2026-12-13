using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Render.OpenGL.Buffer.Array.Vertex;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Util;
using Helion.Render.OpenGL.Vertex;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util.Container;
using Helion.World;
using Helion.World.Decals;
using Helion.World.Geometry.Walls;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Decals;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct DecalVertex
{
    public Vec3F Pos;
    public Vec2F UV;
    public float R, G, B, A;
    public float Light;
    public float IsShaded;
}

/// <summary>
/// Renders wall-clipped ZDoom DECALDEF decals batched by texture and blend mode with live animator evaluation
/// (fader, slider, stretcher, colorchanger, combiner) and moving door/lift vertical tracking.
/// </summary>
public sealed class DecalRenderer : IDisposable
{
    private sealed class DecalBatch
    {
        public readonly int TextureId;
        public readonly bool IsAdditive;
        public readonly DynamicArray<DecalVertex> Vertices = new(64);

        public DecalBatch(int textureId, bool isAdditive)
        {
            TextureId = textureId;
            IsAdditive = isAdditive;
        }
    }

    private readonly ArchiveCollection m_archives;
    private readonly RenderProgramHandle<DecalProgram> m_program = new(new DecalProgram());
    private readonly VertexArrayObject m_vao;
    private readonly StreamVertexBuffer<DecalVertex> m_vbo;
    private readonly Dictionary<string, int> m_texturesByPic = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int TexId, bool Additive), DecalBatch> m_batches = [];
    private readonly List<DecalBatch> m_activeBatches = new(32);
    private bool m_disposed;

    public unsafe DecalRenderer(ArchiveCollection archives)
    {
        m_archives = archives;
        m_vao = new VertexArrayObject("Wall Decals VAO", VertexArrayType.Legacy);
        m_vbo = new StreamVertexBuffer<DecalVertex>("Wall Decals VBO", 256);

        m_vao.Bind();
        m_vbo.Bind();
        int stride = Marshal.SizeOf<DecalVertex>();
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, 12);
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, stride, 20);
        GL.EnableVertexAttribArray(3);
        GL.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, stride, 36);
        m_vao.Unbind();
        m_vbo.Unbind();
    }

    public void Render(IWorld world, RenderInfo renderInfo)
    {
        if (world is not WorldBase wb)
            return;

        var decals = wb.Decals.Decals;
        if (decals.Count == 0)
            return;

        for (int i = 0; i < m_activeBatches.Count; i++)
            m_activeBatches[i].Vertices.Clear();
        m_activeBatches.Clear();

        double nowSec = (world.Gametick + renderInfo.TickFraction) / 35.0;
        double tickFrac = renderInfo.TickFraction;

        for (int i = 0; i < decals.Count; i++)
        {
            var d = decals[i];
            int texId = GetOrUploadTexture(d.PicName);
            if (texId == 0)
                continue;

            double age = Math.Max(0.0, nowSec - d.SpawnTick / 35.0);
            if (!EvaluateDecalAnimation(d, age, out float alpha, out double slideX, out double slideY,
                out double scaleXMult, out double scaleYMult, out Color shade))
                continue;

            var line = d.Line;
            var side = d.FrontSide ? line.Front : line.Back;
            if (side == null)
                continue;

            // Compute live interpolated vertical clip bounds [wallBotZ, wallTopZ] and anchor Z for moving walls
            double myFloor = side.Sector.Floor.PrevZ + (side.Sector.Floor.Z - side.Sector.Floor.PrevZ) * tickFrac;
            double myCeil = side.Sector.Ceiling.PrevZ + (side.Sector.Ceiling.Z - side.Sector.Ceiling.PrevZ) * tickFrac;
            double wallBotZ = myFloor;
            double wallTopZ = myCeil;
            double anchorZ = myFloor;

            if (line.Back != null)
            {
                var other = d.FrontSide ? line.Back : line.Front;
                double otherFloor = other.Sector.Floor.PrevZ + (other.Sector.Floor.Z - other.Sector.Floor.PrevZ) * tickFrac;
                double otherCeil = other.Sector.Ceiling.PrevZ + (other.Sector.Ceiling.Z - other.Sector.Ceiling.PrevZ) * tickFrac;

                if (d.WallLocation == WallLocation.Lower)
                {
                    wallBotZ = myFloor;
                    wallTopZ = otherFloor;
                    anchorZ = otherFloor;
                }
                else if (d.WallLocation == WallLocation.Upper)
                {
                    wallBotZ = otherCeil;
                    wallTopZ = myCeil;
                    anchorZ = otherCeil;
                }
                else
                {
                    wallBotZ = Math.Max(myFloor, otherFloor);
                    wallTopZ = Math.Min(myCeil, otherCeil);
                    anchorZ = wallBotZ;
                }
            }

            if (wallTopZ <= wallBotZ + 0.1)
                continue;

            Vec2D start = line.Segment.Start;
            Vec2D delta = line.Segment.Delta;
            double lineLen = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
            if (lineLen < 0.5)
                continue;

            Vec2D tangent = new(delta.X / lineLen, delta.Y / lineLen);
            // Front side is on the right of Start->End: outward normal into front sector is (tangent.Y, -tangent.X)
            Vec2D normal = d.FrontSide ? new Vec2D(tangent.Y, -tangent.X) : new Vec2D(-tangent.Y, tangent.X);

            ComputeDecalQuadBounds(d, anchorZ, slideX, slideY, scaleXMult, scaleYMult,
                out double u0, out double u1, out double z0, out double z1);

            // Clip to [0, lineLen] x [wallBotZ, wallTopZ]
            double cu0 = Math.Max(0.0, u0);
            double cu1 = Math.Min(lineLen, u1);
            double cz0 = Math.Max(wallBotZ, z0);
            double cz1 = Math.Min(wallTopZ, z1);
            if (cu1 <= cu0 + 0.1 || cz1 <= cz0 + 0.1)
                continue;

            double invW = 1.0 / Math.Max(1e-4, u1 - u0);
            double invH = 1.0 / Math.Max(1e-4, z1 - z0);
            float tu0 = (float)((cu0 - u0) * invW);
            float tu1 = (float)((cu1 - u0) * invW);
            // v=0 at top (z1), v=1 at bottom (z0)
            float tvTop = (float)((z1 - cz1) * invH);
            float tvBot = (float)((z1 - cz0) * invH);

            if (d.FlipX)
            {
                tu0 = 1.0f - tu0;
                tu1 = 1.0f - tu1;
            }
            if (d.FlipY)
            {
                tvTop = 1.0f - tvTop;
                tvBot = 1.0f - tvBot;
            }

            // Tiny sequence-staggered wall normal offset prevents z-fighting both against the wall and between overlapping decals
            double nOff = 0.22 + (d.SequenceOrder & 31) * 0.004;
            double x0 = start.X + tangent.X * cu0 + normal.X * nOff;
            double y0 = start.Y + tangent.Y * cu0 + normal.Y * nOff;
            double x1 = start.X + tangent.X * cu1 + normal.X * nOff;
            double y1 = start.Y + tangent.Y * cu1 + normal.Y * nOff;

            float light = d.Fullbright ? 256.0f : Math.Clamp((float)side.Sector.LightLevel, 0.0f, 255.0f);
            float r = d.IsShaded ? shade.R / 255.0f : 1.0f;
            float g = d.IsShaded ? shade.G / 255.0f : 1.0f;
            float b = d.IsShaded ? shade.B / 255.0f : 1.0f;
            float shadedFlag = d.IsShaded ? 1.0f : 0.0f;

            var key = (texId, d.IsAdditive);
            if (!m_batches.TryGetValue(key, out var batch))
            {
                batch = new DecalBatch(texId, d.IsAdditive);
                m_batches[key] = batch;
            }
            if (batch.Vertices.Length == 0)
                m_activeBatches.Add(batch);

            DecalVertex vTL = new() { Pos = new((float)x0, (float)y0, (float)cz1), UV = new(tu0, tvTop), R = r, G = g, B = b, A = alpha, Light = light, IsShaded = shadedFlag };
            DecalVertex vTR = new() { Pos = new((float)x1, (float)y1, (float)cz1), UV = new(tu1, tvTop), R = r, G = g, B = b, A = alpha, Light = light, IsShaded = shadedFlag };
            DecalVertex vBL = new() { Pos = new((float)x0, (float)y0, (float)cz0), UV = new(tu0, tvBot), R = r, G = g, B = b, A = alpha, Light = light, IsShaded = shadedFlag };
            DecalVertex vBR = new() { Pos = new((float)x1, (float)y1, (float)cz0), UV = new(tu1, tvBot), R = r, G = g, B = b, A = alpha, Light = light, IsShaded = shadedFlag };

            batch.Vertices.Add(vTL);
            batch.Vertices.Add(vBL);
            batch.Vertices.Add(vTR);
            batch.Vertices.Add(vTR);
            batch.Vertices.Add(vBL);
            batch.Vertices.Add(vBR);
        }

        if (m_activeBatches.Count == 0)
            return;

        var program = m_program.Program;
        program.Bind();
        program.Mvp(renderInfo.Uniforms.Mvp);
        program.MvpNoPitch(renderInfo.Uniforms.MvpNoPitch);
        program.BoundTexture(TextureUnit.Texture0);
        program.GammaCorrection(renderInfo.Uniforms.GammaCorrection);
        program.ColorMix(renderInfo.Uniforms.ColorMix.Global);
        program.ExtraLight(renderInfo.Uniforms.ExtraLightOrColorMapIndex);
        program.LightLevelMix(renderInfo.Uniforms.Mix);
        program.HasInvulnerability(renderInfo.Uniforms.DrawInvulnerability);

        GL.ActiveTexture(TextureUnit.Texture0);
        GL.Disable(EnableCap.CullFace);
        GL.DepthMask(false);
        GL.Enable(EnableCap.Blend);
        GL.Enable(EnableCap.PolygonOffsetFill);
        if (ShaderVars.ReversedZ)
            GL.PolygonOffset(0.002f, 0.002f);
        else
            GL.PolygonOffset(-1f, -1f);

        m_vao.Bind();
        for (int i = 0; i < m_activeBatches.Count; i++)
        {
            var batch = m_activeBatches[i];
            int count = batch.Vertices.Length;
            if (count == 0)
                continue;

            GL.BlendEquation(BlendEquationMode.FuncAdd);
            if (batch.IsAdditive)
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
            else
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

            GL.BindTexture(TextureTarget.Texture2D, batch.TextureId);

            m_vbo.Clear();
            m_vbo.Data.EnsureCapacity(count);
            batch.Vertices.Data.AsSpan(0, count).CopyTo(m_vbo.Data.Data.AsSpan(0, count));
            m_vbo.Data.Length = count;
            m_vbo.SetNotUploaded();
            m_vbo.Bind();
            m_vbo.Upload();

            GL.DrawArrays(PrimitiveType.Triangles, 0, count);
        }

        m_vao.Unbind();
        GL.BindTexture(TextureTarget.Texture2D, 0);
        GL.Disable(EnableCap.PolygonOffsetFill);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(true);
        GL.Enable(EnableCap.CullFace);
        program.Unbind();
    }

    private unsafe int GetOrUploadTexture(string picName)
    {
        if (m_texturesByPic.TryGetValue(picName, out int existing))
            return existing;

        var img = m_archives.ImageRetriever.Get(picName, ResourceNamespace.Graphics)
            ?? m_archives.ImageRetriever.Get(picName, ResourceNamespace.Textures)
            ?? m_archives.ImageRetriever.Get(picName, ResourceNamespace.Sprites);
        if (img == null)
        {
            m_texturesByPic[picName] = 0;
            return 0;
        }

        int texId = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, texId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, texId, $"Decal: {picName}");

        fixed (uint* ptr = img.GetGlTexturePixels(false))
        {
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, img.Width, img.Height, 0,
                PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, (IntPtr)ptr);
        }

        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.BindTexture(TextureTarget.Texture2D, 0);

        m_texturesByPic[picName] = texId;
        return texId;
    }

    public static bool EvaluateDecalAnimation(
        WorldDecal d,
        double ageSec,
        out float alpha,
        out double slideX,
        out double slideY,
        out double scaleXMult,
        out double scaleYMult,
        out Color shade)
    {
        alpha = d.BaseAlpha;
        slideX = 0.0;
        slideY = 0.0;
        scaleXMult = 1.0;
        scaleYMult = 1.0;
        shade = d.ShadeColor;

        if (d.Animator != null)
        {
            var anim = d.Animator;
            if (anim.HasFader && ageSec >= anim.DecayStart)
            {
                if (anim.DecayTime <= 0.001f)
                    return false;
                float frac = (float)((ageSec - anim.DecayStart) / anim.DecayTime);
                if (frac >= 1.0f)
                    return false;
                alpha *= 1.0f - frac;
            }

            if (anim.HasSlider && ageSec >= anim.SlideStart)
            {
                float frac = anim.SlideTime > 0.001f
                    ? Math.Clamp((float)((ageSec - anim.SlideStart) / anim.SlideTime), 0f, 1f)
                    : 1f;
                slideX = anim.SlideDistX * frac;
                slideY = anim.SlideDistY * frac;
            }

            if (anim.HasStretcher && ageSec >= anim.StretchStart)
            {
                float frac = anim.StretchTime > 0.001f
                    ? Math.Clamp((float)((ageSec - anim.StretchStart) / anim.StretchTime), 0f, 1f)
                    : 1f;
                if (anim.HasGoalX && d.BaseXScale > 0.001f)
                    scaleXMult = 1.0 + (anim.GoalX / d.BaseXScale - 1.0) * frac;
                if (anim.HasGoalY && d.BaseYScale > 0.001f)
                    scaleYMult = 1.0 + (anim.GoalY / d.BaseYScale - 1.0) * frac;
            }

            if (anim.HasColorChanger && ageSec >= anim.ColorFadeStart)
            {
                float frac = anim.ColorFadeTime > 0.001f
                    ? Math.Clamp((float)((ageSec - anim.ColorFadeStart) / anim.ColorFadeTime), 0f, 1f)
                    : 1f;
                shade = Color.FromInts(
                    255,
                    (int)(shade.R + (anim.ToColor.R - shade.R) * frac),
                    (int)(shade.G + (anim.ToColor.G - shade.G) * frac),
                    (int)(shade.B + (anim.ToColor.B - shade.B) * frac));
            }
        }

        return alpha > 0.005f;
    }

    public static void ComputeDecalQuadBounds(
        WorldDecal d,
        double anchorZ,
        double slideX,
        double slideY,
        double scaleXMult,
        double scaleYMult,
        out double u0,
        out double u1,
        out double z0,
        out double z1)
    {
        double scaleX = d.BaseXScale * scaleXMult;
        double scaleY = d.BaseYScale * scaleYMult;
        double originU = d.LineU + slideX;
        double originZ = anchorZ + d.AnchorRelativeZ + slideY;

        double leftOff = d.FlipX ? (d.TexWidth - d.LeftOffset) : d.LeftOffset;
        double topOff = d.FlipY ? (d.TexHeight - d.TopOffset) : d.TopOffset;

        u0 = originU - leftOff * scaleX;
        u1 = u0 + d.TexWidth * scaleX;
        z1 = originZ + topOff * scaleY;
        z0 = z1 - d.TexHeight * scaleY;
    }

    public void Dispose()
    {
        if (m_disposed)
            return;
        m_disposed = true;

        m_vao.Dispose();
        m_vbo.Dispose();
        m_program.Dispose();
        foreach (int texId in m_texturesByPic.Values)
        {
            if (texId != 0)
                GL.DeleteTexture(texId);
        }
        m_texturesByPic.Clear();
    }
}
