using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Models;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Players;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Helion.World.Entities.Inventories.Powerups;

public class PowerupBase : IPowerup
{
    public EntityDefinition PowerupDefinition { get; private set; }
    public EntityDefinition? ItemDefinition { get; private set; }
    public EntityDefinition? GiverDefinition => m_giverDef;
    public Player Owner => m_player;
    public Helion.ZScript.Runtime.ZScriptObject? ScriptInstance { get; private set; }
    public PowerupType PowerupType { get; private set; }
    public Color? DrawColor { get; private set; }
    public float DrawAlpha { get; private set; }
    public bool DrawPowerupEffect { get; private set; } = true;
    public bool DrawEffectActive { get; private set; } = true;
    public PowerupEffectType EffectType { get; private set; } = PowerupEffectType.None;
    public Vec3F ColorMapStart { get; private set; }
    public Vec3F ColorMapEnd { get; private set; }
    public bool IsInverseColorMap { get; private set; }
    public bool NoScreenBlink { get; private set; }
    public int Ticks => m_tics;
    public int EffectTicks => m_effectTics;
    public void SetEffectTics(int tics) => m_tics = Math.Max(0, tics);
    public readonly Color? PowerupColor;
    public readonly float PowerupAlpha;

    private const int BerserkEffectTicks = 766;

