using System;
using Helion.Geometry.Vectors;

namespace Helion.World.Particles;

public struct WorldParticle
{
    public Vec3F Position;
    public Vec3F PrevPosition;
    public Vec3F Velocity;
    public Vec3F Accel;
    public Vec3F Color;
    public float Size;
    public float SizeStep;
    public float Alpha;
    public float FadeStep;
    public int TicsLeft;
    public bool Fullbright;
    public bool NoTimeFreeze;
}

/// <summary>
/// Allocation-free fixed-capacity particle pool backing ZScript/DECORATE A_SpawnParticle
/// (e.g. Doom EXP _ZTracer / MonsterTracer bullet trails and Ice shatter effects).
/// </summary>
public sealed class WorldParticleManager
{
    public const int MaxParticles = 4096;

    private readonly WorldParticle[] m_particles = new WorldParticle[MaxParticles];
    private int m_count;
    private int m_overwriteCursor;

    public int Count => m_count;
    public ReadOnlySpan<WorldParticle> ActiveParticles => m_particles.AsSpan(0, m_count);

    public void Clear()
    {
        m_count = 0;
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
        bool noTimeFreeze)
    {
        if (lifetime <= 0 || alpha <= 0f || size <= 0f)
            return;

        int slot;
        if (m_count < MaxParticles)
        {
            slot = m_count++;
        }
        else
        {
            slot = m_overwriteCursor;
            m_overwriteCursor = (m_overwriteCursor + 1) % MaxParticles;
        }

        ref var p = ref m_particles[slot];
        p.Position = pos;
        p.PrevPosition = pos;
        p.Velocity = vel;
        p.Accel = accel;
        p.Color = color;
        p.Size = size;
        p.SizeStep = sizeStep;
        p.Alpha = Math.Clamp(alpha, 0f, 1f);
        p.FadeStep = fadeStep;
        p.TicsLeft = lifetime;
        p.Fullbright = fullbright;
        p.NoTimeFreeze = noTimeFreeze;
    }

    public void Tick(bool globalFreeze)
    {
        for (int i = m_count - 1; i >= 0; i--)
        {
            ref var p = ref m_particles[i];
            if (globalFreeze && !p.NoTimeFreeze)
            {
                p.PrevPosition = p.Position;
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

            if (p.Alpha <= 0f || p.Size <= 0f)
                RemoveAtSwap(i);
        }
    }

    private void RemoveAtSwap(int index)
    {
        m_count--;
        if (index < m_count)
            m_particles[index] = m_particles[m_count];
    }
}
