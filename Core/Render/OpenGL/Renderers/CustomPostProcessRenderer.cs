using System;
using System.Collections.Generic;
using System.Text;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Framebuffer;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Zdoom;
using Helion.World;
using Helion.ZScript.Runtime;
using NLog;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers;

/// <summary>
/// Compiles and runs GLDEFS <c>HardwareShader PostProcess</c> fragment shaders controlled by ZScript
/// <c>Shader.*</c> / <c>PPShader.*</c>. Zero GPU cost when no custom shader is enabled.
/// </summary>
public sealed class CustomPostProcessRenderer : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private const string FullscreenVertexShader = @"#version 330 core
out vec2 TexCoord;
void main()
{
    vec2 pos = vec2((gl_VertexID == 1) ? 3.0 : -1.0, (gl_VertexID == 2) ? 3.0 : -1.0);
    TexCoord = pos * 0.5 + 0.5;
    gl_Position = vec4(pos, 0.0, 1.0);
}
";

    private sealed class CompiledShader : IDisposable
    {
        public readonly int Program;
        public readonly int InputTextureLocation;
        public readonly List<(string Name, string Type, int Location)> Uniforms;
        public readonly bool HasSamplesUniform;
        private bool m_disposed;

        public CompiledShader(int program, int inputTextureLocation, List<(string Name, string Type, int Location)> uniforms)
        {
            Program = program;
            InputTextureLocation = inputTextureLocation;
            Uniforms = uniforms;
            for (int i = 0; i < uniforms.Count; i++)
            {
                if (string.Equals(uniforms[i].Name, "samples", StringComparison.OrdinalIgnoreCase))
                {
                    HasSamplesUniform = true;
                    break;
                }
            }
        }

        public void Dispose()
        {
            if (m_disposed)
                return;
            if (Program != 0)
                GL.DeleteProgram(Program);
            m_disposed = true;
        }
    }

    private readonly ArchiveCollection m_archiveCollection;
    private readonly Dictionary<string, CompiledShader?> m_compiledShaders = new(StringComparer.OrdinalIgnoreCase);
    private GLFramebuffer? m_pingPongFramebuffer;
    private int m_emptyVao;
    private bool m_disposed;

    public CustomPostProcessRenderer(ArchiveCollection archiveCollection)
    {
        m_archiveCollection = archiveCollection;
    }

    public void Apply(IWorld world, GLFramebuffer worldFramebuffer)
    {
        if (m_disposed || worldFramebuffer.IsMainBackBuffer || worldFramebuffer.ColorAttachment0 == null)
            return;

        var ppState = world.ZScriptRuntime?.PostProcessShaders;
        if (ppState == null || !ppState.HasAnyEnabled)
            return;

        var gldefs = m_archiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasPostProcessShaders || gldefs.PostProcessShaderOrder.Count == 0)
            return;

        Dimension dim = worldFramebuffer.Dimension;
        if (!dim.HasPositiveArea)
            return;

        EnsurePingPongFramebuffer(dim, worldFramebuffer.ColorFormat);
        if (m_pingPongFramebuffer == null)
            return;

        if (m_emptyVao == 0)
            m_emptyVao = GL.GenVertexArray();

        bool depthWasEnabled = GL.IsEnabled(EnableCap.DepthTest);
        bool blendWasEnabled = GL.IsEnabled(EnableCap.Blend);
        bool scissorWasEnabled = GL.IsEnabled(EnableCap.ScissorTest);
        bool cullWasEnabled = GL.IsEnabled(EnableCap.CullFace);

        if (depthWasEnabled) GL.Disable(EnableCap.DepthTest);
        if (blendWasEnabled) GL.Disable(EnableCap.Blend);
        if (scissorWasEnabled) GL.Disable(EnableCap.ScissorTest);
        if (cullWasEnabled) GL.Disable(EnableCap.CullFace);

        GLFramebuffer src = worldFramebuffer;
        GLFramebuffer dst = m_pingPongFramebuffer;
        int passesRun = 0;

        GL.BindVertexArray(m_emptyVao);
        GL.Viewport(0, 0, dim.Width, dim.Height);

        for (int i = 0; i < gldefs.PostProcessShaderOrder.Count; i++)
        {
            var def = gldefs.PostProcessShaderOrder[i];
            if (!ppState.TryGetState(def.Name, out var state) || state == null || !state.Enabled)
                continue;

            var compiled = GetOrCompile(def);
            if (compiled == null)
                continue;

            // Avoid blanking the screen if a motion blur pass is enabled before samples is initialized > 0.
            if (compiled.HasSamplesUniform)
            {
                if (!state.IntUniforms.TryGetValue("samples", out int samplesVal) || samplesVal <= 0)
                    continue;
            }

            dst.Bind();
            GL.UseProgram(compiled.Program);

            GL.ActiveTexture(TextureUnit.Texture0);
            src.ColorAttachment0.Bind();
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            if (compiled.InputTextureLocation >= 0)
                GL.Uniform1(compiled.InputTextureLocation, 0);

            UploadUniforms(compiled, state);

            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

            passesRun++;
            (src, dst) = (dst, src);
        }

        GL.BindVertexArray(0);
        GL.UseProgram(0);

        if (passesRun > 0 && ReferenceEquals(src, m_pingPongFramebuffer))
        {
            worldFramebuffer.BindDraw();
            m_pingPongFramebuffer.BindRead();
            GL.BlitFramebuffer(
                0, 0, dim.Width, dim.Height,
                0, 0, dim.Width, dim.Height,
                ClearBufferMask.ColorBufferBit,
                BlitFramebufferFilter.Nearest);
        }

        worldFramebuffer.Bind();

        if (cullWasEnabled) GL.Enable(EnableCap.CullFace);
        if (scissorWasEnabled) GL.Enable(EnableCap.ScissorTest);
        if (blendWasEnabled) GL.Enable(EnableCap.Blend);
        if (depthWasEnabled) GL.Enable(EnableCap.DepthTest);
    }

    private static void UploadUniforms(CompiledShader compiled, PostProcessShaderRuntimeState state)
    {
        for (int i = 0; i < compiled.Uniforms.Count; i++)
        {
            var (name, type, loc) = compiled.Uniforms[i];
            if (loc < 0)
                continue;

            switch (type)
            {
                case "int":
                case "bool":
                {
                    int val = state.IntUniforms.TryGetValue(name, out int iv)
                        ? iv
                        : (state.FloatUniforms.TryGetValue(name, out Vec4F fv) ? (int)MathF.Round(fv.X) : 0);
                    GL.Uniform1(loc, val);
                    break;
                }
                case "float":
                {
                    float val = state.FloatUniforms.TryGetValue(name, out Vec4F fv)
                        ? fv.X
                        : (state.IntUniforms.TryGetValue(name, out int iv) ? iv : 0f);
                    GL.Uniform1(loc, val);
                    break;
                }
                case "vec2":
                {
                    Vec4F v = state.FloatUniforms.TryGetValue(name, out Vec4F fv) ? fv : default;
                    GL.Uniform2(loc, v.X, v.Y);
                    break;
                }
                case "vec3":
                {
                    Vec4F v = state.FloatUniforms.TryGetValue(name, out Vec4F fv) ? fv : default;
                    GL.Uniform3(loc, v.X, v.Y, v.Z);
                    break;
                }
                case "vec4":
                {
                    Vec4F v = state.FloatUniforms.TryGetValue(name, out Vec4F fv) ? fv : default;
                    GL.Uniform4(loc, v.X, v.Y, v.Z, v.W);
                    break;
                }
            }
        }
    }

    private void EnsurePingPongFramebuffer(Dimension dim, PixelInternalFormat colorFormat)
    {
        if (m_pingPongFramebuffer != null &&
            m_pingPongFramebuffer.Dimension == dim &&
            m_pingPongFramebuffer.ColorFormat == colorFormat)
            return;

        m_pingPongFramebuffer?.Dispose();
        m_pingPongFramebuffer = new GLFramebuffer("CustomPostProcess", dim, 1, GLFrameBufferOptions.None, colorFormat: colorFormat);
    }

    private CompiledShader? GetOrCompile(PostProcessShaderDefinition def)
    {
        if (m_compiledShaders.TryGetValue(def.Name, out var existing))
            return existing;

        CompiledShader? compiled = null;
        try
        {
            string normalizedPath = def.ShaderPath.Replace('\\', '/').TrimStart('/');
            var entry = m_archiveCollection.Entries.FindByPath(normalizedPath)
                ?? m_archiveCollection.Entries.FindByPath(def.ShaderPath);
            if (entry == null)
            {
                Log.Warn("GLDEFS post-process shader '{0}' source '{1}' not found.", def.Name, def.ShaderPath);
                m_compiledShaders[def.Name] = null;
                return null;
            }

            string body = entry.ReadDataAsString();
            string fragmentSource = BuildFragmentSource(def, body);

            int vs = CompileStage(ShaderType.VertexShader, FullscreenVertexShader, def.Name);
            int fs = CompileStage(ShaderType.FragmentShader, fragmentSource, def.Name);
            if (vs == 0 || fs == 0)
            {
                if (vs != 0) GL.DeleteShader(vs);
                if (fs != 0) GL.DeleteShader(fs);
                m_compiledShaders[def.Name] = null;
                return null;
            }

            int program = GL.CreateProgram();
            GL.AttachShader(program, vs);
            GL.AttachShader(program, fs);
            GL.LinkProgram(program);
            GL.DetachShader(program, vs);
            GL.DetachShader(program, fs);
            GL.DeleteShader(vs);
            GL.DeleteShader(fs);

            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linkStatus);
            if (linkStatus == 0)
            {
                string log = GL.GetProgramInfoLog(program);
                Log.Warn("Failed linking GLDEFS post-process shader '{0}': {1}", def.Name, log);
                GL.DeleteProgram(program);
                m_compiledShaders[def.Name] = null;
                return null;
            }

            int inputTexLoc = GL.GetUniformLocation(program, "InputTexture");
            var uniformList = new List<(string Name, string Type, int Location)>(def.Uniforms.Count);
            for (int i = 0; i < def.Uniforms.Count; i++)
            {
                var u = def.Uniforms[i];
                int loc = GL.GetUniformLocation(program, u.Name);
                uniformList.Add((u.Name, u.Type.ToLowerInvariant(), loc));
            }

            compiled = new CompiledShader(program, inputTexLoc, uniformList);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Exception compiling GLDEFS post-process shader '{0}'.", def.Name);
            compiled = null;
        }

        m_compiledShaders[def.Name] = compiled;
        return compiled;
    }

    private static string BuildFragmentSource(PostProcessShaderDefinition def, string body)
    {
        var sb = new StringBuilder(body.Length + 512);
        sb.AppendLine("#version 330 core");

        if (!body.Contains("TexCoord", StringComparison.Ordinal) || !body.Contains("in vec2 TexCoord", StringComparison.Ordinal))
            sb.AppendLine("in vec2 TexCoord;");
        if (!body.Contains("out vec4 FragColor", StringComparison.Ordinal))
            sb.AppendLine("out vec4 FragColor;");
        if (!body.Contains("uniform sampler2D InputTexture", StringComparison.Ordinal))
            sb.AppendLine("uniform sampler2D InputTexture;");

        for (int i = 0; i < def.Uniforms.Count; i++)
        {
            var u = def.Uniforms[i];
            string decl = $"uniform {u.Type} {u.Name};";
            if (!body.Contains($"uniform {u.Type} {u.Name}", StringComparison.Ordinal))
                sb.AppendLine(decl);
        }

        // Strip any leading #version directive from the .fp body if present.
        string trimmed = body.TrimStart();
        if (trimmed.StartsWith("#version", StringComparison.Ordinal))
        {
            int nl = trimmed.IndexOf('\n');
            trimmed = nl >= 0 ? trimmed[(nl + 1)..] : string.Empty;
        }

        sb.AppendLine(trimmed);
        return sb.ToString();
    }

    private static int CompileStage(ShaderType type, string source, string label)
    {
        int shader = GL.CreateShader(type);
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int status);
        if (status == 0)
        {
            string log = GL.GetShaderInfoLog(shader);
            Log.Warn("Failed compiling {0} for GLDEFS post-process shader '{1}': {2}", type, label, log);
            GL.DeleteShader(shader);
            return 0;
        }
        return shader;
    }

    public void Dispose()
    {
        if (m_disposed)
            return;

        foreach (var shader in m_compiledShaders.Values)
            shader?.Dispose();
        m_compiledShaders.Clear();

        m_pingPongFramebuffer?.Dispose();
        m_pingPongFramebuffer = null;

        if (m_emptyVao != 0)
        {
            GL.DeleteVertexArray(m_emptyVao);
            m_emptyVao = 0;
        }

        m_disposed = true;
    }
}