    private static readonly Dictionary<string, Color> NamedPowerupColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Red"] = Color.FromInts(0, 255, 0, 0),
        ["Green"] = Color.FromInts(0, 0, 255, 0),
        ["Blue"] = Color.FromInts(0, 0, 0, 255),
        ["Yellow"] = Color.FromInts(0, 255, 255, 0),
        ["Cyan"] = Color.FromInts(0, 0, 255, 255),
        ["Aqua"] = Color.FromInts(0, 0, 255, 255),
        ["Magenta"] = Color.FromInts(0, 255, 0, 255),
        ["Fuchsia"] = Color.FromInts(0, 255, 0, 255),
        ["White"] = Color.FromInts(0, 255, 255, 255),
        ["Black"] = Color.FromInts(0, 0, 0, 0),
        ["Gray"] = Color.FromInts(0, 128, 128, 128),
        ["Grey"] = Color.FromInts(0, 128, 128, 128),
        ["DarkGray"] = Color.FromInts(0, 64, 64, 64),
        ["DarkGrey"] = Color.FromInts(0, 64, 64, 64),
        ["LightGray"] = Color.FromInts(0, 192, 192, 192),
        ["LightGrey"] = Color.FromInts(0, 192, 192, 192),
        ["Silver"] = Color.FromInts(0, 192, 192, 192),
        ["Gold"] = Color.FromInts(0, 255, 215, 0),
        ["Orange"] = Color.FromInts(0, 255, 165, 0),
        ["Purple"] = Color.FromInts(0, 128, 0, 128),
        ["Violet"] = Color.FromInts(0, 238, 130, 238),
        ["Brown"] = Color.FromInts(0, 165, 42, 42),
        ["DarkBrown"] = Color.FromInts(0, 101, 67, 33),
        ["Tan"] = Color.FromInts(0, 210, 180, 140),
        ["Brick"] = Color.FromInts(0, 178, 34, 34),
        ["Cream"] = Color.FromInts(0, 255, 253, 208),
        ["Olive"] = Color.FromInts(0, 128, 128, 0),
        ["Teal"] = Color.FromInts(0, 0, 128, 128),
        ["Navy"] = Color.FromInts(0, 0, 0, 128),
        ["Maroon"] = Color.FromInts(0, 128, 0, 0),
        ["Lime"] = Color.FromInts(0, 0, 255, 0),
        ["Pink"] = Color.FromInts(0, 255, 192, 203),
        ["DarkRed"] = Color.FromInts(0, 139, 0, 0),
        ["DarkGreen"] = Color.FromInts(0, 0, 100, 0),
        ["DarkBlue"] = Color.FromInts(0, 0, 0, 139),
        ["LightBlue"] = Color.FromInts(0, 173, 216, 230),
        ["Ice"] = Color.FromInts(0, 175, 238, 238),
        ["Fire"] = Color.FromInts(0, 255, 128, 0),
        ["Sapphire"] = Color.FromInts(0, 15, 82, 186),
    };

    private readonly Player m_player;
    private readonly EntityDefinition? m_giverDef;
    private readonly bool m_suppressVisual;
    private int m_tics;
    private int m_effectTics;
    private float m_subAlpha;
    private int m_regenCounter;
    private bool m_grantedFlight;
    private bool m_grantedReflective;

    public PowerupBase(Player player, EntityDefinition powerupDef, PowerupType type, EntityDefinition? giverDef = null, EntityDefinition? itemDef = null, int? durationTicsOverride = null, bool skipInitEffect = false)
    {
        m_player = player;
        m_giverDef = giverDef;
        PowerupDefinition = powerupDef;
        ItemDefinition = itemDef;
        PowerupType = type;
        NoScreenBlink = powerupDef.InventoryNoScreenBlink || (giverDef?.InventoryNoScreenBlink ?? false);

        bool giverSpecifiesVisual = giverDef != null &&
            (giverDef.Properties.Powerup.Color != null || giverDef.Properties.Powerup.Colormap != null);
        var colorProp = giverSpecifiesVisual ? giverDef!.Properties.Powerup.Color : PowerupDefinition.Properties.Powerup.Color;
        var colormapProp = giverSpecifiesVisual ? giverDef!.Properties.Powerup.Colormap : PowerupDefinition.Properties.Powerup.Colormap;

        if (colorProp != null)
        {
            if (colorProp.Color.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                EffectType = PowerupEffectType.None;
                m_suppressVisual = true;
            }
            else if (TryGetNamedColormap(colorProp.Color, out Vec3F cmStart, out Vec3F cmEnd, out bool isInverse))
            {
                ColorMapStart = cmStart;
                ColorMapEnd = cmEnd;
                IsInverseColorMap = isInverse;
                EffectType = PowerupEffectType.ColorMap;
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
            ApplyColormapVisual(colormapProp);
        }

        if (durationTicsOverride.HasValue)
        {
            m_tics = Math.Max(1, durationTicsOverride.Value);
            m_effectTics = m_tics;
        }
        else
        {
            SetTics();
        }

        if (!skipInitEffect)
            InitType();
    }

    public PowerupBase(Player player, EntityDefinition powerupDef, PowerupModel model, EntityDefinition? giverDef = null, EntityDefinition? itemDef = null)
        : this(player, powerupDef, itemDef, model, giverDef)
    {
    }

    public PowerupBase(Player player, EntityDefinition powerupDef, EntityDefinition? itemDef, PowerupModel model, EntityDefinition? giverDef = null)
    {
        m_player = player;
        m_giverDef = giverDef;
        PowerupDefinition = powerupDef;
        ItemDefinition = itemDef;
        PowerupType = (PowerupType)model.PowerupType;
        PowerupColor = ColorModel.ToColor(model.PowerupColor);
        DrawColor = ColorModel.ToColor(model.DrawColor);
        DrawAlpha = model.DrawAlpha;
        DrawPowerupEffect = model.DrawPowerupEffect;
        DrawEffectActive = model.DrawEffectActive;
        EffectType = (PowerupEffectType)model.EffectType;
        NoScreenBlink = model.NoScreenBlink || PowerupDefinition.InventoryNoScreenBlink || (m_giverDef?.InventoryNoScreenBlink ?? false);
        m_suppressVisual = model.SuppressVisual;

        if (model.ColorMapStart.HasValue && model.ColorMapEnd.HasValue)
        {
            ColorMapStart = new Vec3F(model.ColorMapStart.Value.X, model.ColorMapStart.Value.Y, model.ColorMapStart.Value.Z);
            ColorMapEnd = new Vec3F(model.ColorMapEnd.Value.X, model.ColorMapEnd.Value.Y, model.ColorMapEnd.Value.Z);
            IsInverseColorMap = model.IsInverseColorMap;
        }
        else if (EffectType == PowerupEffectType.ColorMap)
        {
            if (!TryRestoreColormapFromDefinition(PowerupDefinition))
            {
                ColorMapStart = Vec3F.One;
                ColorMapEnd = Vec3F.Zero;
                IsInverseColorMap = true;
            }
        }
        else if (!m_suppressVisual &&
                 ((EffectType == PowerupEffectType.Color && PowerupDefinition.Properties.Powerup.Color != null) ||
                  (EffectType == PowerupEffectType.None && PowerupDefinition.Properties.Powerup.Colormap != null)) &&
                 TryRestoreColormapFromDefinition(PowerupDefinition))
        {
            PowerupColor = null;
            DrawColor = null;
            PowerupAlpha = 0f;
            DrawAlpha = 0f;
            EffectType = PowerupEffectType.ColorMap;
        }

        m_tics = model.Tics;
        m_effectTics = model.EffectTics;
        if (EffectType != PowerupEffectType.ColorMap)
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
        return (powerup.PowerupDefinition.ZDoomFlags & persistentFlag) != 0 ||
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
               ComputeDurationTics(powerup.PowerupDefinition, powerup.GiverDefinition) >= PermanentDurationThresholdTics;
    }

    public PowerupModel ToPowerupModel()
    {
        return new PowerupModel()
        {
            Name = PowerupDefinition.Name,
            ItemName = ItemDefinition?.Name ?? string.Empty,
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
            GrantedReflective = m_grantedReflective,
            ColorMapStart = EffectType == PowerupEffectType.ColorMap ? new Models.Vector3F(ColorMapStart) : null,
            ColorMapEnd = EffectType == PowerupEffectType.ColorMap ? new Models.Vector3F(ColorMapEnd) : null,
            IsInverseColorMap = IsInverseColorMap,
            NoScreenBlink = NoScreenBlink,
            SuppressVisual = m_suppressVisual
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
        int d = PowerupDefinition.Properties.Powerup.Duration;
        return d != 0 ? d : -30;
    }

    private PowerupModeType GetEffectiveMode()
    {
        if (m_giverDef != null && m_giverDef.Properties.Powerup.Mode != PowerupModeType.None)
            return m_giverDef.Properties.Powerup.Mode;
        return PowerupDefinition.Properties.Powerup.Mode;
    }

    private bool TryRestoreColormapFromDefinition(EntityDefinition definition)
    {
        var colorProp = definition.Properties.Powerup.Color;
        if (colorProp != null)
        {
            if (TryGetNamedColormap(colorProp.Color, out Vec3F cmStart, out Vec3F cmEnd, out bool isInverse))
            {
                ColorMapStart = cmStart;
                ColorMapEnd = cmEnd;
                IsInverseColorMap = isInverse;
                return true;
            }
            return false;
        }

        var colormapProp = definition.Properties.Powerup.Colormap;
        if (colormapProp != null)
        {
            ApplyColormapVisual(colormapProp);
            return true;
        }

        return false;
    }

    private void ApplyColormapVisual(PowerupColorMap colormap)
    {
        // DecoratePropertyParser stores 6-arg Powerup.Colormap(start, end) with Destination=start, Source=end (Source.A=255),
        // and 3-arg Powerup.Colormap(dest) with Source.A=0 and Destination=dest (representing (0,0,0) -> dest).
        if (colormap.Source.A > 0)
        {
            ColorMapStart = new Vec3F(colormap.Destination.R / 255f, colormap.Destination.G / 255f, colormap.Destination.B / 255f);
            ColorMapEnd = new Vec3F(colormap.Source.R / 255f, colormap.Source.G / 255f, colormap.Source.B / 255f);
            IsInverseColorMap = colormap.Destination is { R: 255, G: 255, B: 255 } &&
                                colormap.Source is { R: 0, G: 0, B: 0 };
        }
        else
        {
            ColorMapStart = Vec3F.Zero;
            ColorMapEnd = new Vec3F(colormap.Destination.R / 255f, colormap.Destination.G / 255f, colormap.Destination.B / 255f);
            IsInverseColorMap = false;
        }

        EffectType = PowerupEffectType.ColorMap;
    }

    private static bool TryGetNamedColormap(string name, out Vec3F start, out Vec3F end, out bool isInverse)
    {
        if (name.Equals("InverseMap", StringComparison.OrdinalIgnoreCase))
        {
            start = Vec3F.One;
            end = Vec3F.Zero;
            isInverse = true;
            return true;
        }
        if (name.Equals("GoldMap", StringComparison.OrdinalIgnoreCase))
        {
            start = Vec3F.Zero;
            end = new Vec3F(1.5f, 0.75f, 0f);
            isInverse = false;
            return true;
        }
        if (name.Equals("RedMap", StringComparison.OrdinalIgnoreCase))
        {
            start = Vec3F.Zero;
            end = new Vec3F(1.5f, 0f, 0f);
            isInverse = false;
            return true;
        }
        if (name.Equals("GreenMap", StringComparison.OrdinalIgnoreCase))
        {
            start = Vec3F.Zero;
            end = new Vec3F(0f, 1.5f, 0f);
            isInverse = false;
            return true;
        }
        if (name.Equals("BlueMap", StringComparison.OrdinalIgnoreCase))
        {
            start = Vec3F.Zero;
            end = new Vec3F(0f, 0f, 1.5f);
            isInverse = false;
            return true;
        }

        start = default;
        end = default;
        isInverse = false;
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
        double factor = GetFactorFromDef(PowerupDefinition, customDamageType);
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
            : PowerupDefinition.Properties.MonsterMovementSpeed;
        return speed > 0 ? speed : 1.5;
    }

    private static Color? GetColor(PowerupColor color)
    {
        var span = color.Color.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
            span = span.Slice(1);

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

        string key = span.IndexOf(' ') >= 0 ? color.Color.Replace(" ", "", StringComparison.Ordinal) : span.ToString();
        if (NamedPowerupColors.TryGetValue(key, out Color named))
            return named;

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
                    : PowerupDefinition.Properties.Powerup.Strength;
                int heal = Math.Max(1, (int)Math.Round(strength > 0 ? strength : 5));
                int maxHealth = player.GetEffectiveMaxHealth();
                if (player.Health < maxHealth)
                    player.Health = Math.Min(maxHealth, player.Health + heal);
            }
        }

        if (PowerupDefinition.ScriptClass != null && !player.IsDead())
        {
            EnsureScriptInstance(invokeInit: false);
            if (ScriptInstance != null && !ScriptInstance.IsDestroyed && ScriptInstance.Class.HasCustomDoEffect)
            {
                var rt = player.World.ZScriptRuntime;
                if (rt != null && ScriptInstance.Class.FindMethod("DoEffect") is { NativeImpl: null } doEffect)
                    rt.SafeInvoke(doEffect, ScriptInstance);
            }
        }

        if (m_tics <= 0)
        {
            Destroy();
            return InventoryTickStatus.Destroy;
        }

        return InventoryTickStatus.Continue;
    }

    private bool m_scriptVisualSuppressed;

    public void SuppressScriptVisualEffect()
    {
        m_scriptVisualSuppressed = true;
        DrawPowerupEffect = false;
        DrawEffectActive = false;
    }

    public void RestoreScriptVisualEffect()
    {
        m_scriptVisualSuppressed = false;
        if (m_effectTics > 0)
        {
            DrawEffectActive = true;
            CheckDrawPowerupEffect();
        }
    }

    private void CheckDrawPowerupEffect()
    {
        if (m_scriptVisualSuppressed)
        {
            DrawPowerupEffect = false;
            DrawEffectActive = false;
            return;
        }
        if (PowerupType == PowerupType.Strength && PowerupColor.HasValue)
        {
            DrawAlpha = Math.Clamp(PowerupAlpha * (m_effectTics / (float)BerserkEffectTicks), 0f, PowerupAlpha);
            return;
        }

        DrawPowerupEffect = NoScreenBlink || m_effectTics > 128 || (m_effectTics & 8) > 0;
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
        else if (PowerupType == PowerupType.Morph)
        {
            m_player.MorphFromPowerup(PowerupDefinition, m_giverDef);
        }

        EnsureScriptInstance(invokeInit: true);
    }

    public Helion.ZScript.Runtime.ZScriptObject? EnsureScriptInstance(bool invokeInit = false)
    {
        if (ScriptInstance != null && !ScriptInstance.IsDestroyed)
            return ScriptInstance;
        var scriptCls = PowerupDefinition.ScriptClass;
        var rt = m_player.World?.ZScriptRuntime;
        if (scriptCls == null || rt == null)
            return null;

        ScriptInstance = scriptCls.CreateInstance(rt.Thinkers.AllocateObjectId(), this);
        if (invokeInit && scriptCls.FindMethod("InitEffect") is { NativeImpl: null } initEffect)
            rt.SafeInvoke(initEffect, ScriptInstance);
        return ScriptInstance;
    }

    public void Destroy()
    {
        if (ScriptInstance != null && !ScriptInstance.IsDestroyed)
        {
            var rt = m_player.World?.ZScriptRuntime;
            if (rt != null && ScriptInstance.Class.FindMethod("EndEffect") is { NativeImpl: null } endEffect)
                rt.SafeInvoke(endEffect, ScriptInstance);
            ScriptInstance.IsDestroyed = true;
            ScriptInstance = null;
        }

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
        else if (PowerupType == PowerupType.Morph && !m_player.IsDead())
        {
            m_player.Unmorph(force: true);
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

    public override bool Equals(object? obj)
    {
        if (obj is not PowerupBase powerup)
            return false;

        return powerup.PowerupDefinition == PowerupDefinition && 
            powerup.ItemDefinition == ItemDefinition && 
            powerup.PowerupType == PowerupType &&
            powerup.DrawAlpha == DrawAlpha &&
            powerup.DrawColor == DrawColor &&
            powerup.DrawEffectActive == DrawEffectActive &&
            powerup.DrawPowerupEffect == DrawPowerupEffect &&
            powerup.EffectTicks == EffectTicks &&
            powerup.EffectType == EffectType &&
            powerup.PowerupAlpha == PowerupAlpha &&
            powerup.PowerupColor == PowerupColor;
    }

    public override int GetHashCode()
    {
        return base.GetHashCode();
    }
}
