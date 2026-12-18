using System;
using System.Collections.Generic;
using Helion.Geometry.Vectors;

namespace Helion.ZScript.Runtime;

public sealed class PostProcessShaderRuntimeState
{
    public bool Enabled { get; set; }
    public Dictionary<string, Vec4F> FloatUniforms { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> IntUniforms { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Tracks per-world runtime state for GLDEFS HardwareShader PostProcess passes controlled via
/// ZScript <c>Shader.*</c> and <c>PPShader.*</c>.
/// </summary>
public sealed class ZScriptPostProcessState
{
    private readonly Dictionary<string, PostProcessShaderRuntimeState> m_shaders = new(StringComparer.OrdinalIgnoreCase);
    private int m_enabledCount;

    public bool HasAnyEnabled => m_enabledCount > 0;

    public void SetEnabled(string? shaderName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
            return;

        if (!m_shaders.TryGetValue(shaderName, out var state))
        {
            if (!enabled)
                return;
            state = new PostProcessShaderRuntimeState();
            m_shaders[shaderName] = state;
        }

        if (state.Enabled == enabled)
            return;

        state.Enabled = enabled;
        m_enabledCount += enabled ? 1 : -1;
        if (m_enabledCount < 0)
            m_enabledCount = 0;
    }

    public bool IsEnabled(string? shaderName) =>
        !string.IsNullOrWhiteSpace(shaderName) &&
        m_shaders.TryGetValue(shaderName, out var state) &&
        state.Enabled;

    public void SetUniform1f(string? shaderName, string? uniformName, float value)
    {
        if (string.IsNullOrWhiteSpace(shaderName) || string.IsNullOrWhiteSpace(uniformName))
            return;

        var state = GetOrCreate(shaderName);
        state.FloatUniforms[uniformName] = new Vec4F(value, 0f, 0f, 0f);
        state.IntUniforms[uniformName] = (int)MathF.Round(value);
    }

    public void SetUniform2f(string? shaderName, string? uniformName, float x, float y)
    {
        if (string.IsNullOrWhiteSpace(shaderName) || string.IsNullOrWhiteSpace(uniformName))
            return;

        var state = GetOrCreate(shaderName);
        state.FloatUniforms[uniformName] = new Vec4F(x, y, 0f, 0f);
    }

    public void SetUniform3f(string? shaderName, string? uniformName, float x, float y, float z)
    {
        if (string.IsNullOrWhiteSpace(shaderName) || string.IsNullOrWhiteSpace(uniformName))
            return;

        var state = GetOrCreate(shaderName);
        state.FloatUniforms[uniformName] = new Vec4F(x, y, z, 0f);
    }

    public void SetUniform1i(string? shaderName, string? uniformName, int value)
    {
        if (string.IsNullOrWhiteSpace(shaderName) || string.IsNullOrWhiteSpace(uniformName))
            return;

        var state = GetOrCreate(shaderName);
        state.IntUniforms[uniformName] = value;
        state.FloatUniforms[uniformName] = new Vec4F(value, 0f, 0f, 0f);
    }

    public bool TryGetState(string shaderName, out PostProcessShaderRuntimeState? state) =>
        m_shaders.TryGetValue(shaderName, out state);

    public void Clear()
    {
        m_shaders.Clear();
        m_enabledCount = 0;
    }

    private PostProcessShaderRuntimeState GetOrCreate(string shaderName)
    {
        if (!m_shaders.TryGetValue(shaderName, out var state))
        {
            state = new PostProcessShaderRuntimeState();
            m_shaders[shaderName] = state;
        }
        return state;
    }
}
