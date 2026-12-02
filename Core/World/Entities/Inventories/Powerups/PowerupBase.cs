using Helion.Graphics;
using Helion.Models;
using Helion.Util;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Players;
using System;
using System.Globalization;

namespace Helion.World.Entities.Inventories.Powerups;

public class PowerupBase : IPowerup
{
    public EntityDefinition EntityDefinition { get; private set; }
    public PowerupType PowerupType { get; private set; }
    public Color? DrawColor { get; private set; }
    public float DrawAlpha { get; private set; }
    public bool DrawPowerupEffect { get; private set; } = true;
    public bool DrawEffectActive { get; private set; } = true;
    public PowerupEffectType EffectType { get; private set; } = PowerupEffectType.None;
    public int Ticks => m_tics;
    public int EffectTicks => m_effectTics;
    public void SetEffectTics(int tics) => m_tics = Math.Max(0, tics);
    public readonly Color? PowerupColor;
    public readonly float PowerupAlpha;

    private const int BerserkEffectTicks = 766;

    private readonly Player m_player;
    private readonly EntityDefinition? m_giverDef;
    private int m_tics;
    private int m_effectTics;
    private float m_subAlpha;
    private int m_regenCounter;
    private bool m_grantedFlight;

    public PowerupBase(Player player, EntityDefinition definition, PowerupType type, EntityDefinition? giverDef = null)
    {
        m_player = player;
        m_giverDef = giverDef;
        EntityDefinition = definition;
        PowerupType = type;

        var colorProp = giverDef?.Properties.Powerup.Color ?? EntityDefinition.Properties.Powerup.Color;
        if (colorProp != null && !colorProp.Color.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            PowerupColor = GetColor(colorProp);
            DrawColor = PowerupColor;
            PowerupAlpha = (float)colorProp.Alpha;
            DrawAlpha = PowerupAlpha;
        }

        SetTics();
        InitType();

        var colormapProp = giverDef?.Properties.Powerup.Colormap ?? EntityDefinition.Properties.Powerup.Colormap;
        if (colormapProp != null)
            EffectType = PowerupEffectType.ColorMap;
        else if (DrawColor.HasValue)
            EffectType = PowerupEffectType.Color;
    }

    public PowerupBase(Player player, EntityDefinition definition, PowerupModel model)
    {
        m_player = player;
        EntityDefinition = definition;
        PowerupType = (PowerupType)model.PowerupType;
        PowerupColor = ColorModel.ToColor(model.PowerupColor);
        DrawColor = ColorModel.ToColor(model.DrawColor);
        DrawAlpha = model.DrawAlpha;
        DrawPowerupEffect = model.DrawPowerupEffect;
        DrawEffectActive = model.DrawEffectActive;
        EffectType = (PowerupEffectType)model.EffectType;
        m_tics = model.Tics;
        m_effectTics = model.EffectTics;
        m_subAlpha = model.SubAlpha;
        PowerupAlpha = model.PowerupAlpha;
    }

    public PowerupModel ToPowerupModel()
    {
        return new PowerupModel()
        {
            Name = EntityDefinition.Name.ToString(),
            PowerupType = (int)PowerupType,
            PowerupColor = ColorModel.ToColorModel(PowerupColor),
            DrawColor = ColorModel.ToColorModel(DrawColor),
            DrawAlpha = DrawAlpha,
            DrawPowerupEffect = DrawPowerupEffect,
            DrawEffectActive = DrawEffectActive,
            EffectType = (int)EffectType,
            Tics = m_tics,
            EffectTics = m_effectTics,
            SubAlpha = m_subAlpha,
            PowerupAlpha = PowerupAlpha
        };
    }

    private int GetEffectiveDuration()
    {
        if (m_giverDef != null && m_giverDef.Properties.Powerup.Duration != 0)
            return m_giverDef.Properties.Powerup.Duration;
        int d = EntityDefinition.Properties.Powerup.Duration;
        return d != 0 ? d : -30;
    }

    private void SetTics()
    {
        int duration = GetEffectiveDuration();
        if (duration < 0)
            m_tics = -duration * (int)Constants.TicksPerSecond;
        else
            m_tics = duration;

        if (PowerupType == PowerupType.Strength)
        {
            m_effectTics = BerserkEffectTicks;
            m_subAlpha = DrawAlpha / BerserkEffectTicks;
        }
        else
        {
            m_effectTics = m_tics;
        }
    }

