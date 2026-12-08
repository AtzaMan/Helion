using Helion.Graphics;
using Helion.Models;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Players;
using System;
using System.Globalization;

namespace Helion.World.Entities.Inventories.Powerups;

public class PowerupBase : IPowerup
{
    public EntityDefinition EntityDefinition { get; private set; }
    public EntityDefinition? GiverDefinition => m_giverDef;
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
    private bool m_grantedReflective;

    public PowerupBase(Player player, EntityDefinition definition, PowerupType type, EntityDefinition? giverDef = null)
    {
        m_player = player;
        m_giverDef = giverDef;
        EntityDefinition = definition;
        PowerupType = type;

        bool giverSpecifiesVisual = giverDef != null &&
            (giverDef.Properties.Powerup.Color != null || giverDef.Properties.Powerup.Colormap != null);
        var colorProp = giverSpecifiesVisual ? giverDef!.Properties.Powerup.Color : EntityDefinition.Properties.Powerup.Color;
        var colormapProp = giverSpecifiesVisual ? giverDef!.Properties.Powerup.Colormap : EntityDefinition.Properties.Powerup.Colormap;

        if (colorProp != null)
        {
            if (colorProp.Color.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                EffectType = PowerupEffectType.None;
            }
            else if (colorProp.Color.Equals("InverseMap", StringComparison.OrdinalIgnoreCase))
            {
                EffectType = PowerupEffectType.ColorMap;
            }
            else if (TryGetNamedColormapTint(colorProp.Color, out Color namedTint, out float namedAlpha))
            {
                PowerupColor = namedTint;
                DrawColor = namedTint;
                PowerupAlpha = namedAlpha;
                DrawAlpha = namedAlpha;
                EffectType = PowerupEffectType.Color;
            }
            else if (colorProp.Alpha > 0)
            {
                PowerupColor = GetColor(colorProp);
                if (PowerupColor.HasValue)
                {
                    DrawColor = PowerupColor;
                    PowerupAlpha = (float)colorProp.Alpha;
                    DrawAlpha = PowerupAlpha;
                    EffectType = PowerupEffectType.Color;
                }
            }
        }
        else if (colormapProp != null)
        {
            ApplyColormapVisual(colormapProp, out PowerupColor, out PowerupAlpha);
            DrawColor = PowerupColor;
            DrawAlpha = PowerupAlpha;
        }

        SetTics();
        InitType();
    }

    public PowerupBase(Player player, EntityDefinition definition, PowerupModel model, EntityDefinition? giverDef = null)
    {
        m_player = player;
        m_giverDef = giverDef;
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
        PowerupAlpha = model.PowerupAlpha;
        m_subAlpha = PowerupType == PowerupType.Strength && PowerupAlpha > 0
            ? PowerupAlpha / BerserkEffectTicks
            : model.SubAlpha;
        m_grantedReflective = model.GrantedReflective;
        if (m_grantedReflective)
            m_player.ZDoomFlags |= ZDoomEntityFlags.Reflective;
        if (PowerupType is PowerupType.Invisibility or PowerupType.Flight)
            InitType();
    }

    /// <summary>
    /// Threshold (~66.6 hours in tics) identifying level-long permanent powerups authored with ZDoom's
    /// <c>Powerup.Duration 0xFFFFFF</c> idiom (e.g. passive upgrades and miniboss rewards) even after Save/Load.
    /// </summary>
    public const int PermanentDurationThresholdTics = 0x7FFFFF;

    public static bool HasPersistentPowerFlag(IPowerup powerup)
    {
        const ZDoomEntityFlags persistentFlag = ZDoomEntityFlags.InventoryPersistentPower;
        return (powerup.EntityDefinition.ZDoomFlags & persistentFlag) != 0 ||
               (powerup.GiverDefinition != null && (powerup.GiverDefinition.ZDoomFlags & persistentFlag) != 0);
    }

