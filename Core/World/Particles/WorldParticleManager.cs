using System;
using Helion.Geometry.Vectors;
using Helion.Resources.Definitions.Decorate.Properties.Enums;

namespace Helion.World.Particles;

public struct WorldParticle
{
    public Vec3F Position;
    public Vec3F PrevPosition;
    public Vec3F Velocity;
    public Vec3F Accel;
    public Vec3F Color;
    public string? TextureName;
    public RenderStyle RenderStyle;
    public float Size;
    public float SizeStep;
    public float Alpha;
    public float FadeStep;
    public float RollRadians;
    public float PrevRollRadians;
    public float RollVelRadians;
    public float RollAccelRadians;
    public int TicsLeft;
    public bool Fullbright;
    public bool NoTimeFreeze;
    public bool UseSpriteOffsets;
}

/// <summary>
/// Allocation-free fixed-capacity particle pool backing ZScript/DECORATE A_SpawnParticle,
/// A_SpawnParticleEx, and Level.SpawnParticle (both solid point particles and textured particles).
/// </summary>
public sealed class WorldParticleManager
{
    public const int MaxParticles = 4096;

    private readonly WorldParticle[] m_particles = new WorldParticle[MaxParticles];
    private int m_count;
    private int m_texturedCount;
    private int m_overwriteCursor;

    public int Count => m_count;
    public bool HasTexturedParticles => m_texturedCount > 0;
    public bool HasUntexturedParticles => m_count > m_texturedCount;
    public ReadOnlySpan<WorldParticle> ActiveParticles => m_particles.AsSpan(0, m_count);

    public void Clear()
    {
        m_count = 0;
        m_texturedCount = 0;
        m_overwriteCursor = 0;
    }

    public void Spawn(
        in Vec3F pos,
        in Vec3F vel,
        in Vec3F accel,
        in Vec3F color,
        float size,
        float sizeStep,
        float alpha,
        float fadeStep,
        int lifetime,
        bool fullbright,
        bool noTimeFreeze,
        string? textureName = null,
        RenderStyle renderStyle = RenderStyle.Translucent,
        float startRollRadians = 0f,
        float rollVelRadians = 0f,
        float rollAccelRadians = 0f,
        bool useSpriteOffsets = false)
    {
        if (lifetime <= 0 || alpha <= 0f || size <= 0f)
            return;

        bool isTextured = !string.IsNullOrEmpty(textureName);
        int slot;
        if (m_count < MaxParticles)
        {
            slot = m_count++;
            if (isTextured)
                m_texturedCount++;
        }
        else
        {
            slot = m_overwriteCursor;
            m_overwriteCursor = (m_overwriteCursor + 1) % MaxParticles;
            bool wasTextured = !string.IsNullOrEmpty(m_particles[slot].TextureName);
            if (wasTextured != isTextured)
                m_texturedCount += isTextured ? 1 : -1;
        }

        ref var p = ref m_particles[slot];
        p.Position = pos;
        p.PrevPosition = pos;
        p.Velocity = vel;
        p.Accel = accel;
        p.Color = color;
        p.TextureName = textureName;
        p.RenderStyle = renderStyle;
        p.Size = size;
        p.SizeStep = sizeStep;
        p.Alpha = Math.Clamp(alpha, 0f, 1f);
        p.FadeStep = fadeStep;
        p.RollRadians = startRollRadians;
        p.PrevRollRadians = startRollRadians;
        p.RollVelRadians = rollVelRadians;
        p.RollAccelRadians = rollAccelRadians;
        p.TicsLeft = lifetime;
        p.Fullbright = fullbright;
        p.NoTimeFreeze = noTimeFreeze;
        p.UseSpriteOffsets = useSpriteOffsets;
    }

    public void Tick(bool globalFreeze)
    {
        for (int i = m_count - 1; i >= 0; i--)
        {
            ref var p = ref m_particles[i];
            if (globalFreeze && !p.NoTimeFreeze)
            {
                p.PrevPosition = p.Position;
                p.PrevRollRadians = p.RollRadians;
                continue;
            }

            p.TicsLeft--;
            if (p.TicsLeft <= 0)
            {
                RemoveAtSwap(i);
                continue;
            }

            p.PrevPosition = p.Position;
            p.Position += p.Velocity;
            p.Velocity += p.Accel;
            p.Alpha -= p.FadeStep;
            p.Size += p.SizeStep;
            p.PrevRollRadians = p.RollRadians;
            p.RollRadians += p.RollVelRadians;
            p.RollVelRadians += p.RollAccelRadians;

            if (p.Alpha <= 0f || p.Size <= 0f)
                RemoveAtSwap(i);
        }
    }

    private void RemoveAtSwap(int index)
    {
        if (!string.IsNullOrEmpty(m_particles[index].TextureName))
            m_texturedCount--;
        m_count--;
        if (index < m_count)
            m_particles[index] = m_particles[m_count];
    }
}