    public double GetDamageFactor(string? customDamageType)
    {
        double factor = GetFactorFromDef(EntityDefinition, customDamageType);
        if (Math.Abs(factor - 1.0) > 1e-6)
            return factor;
        if (m_giverDef != null)
            return GetFactorFromDef(m_giverDef, customDamageType);
        return 1.0;
    }

    private static double GetFactorFromDef(EntityDefinition def, string? customDamageType)
    {
        var factors = def.Properties.DamageFactors;
        if (factors != null)
        {
            if (!string.IsNullOrEmpty(customDamageType) && factors.TryGetValue(customDamageType, out double typed))
                return typed;
            if (factors.TryGetValue("Normal", out double normal))
                return normal;
        }
        if (Math.Abs(def.Properties.DamageFactor - 1.0) > 1e-6)
            return def.Properties.DamageFactor;
        return 1.0;
    }

    public double GetSpeedMultiplier()
    {
        double speed = m_giverDef != null && m_giverDef.Properties.MonsterMovementSpeed > 0 && Math.Abs(m_giverDef.Properties.MonsterMovementSpeed - 1.0) > 1e-6
            ? m_giverDef.Properties.MonsterMovementSpeed
            : EntityDefinition.Properties.MonsterMovementSpeed;
        return speed > 0 ? speed : 1.5;
    }

    private static Color? GetColor(PowerupColor color)
    {
        if (color.Color.Length < 8)
            return null;

        if (!int.TryParse(color.Color.AsSpan(0, 2), NumberStyles.HexNumber, null, out int r))
            return null;
        if (!int.TryParse(color.Color.AsSpan(3, 2), NumberStyles.HexNumber, null, out int g))
            return null;
        if (!int.TryParse(color.Color.AsSpan(6, 2), NumberStyles.HexNumber, null, out int b))
            return null;

        return Color.FromInts(0, r, g, b);
    }

    public virtual InventoryTickStatus Tick(Player player)
    {
        if (PowerupType == PowerupType.Strength)
            m_tics++;
        else
            m_tics--;

        m_effectTics--;

        if (m_effectTics > 0)
        {
            CheckDrawPowerupEffect();
        }
        else
        {
            DrawEffectActive = false;
            DrawColor = null;
        }

        if (PowerupType == PowerupType.Regeneration && !player.IsDead())
        {
            m_regenCounter++;
            if (m_regenCounter >= (int)Constants.TicksPerSecond)
            {
                m_regenCounter = 0;
                double strength = m_giverDef?.Properties.Powerup.Strength > 0
                    ? m_giverDef.Properties.Powerup.Strength
                    : EntityDefinition.Properties.Powerup.Strength;
                int heal = Math.Max(1, (int)Math.Round(strength > 0 ? strength : 5));
                int maxHealth = Math.Max(player.Properties.Player.MaxHealth, 100);
                if (player.Health < maxHealth)
                    player.Health = Math.Min(maxHealth, player.Health + heal);
            }
        }

        if (m_tics <= 0)
        {
            Destroy();
            return InventoryTickStatus.Destroy;
        }

        return InventoryTickStatus.Continue;
    }

    private void CheckDrawPowerupEffect()
    {
        if (PowerupType == PowerupType.Strength && PowerupColor.HasValue)
        {
            DrawAlpha -= m_subAlpha;
            return;
        }

        DrawPowerupEffect = m_effectTics > 128 || (m_effectTics & 8) > 0;
    }

    private void InitType()
    {
        if (PowerupType == PowerupType.Invisibility)
        {
            m_player.Flags.SetShadow();
        }
        else if (PowerupType == PowerupType.Flight)
        {
            if (!m_player.Flags.NoGravity())
            {
                m_player.Flags.SetNoGravity();
                m_grantedFlight = true;
            }
        }
        else if (PowerupType == PowerupType.Invulnerable)
        {
            EntityDefinition.Properties.Powerup.Color = new PowerupColor("00 00 00");
            EntityDefinition.Properties.Powerup.Colormap = new PowerupColorMap((0, 0, 0, 0));
        }
    }

    public void Destroy()
    {
        if (PowerupType == PowerupType.Invisibility)
            m_player.Flags.ClearShadow();
        else if (PowerupType == PowerupType.Flight && m_grantedFlight)
        {
            m_player.Flags.ClearNoGravity();
            m_grantedFlight = false;
        }
    }

    public void Reset()
    {
        SetTics();

        DrawEffectActive = true;
        DrawColor = PowerupColor;
        DrawAlpha = PowerupAlpha;
    }
}