    public static bool IsPersistentAcrossRespawn(IPowerup powerup)
    {
        if (powerup.Ticks <= 0)
            return false;

        if (HasPersistentPowerFlag(powerup))
            return true;

        if (powerup.PowerupType == PowerupType.Strength)
            return false;

        return powerup.Ticks >= PermanentDurationThresholdTics ||
               ComputeDurationTics(powerup.EntityDefinition, powerup.GiverDefinition) >= PermanentDurationThresholdTics;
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
            PowerupAlpha = PowerupAlpha,
            GrantedReflective = m_grantedReflective
        };
    }

    public static int ComputeDurationTics(EntityDefinition definition, EntityDefinition? giverDef)
    {
        int duration = giverDef != null && giverDef.Properties.Powerup.Duration != 0
            ? giverDef.Properties.Powerup.Duration
            : definition.Properties.Powerup.Duration;
        if (duration == 0)
            duration = -30;
        return duration < 0 ? -duration * (int)Constants.TicksPerSecond : duration;
    }

    private int GetEffectiveDuration()
    {
        if (m_giverDef != null && m_giverDef.Properties.Powerup.Duration != 0)
            return m_giverDef.Properties.Powerup.Duration;
        int d = EntityDefinition.Properties.Powerup.Duration;
        return d != 0 ? d : -30;
    }

    private PowerupModeType GetEffectiveMode()
    {
        if (m_giverDef != null && m_giverDef.Properties.Powerup.Mode != PowerupModeType.None)
            return m_giverDef.Properties.Powerup.Mode;
        return EntityDefinition.Properties.Powerup.Mode;
    }

    private void ApplyColormapVisual(PowerupColorMap colormap, out Color? color, out float alpha)
    {
        color = null;
        alpha = 0f;

        // DecoratePropertyParser stores 6-arg Powerup.Colormap(start, end) with Destination=start, Source=end (Source.A=255),
        // and 3-arg Powerup.Colormap(dest) with Source.A=0 and Destination=dest.
        if (colormap.Source.A > 0)
        {
            int startLum = colormap.Destination.R + colormap.Destination.G + colormap.Destination.B;
            int endLum = colormap.Source.R + colormap.Source.G + colormap.Source.B;
            if (startLum > endLum)
            {
                EffectType = PowerupEffectType.ColorMap;
                return;
            }

            // Non-inverted 6-arg tinted colormap
            if (colormap.Source.R != colormap.Source.G || colormap.Source.G != colormap.Source.B)
            {
                color = Color.FromInts(0, colormap.Source.R, colormap.Source.G, colormap.Source.B);
                alpha = 0.2f;
                EffectType = PowerupEffectType.Color;
            }
            return;
        }

        // Non-inverted 3-arg colormap (0,0,0 -> Destination): neutral greyscale (e.g. 1.0,1.0,1.0) must not trigger
        // the inverted invulnerability colormap; chromatic tints render as a subtle screen tint.
        if (colormap.Destination.R != colormap.Destination.G || colormap.Destination.G != colormap.Destination.B)
        {
            color = Color.FromInts(0, colormap.Destination.R, colormap.Destination.G, colormap.Destination.B);
            alpha = 0.2f;
            EffectType = PowerupEffectType.Color;
        }
    }

    private static bool TryGetNamedColormapTint(string name, out Color color, out float alpha)
    {
        if (name.Equals("GoldMap", StringComparison.OrdinalIgnoreCase))
        {
            color = Color.FromInts(0, 255, 200, 0);
            alpha = 0.25f;
            return true;
        }
        if (name.Equals("RedMap", StringComparison.OrdinalIgnoreCase))
        {
            color = Color.FromInts(0, 255, 0, 0);
            alpha = 0.25f;
            return true;
        }
        if (name.Equals("GreenMap", StringComparison.OrdinalIgnoreCase))
        {
            color = Color.FromInts(0, 0, 255, 0);
            alpha = 0.25f;
            return true;
        }
        if (name.Equals("BlueMap", StringComparison.OrdinalIgnoreCase))
        {
            color = Color.FromInts(0, 0, 0, 255);
            alpha = 0.25f;
            return true;
        }

        color = default;
        alpha = 0f;
        return false;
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
            m_subAlpha = PowerupAlpha / BerserkEffectTicks;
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
        var span = color.Color.AsSpan().Trim();
        if (span.Length >= 8 && span[2] == ' ' && span[5] == ' ')
        {
            if (int.TryParse(span.Slice(0, 2), NumberStyles.HexNumber, null, out int r) &&
                int.TryParse(span.Slice(3, 2), NumberStyles.HexNumber, null, out int g) &&
                int.TryParse(span.Slice(6, 2), NumberStyles.HexNumber, null, out int b))
                return Color.FromInts(0, r, g, b);
            return null;
        }

        if (span.Length == 6)
        {
            if (int.TryParse(span.Slice(0, 2), NumberStyles.HexNumber, null, out int r) &&
                int.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, null, out int g) &&
                int.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, null, out int b))
                return Color.FromInts(0, r, g, b);
        }

        return null;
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
            DrawAlpha = 0f;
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
            DrawAlpha = Math.Clamp(PowerupAlpha * (m_effectTics / (float)BerserkEffectTicks), 0f, PowerupAlpha);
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
            if (GetEffectiveMode() == PowerupModeType.Reflective && (m_player.ZDoomFlags & ZDoomEntityFlags.Reflective) == 0)
            {
                m_player.ZDoomFlags |= ZDoomEntityFlags.Reflective;
                m_grantedReflective = true;
            }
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
        else if (PowerupType == PowerupType.Invulnerable && m_grantedReflective)
        {
            m_player.ZDoomFlags &= ~ZDoomEntityFlags.Reflective;
            m_grantedReflective = false;
        }
    }

    public void Reset()
    {
        DrawPowerupEffect = true;
        DrawEffectActive = true;
        DrawColor = PowerupColor;
        DrawAlpha = PowerupAlpha;
        SetTics();
    }
}
