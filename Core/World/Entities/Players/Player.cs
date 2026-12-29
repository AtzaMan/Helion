using Helion.Audio;
using Helion.Geometry.Boxes;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials;
using Helion.Maps.Specials.ZDoom;
using Helion.Models;
using Helion.Render.Common.World;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.SoundInfo;
using Helion.Util;
using Helion.Util.Config.Components;
using Helion.Util.Configs.Components;
using Helion.Util.Extensions;
using Helion.Util.RandomGenerators;
using Helion.World.Cheats;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Composer;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Geometry.Sectors;
using Helion.World.Physics;
using Helion.World.Sound;
using Helion.World.StatusBar;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using static Helion.Util.Assertion.Assert;
using static Helion.World.Entities.EntityManager;

namespace Helion.World.Entities.Players;

public class Player : Entity
{
    public const double MaxMovement = 30.0;
    public const double ForwardMovementSpeedWalk = 0.78125;
    public const double ForwardMovementSpeedRun = 1.5625;
    public const double SideMovementSpeedWalk = 0.75;
    public const double SideMovementSpeedRun = 1.25;
    public const double AirControl = 0.00390625;
    private const double PlayerViewDivider = 8.0;
    private const double ViewHeightMin = 4.0;
    private const double DeathHeight = 8.0;
    public const double FastTurnSpeed = 7.03125 / 180 * Math.PI;
    private const double SlowTurnSpeed = 1.7578125 / 180 * Math.PI;
    private const double NormalTurnSpeed = 3.515625 / 180 * Math.PI;
    private const int JumpDelayTicks = 7;
    private const int SlowTurnTicks = 6;
    private const double MaxPitch = Camera.MaxPitch;
    public const double WaterJumpSpeed = 3.5;
    private static readonly PowerupType[] PowerupsWithBrightness = [PowerupType.LightAmp, PowerupType.Torch, PowerupType.Invulnerable];
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    // These are set instantly from mouse movement.
    // They are added when rendering so the view does not need to be interpolated.
    public double ViewAngleRadians;
    public double ViewPitchRadians;

    public int PlayerNumber;
    public double PrevAngle;
    public int DamageCount;
    public int BonusCount;
    public int Armor;
    public TickCommand TickCommand = new();
    public int ExtraLight;
    public int TurnTics;
    public EntityProperties? ArmorProperties => ArmorDefinition?.Properties;
    public EntityDefinition? ArmorDefinition;
    public PlayerState PlayerState;
    public PlayerStats PlayerStats;

    protected double m_prevPitch;
    protected double m_viewZ;
    protected double m_prevViewZ;
    protected bool m_interpolateAngle;

    private bool m_isJumping;
    private bool m_hasNewWeapon;
    private bool m_strafeCommand;
    private int m_jumpTics;
    private int m_deathTics;
    private double m_viewBob;
    private double m_jumpStartZ = double.MaxValue;
    private WeakEntity m_killer = WeakEntity.Default;

    private Vec3D m_quake;
    Vec3D m_chaseCam;
    Vec3D m_prevChaseCam;
    private int m_lastQuakeTick;

    private readonly OldCamera m_camera = new(Vec3F.Zero, Vec3F.Zero, 0, 0);
    private bool m_botVisualCamInitialized;
    private double m_botVisualCamTime;
    private double m_botVisualPrevRawYaw;
    private double m_botVisualPrevRawPitch;
    private double m_botVisualYaw;
    private double m_botVisualPitch;
    private double m_botVisualYawVel;
    private double m_botVisualPitchVel;

    public IAudioSource?[] SoundChannels = new IAudioSource[Constants.MaxSoundChannels];

    public Inventory Inventory;
    public Weapon? Weapon;
    public Weapon? PendingWeapon;
    public Weapon? AnimationWeapon;
    private Weapon? m_previousWeapon;
    public int WeaponSlot;
    public int WeaponSubSlot;
    public Vec2D PrevWeaponOffset;
    public Vec2D WeaponOffset;
    public Vec2D PrevWeaponBobOffset;
    public Vec2D WeaponBobOffset;
    public bool WeaponFlipX;
    public int ScriptCheatsMask;
    public int ScriptUserButtons;
    public int PrevScriptUserButtons;
    public int PendingScriptUserButtons;
    private int m_lastTickScriptUserButtons;
    public int ScriptButtons;
    public int PrevScriptButtons;
    public int ScriptForwardMove;
    public int ScriptSideMove;
    public double ScriptLastYawInput;
    public double ScriptLastPitchInput;
    public double ScriptSpeedMultiplier = 1.0;
    public double? ScriptJumpZ;
    public double? ScriptViewHeight;
    public Dictionary<string, int>? ScriptAmmoCapacities;
    public double ScriptZoomFactor = 1.0;
    public double ScriptFov;
    public bool ScriptHideWeapon;
    public int ScriptCrosshair;
    public int ScriptPoisonCount;
    public string? ScriptMugshotState;
    public int ScriptMugshotTics;
    public bool WeaponDisableSwitch;
    public bool WeaponNoBob;
    public double ScriptMouseYawScale = 1.0;
    public double ScriptMousePitchScale = 1.0;
    public EntityDefinition? UnmorphedDefinition { get; private set; }
    public bool IsMorphed => UnmorphedDefinition != null;
    public int PreMorphHealth { get; private set; }
    public string? PreMorphWeaponName { get; private set; }
    public string? MorphWeaponName { get; private set; }
    public MorphStyle ActiveMorphStyle { get; private set; }
    public string? ActiveUnmorphFlash { get; private set; }
    public WeakEntity Attacker = WeakEntity.Default;
    public WeakEntity CrosshairTarget = WeakEntity.Default;
    public PlayerStatusBar StatusBar;
    public PlayerCheats Cheats = new();
    public PlayerInfo Info = new();
    public PlayerTracers Tracers = new();
    public bool IsVooDooDoll;
    public bool IsSyncVooDoo;
    public bool Refire;
    public bool AttackDown;
    public bool AltAttackDown;
    public double DeltaViewHeight;
    public double ViewHeight;
    public bool WeaponFlashState;
    // Possible line with middle texture clipping player's view.
    public bool ViewLineClip;
    public bool ViewPlaneClip;
    public int AirSupplyTicks;
    public int AirTicks;

    public override Player? PlayerObj => this;
    public override bool IsPlayer => true;
    public override int ProjectileKickBack => Weapon == null ? WorldStatic.World.GameInfo.DefKickBack : Weapon.KickBack;
    public virtual bool IsCamera => false;

    public virtual bool DrawFullBright()
    {
        if (WorldStatic.World.Config.Render.Fullbright)
            return true;

        foreach (PowerupType powerupType in PowerupsWithBrightness)
        {
            if (powerupType == PowerupType.Invulnerable && WorldStatic.World.Config.Render.AlternativeInvulnerabilityOverlay)
                continue;

            IPowerup? powerup = Inventory.GetPowerup(powerupType);
            if (powerup == null)
                continue;

            if (powerupType == PowerupType.Invulnerable &&
                (powerup.EffectType != PowerupEffectType.ColorMap || !powerup.IsInverseColorMap))
                continue;

            if (powerup.DrawEffectActive && powerup.DrawPowerupEffect)
                return true;
        }

        return false;
    }

    public bool HasLightAmp() => Inventory.GetPowerup(PowerupType.LightAmp) is { DrawEffectActive: true, DrawPowerupEffect: true };

    public bool DrawInvulnerableColorMap()
    {
        if (WorldStatic.World.Config.Render.AlternativeInvulnerabilityOverlay)
            return false;

        var active = Inventory.GetActiveColorMapPowerup();
        return active is { IsInverseColorMap: true };
    }

    public bool TryGetActivePowerupColorMap(out Vec3F start, out Vec3F end)
    {
        var active = Inventory.GetActiveColorMapPowerup(
            skipInverseColorMap: WorldStatic.World.Config.Render.AlternativeInvulnerabilityOverlay);
        if (active != null && !active.IsInverseColorMap)
        {
            start = active.ColorMapStart;
            end = active.ColorMapEnd;
            return true;
        }

        start = default;
        end = default;
        return false;
    }

    public bool HasActivePowerupColorMap() => TryGetActivePowerupColorMap(out _, out _);
    public int GetExtraLightRender() => WorldStatic.World.Config.Render.ExtraLight + (ExtraLight * Constants.ExtraLightFactor);

    public override double ViewZ => m_viewZ;
    public override SoundChannel WeaponSoundChannel => SoundChannel.Weapon;
    public override bool IsInvulnerable => Flags.Invulnerable() || Inventory.IsPowerupActive(PowerupType.Invulnerable) || (ScriptCheatsMask & (2 | 131072)) != 0;
    public override bool CanMakeSound() => !IsVooDooDoll;

    public Player()
    {
        Inventory = null!;
        StatusBar = null!;
    }

    public void Set(int index, int id, int thingId, EntityDefinition definition, in Vec3D position, double angleRadians,
        Sector sector, IWorld world, int playerNumber)
    {
        Precondition(playerNumber >= 0, "Player number should not be negative");
        base.Set(index, id, thingId, definition, position, angleRadians, sector, world, default);

        PlayerNumber = playerNumber;
        // Going to default to true for players, otherwise jumping without moving X/Y can allow for clipping through ceilings
        // See PhysicsManager.MoveZ
        MoveLinked = true;
        Inventory = new Inventory(this, world.EntityManager.DefinitionComposer);

        PrevAngle = AngleRadians;
        ViewHeight = definition.Properties.Player.ViewHeight;
        m_viewZ = m_prevViewZ = Definition.Properties.Player.ViewHeight;

        WeaponOffset.Y = Constants.WeaponBottom;
        PrevWeaponOffset.Y = Constants.WeaponBottom;
        m_previousWeapon = null;

        StatusBar = new PlayerStatusBar(this);
        ScriptCheatsMask = 0;
        ScriptUserButtons = 0;
        PrevScriptUserButtons = 0;
        PendingScriptUserButtons = 0;
        m_lastTickScriptUserButtons = 0;
        ScriptButtons = 0;
        PrevScriptButtons = 0;
        ScriptForwardMove = 0;
        ScriptSideMove = 0;
        ScriptLastYawInput = 0;
        ScriptLastPitchInput = 0;
        ScriptSpeedMultiplier = 1.0;
        ScriptJumpZ = null;
        ScriptViewHeight = null;
        ScriptAmmoCapacities = null;
        ScriptZoomFactor = 1.0;
        ScriptCrosshair = 0;
        ScriptFov = 0;
        ScriptHideWeapon = false;
        ScriptMouseYawScale = 1.0;
        ScriptMousePitchScale = 1.0;
        AltAttackDown = false;
        UnmorphedDefinition = null;
        PreMorphHealth = 0;
        PreMorphWeaponName = null;
        MorphWeaponName = null;
        ActiveMorphStyle = MorphStyle.None;
        ActiveUnmorphFlash = null;
        SetPlayerInfo();
        SetupEvents();
        ResetAirSupply(false);
    }

    public void Set(int index, PlayerModel playerModel, Dictionary<int, EntityModelPair> entities, EntityDefinition definition, IWorld world)
    {
        Precondition(playerModel.Number >= 0, "Player number should not be negative");
        Set(index, playerModel, definition, world);

        PlayerNumber = playerModel.Number;
        AngleRadians = playerModel.AngleRadians;
        PitchRadians = playerModel.PitchRadians;
        DamageCount = playerModel.DamageCount;
        BonusCount = playerModel.BonusCount;
        ExtraLight = playerModel.ExtraLight;
        m_isJumping = playerModel.IsJumping;
        m_jumpTics = playerModel.JumpTics;
        m_deathTics = playerModel.DeathTics;
        ViewHeight = playerModel.ViewHeight;
        m_viewZ = playerModel.ViewZ;
        DeltaViewHeight = playerModel.DeltaViewHeight;
        WeaponOffset = (playerModel.WeaponOffsetX, playerModel.WeaponOffsetY);
        PrevWeaponOffset = (playerModel.WeaponOffsetX, playerModel.WeaponOffsetY);
        WeaponSlot = playerModel.WeaponSlot;
        WeaponSubSlot = playerModel.WeaponSubSlot;
        AttackDown = playerModel.AttackDown;
        Refire = playerModel.Refire;
        Armor = playerModel.Armor;
        PlayerStats = playerModel.PlayerStats;

        Inventory = new Inventory(playerModel, this, world.EntityManager.DefinitionComposer);

        if (playerModel.ArmorDefinition != null)
            ArmorDefinition = WorldStatic.EntityManager.DefinitionComposer.GetByExactName(playerModel.ArmorDefinition);

        if (playerModel.Weapon != null)
            Weapon = Inventory.Weapons.GetWeapon(playerModel.Weapon);
        if (Weapon != null && WeaponSlot < 0)
        {
            var resolvedSlot = Inventory.Weapons.GetWeaponSlot(Weapon.Definition);
            if (resolvedSlot.Slot >= 0)
            {
                WeaponSlot = resolvedSlot.Slot;
                WeaponSubSlot = resolvedSlot.SubSlot;
            }
        }
        if (playerModel.PendingWeapon != null)
            PendingWeapon = Inventory.Weapons.GetWeapon(playerModel.PendingWeapon);
        if (playerModel.AnimationWeapon != null)
            AnimationWeapon = Inventory.Weapons.GetWeapon(playerModel.AnimationWeapon);
        m_previousWeapon = null;

        if (playerModel.Attacker.HasValue && entities.TryGetValue(playerModel.Attacker.Value, out var attacker))
            SetAttacker(attacker.Entity);
        if (playerModel.Killer.HasValue && entities.TryGetValue(playerModel.Killer.Value, out var killer))
            m_killer = new WeakEntity(killer.Entity);

        if (playerModel.AirTicks.HasValue)
            AirTicks = playerModel.AirTicks.Value;
        else
            ResetAirSupply();

        PrevAngle = AngleRadians;
        m_prevPitch = PitchRadians;
        m_prevViewZ = m_viewZ;
        ScriptUserButtons = 0;
        PrevScriptUserButtons = 0;
        PendingScriptUserButtons = 0;
        m_lastTickScriptUserButtons = 0;
        ScriptButtons = 0;
        PrevScriptButtons = 0;
        ScriptForwardMove = 0;
        ScriptSideMove = 0;
        ScriptLastYawInput = 0;
        ScriptLastPitchInput = 0;
        ScriptSpeedMultiplier = playerModel.ScriptSpeedMultiplier ?? 1.0;
        ScriptJumpZ = playerModel.ScriptJumpZ;
        if (playerModel.ScriptSpawnHealthOverride is > 0)
            ScriptSpawnHealthOverride = playerModel.ScriptSpawnHealthOverride.Value;
        ScriptCheatsMask = playerModel.ScriptCheatsMask;
        ScriptViewHeight = null;
        ScriptAmmoCapacities = playerModel.ScriptAmmoCapacities is { Count: > 0 }
            ? new Dictionary<string, int>(playerModel.ScriptAmmoCapacities, StringComparer.OrdinalIgnoreCase)
            : null;
        ScriptZoomFactor = 1.0;
        ScriptCrosshair = playerModel.ScriptCrosshair ?? 0;
        ScriptFov = 0;
        ScriptHideWeapon = false;
        ScriptMouseYawScale = 1.0;
        ScriptMousePitchScale = 1.0;
        AltAttackDown = false;
        UnmorphedDefinition = !string.IsNullOrEmpty(playerModel.UnmorphedPlayerClass)
            ? world.EntityManager.DefinitionComposer.GetByExactName(playerModel.UnmorphedPlayerClass)
            : null;
        PreMorphHealth = playerModel.PreMorphHealth ?? 0;
        PreMorphWeaponName = playerModel.PreMorphWeapon;
        MorphWeaponName = playerModel.MorphWeapon;
        ActiveMorphStyle = playerModel.ActiveMorphStyle.HasValue
            ? (MorphStyle)playerModel.ActiveMorphStyle.Value
            : MorphStyle.None;
        ActiveUnmorphFlash = playerModel.ActiveUnmorphFlash;

        m_viewBob = playerModel.Bob;
        if (playerModel.WeaponBobX.HasValue && playerModel.WeaponBobY.HasValue)
        {
            WeaponBobOffset.X = playerModel.WeaponBobX.Value;
            WeaponBobOffset.Y = playerModel.WeaponBobY.Value;
            PrevWeaponBobOffset = WeaponBobOffset;
        }

        StatusBar = new PlayerStatusBar(this);

        for (int i = 0; i < playerModel.Cheats.Count; i++)
            Cheats.SetCheatActive((CheatType)playerModel.Cheats[i]);

        SetPlayerInfo();
        SetupEvents();
    }

    private void SetupEvents()
    {
        Inventory.Weapons.WeaponsCleared += Inventory_WeaponsCleared;
        Inventory.Weapons.WeaponAdded += Weapons_WeaponAdded;
        Inventory.Weapons.WeaponRemoved += Weapons_WeaponRemoved;
    }

    private void Weapons_WeaponAdded(object? sender, Weapon addedWeapon)
    {
        if (addedWeapon.Definition.ScriptClass != null)
            World.ZScriptRuntime?.AttachWeaponScriptInventory(this, addedWeapon);
    }

    private void Weapons_WeaponRemoved(object? sender, Weapon removeWeapon)
    {
        if (removeWeapon.ScriptInstance is { IsDestroyed: false } wInst)
            World.ZScriptRuntime?.DetachWeaponScriptInventory(this, wInst);

        if (ReferenceEquals(m_previousWeapon, removeWeapon))
            m_previousWeapon = null;

        if (IsDead())
        {
            if (ReferenceEquals(Weapon, removeWeapon))
                Weapon = null;
            if (ReferenceEquals(AnimationWeapon, removeWeapon))
                AnimationWeapon = null;
            if (ReferenceEquals(PendingWeapon, removeWeapon))
                PendingWeapon = null;
            removeWeapon.ClearOverlays();
            return;
        }

        bool wasCurrent = ReferenceEquals(Weapon, removeWeapon) || ReferenceEquals(AnimationWeapon, removeWeapon);
        bool wasPending = ReferenceEquals(PendingWeapon, removeWeapon);
        bool wasStopped = removeWeapon.FrameState.Frame.BranchType == ActorStateBranch.Stop ||
            removeWeapon.ScriptInstance is { IsDestroyed: true };

        if (wasCurrent)
        {
            if (wasStopped)
                removeWeapon.ClearOverlays();
            if (ReferenceEquals(PendingWeapon, removeWeapon))
                PendingWeapon = null;
            if (PendingWeapon != null && Inventory.Weapons.OwnsWeapon(PendingWeapon.Definition))
            {
                if (wasStopped)
                    BringupWeapon();
                else
                    ForceLowerWeapon(setTop: false);
            }
            else
            {
                if (!wasStopped)
                    ForceLowerWeapon(setTop: false);
                ForceSwitchWeapon();
                if (wasStopped)
                {
                    if (PendingWeapon != null)
                        BringupWeapon();
                    else
                    {
                        if (ReferenceEquals(Weapon, removeWeapon))
                            Weapon = null;
                        if (ReferenceEquals(AnimationWeapon, removeWeapon))
                            AnimationWeapon = null;
                    }
                }
            }
        }
        else if (wasPending)
        {
            PendingWeapon = null;
            if (Weapon != null && Inventory.Weapons.OwnsWeapon(Weapon.Definition) && Inventory.Weapons.CanSelectWeapon(Weapon))
            {
                // Keep the still-owned current weapon; if it already began lowering toward the removed
                // pending weapon, raise it back instead of abandoning it for a fallback switch.
                if (Weapon.FrameState.IsState(Weapon.Definition, Constants.FrameStates.Deselect) ||
                    EntityActionFunctions.IsWeaponLower(Weapon.FrameState.Frame.ActionFunction))
                {
                    SetWeaponFrameState(Weapon, Constants.FrameStates.Select);
                }
            }
            else
            {
                ForceLowerWeapon(setTop: false);
                ForceSwitchWeapon();
            }
        }
    }

    private void Inventory_WeaponsCleared(object? sender, EventArgs e)
    {
        World.ZScriptRuntime?.DetachAllWeaponScriptInventory(this);
        m_previousWeapon = null;
        if (Weapon != null || PendingWeapon != null)
            ForceLowerWeapon(setTop: false);
        PendingWeapon = null;
    }

    public void SetAttacker(Entity? entity) =>
        Attacker = new WeakEntity(entity);

    public void SetCrosshairTarget(Entity? entity) =>
        CrosshairTarget = new WeakEntity(entity);

    private void SetPlayerInfo()
    {
        Info.Name = WorldStatic.World.Config.Player.Name;
        Info.Gender = WorldStatic.World.Config.Player.Gender;
    }

    public PlayerModel ToPlayerModel(PlayerModel playerModel)
    {
        playerModel.Number = PlayerNumber;
        playerModel.PitchRadians = SanitizeFinite(PitchRadians);
        playerModel.DamageCount = DamageCount;
        playerModel.BonusCount = BonusCount;
        playerModel.ExtraLight = ExtraLight;
        playerModel.IsJumping = m_isJumping;
        playerModel.JumpTics = m_jumpTics;
        playerModel.DeathTics = m_deathTics;
        playerModel.ViewHeight = SanitizeFinite(ViewHeight, Properties.Player.ViewHeight);
        playerModel.ViewZ = SanitizeFinite(ViewZ);
        playerModel.DeltaViewHeight = SanitizeFinite(DeltaViewHeight);
        playerModel.Bob = SanitizeFinite(m_viewBob);
        playerModel.WeaponBobX = SanitizeFinite(WeaponBobOffset.X);
        playerModel.WeaponBobY = SanitizeFinite(WeaponBobOffset.Y);
        playerModel.Killer = m_killer.Get()?.Id;
        playerModel.Attacker = Attacker.Get()?.Id;
        playerModel.Weapon = Weapon?.Definition.Name;
        playerModel.PendingWeapon = PendingWeapon?.Definition.Name;
        playerModel.AnimationWeapon = AnimationWeapon?.Definition.Name;
        playerModel.WeaponOffsetX = SanitizeFinite(WeaponOffset.X);
        playerModel.WeaponOffsetY = SanitizeFinite(WeaponOffset.Y);
        playerModel.WeaponSlot = WeaponSlot;
        playerModel.WeaponSubSlot = WeaponSubSlot;
        playerModel.AnimationWeaponFrame = AnimationWeapon?.FrameState.ToFrameStateModel();
        playerModel.WeaponFlashFrame = AnimationWeapon?.FlashState.ToFrameStateModel();
        playerModel.WeaponOverlays = AnimationWeapon?.ToOverlayModels();
        playerModel.AttackDown = AttackDown;
        playerModel.Refire = Refire;
        playerModel.ArmorDefinition = ArmorDefinition?.Name;
        playerModel.Armor = Armor;
        playerModel.PlayerStats = PlayerStats;
        playerModel.AirTicks = AirTicks;
        playerModel.ScriptAmmoCapacities = ScriptAmmoCapacities is { Count: > 0 }
            ? new Dictionary<string, int>(ScriptAmmoCapacities, StringComparer.OrdinalIgnoreCase)
            : null;
        playerModel.ScriptCrosshair = ScriptCrosshair != 0 ? ScriptCrosshair : null;
        double speedMult = SanitizeFinite(ScriptSpeedMultiplier, 1.0);
        playerModel.ScriptSpeedMultiplier = speedMult != 1.0 ? speedMult : null;
        playerModel.ScriptJumpZ = ScriptJumpZ.HasValue ? SanitizeFinite(ScriptJumpZ.Value) : null;
        playerModel.ScriptSpawnHealthOverride = ScriptSpawnHealthOverride > 0 ? ScriptSpawnHealthOverride : null;
        playerModel.ScriptCheatsMask = ScriptCheatsMask;
        playerModel.UnmorphedPlayerClass = UnmorphedDefinition?.Name;
        playerModel.PreMorphHealth = IsMorphed ? PreMorphHealth : null;
        playerModel.PreMorphWeapon = IsMorphed ? PreMorphWeaponName : null;
        playerModel.MorphWeapon = IsMorphed ? MorphWeaponName : null;
        playerModel.ActiveMorphStyle = IsMorphed && ActiveMorphStyle != MorphStyle.None ? (int)ActiveMorphStyle : null;
        playerModel.ActiveUnmorphFlash = IsMorphed ? ActiveUnmorphFlash : null;

        Inventory.ToInventoryModel(playerModel.Inventory);

        playerModel.Cheats.Clear();
        var cheats = Cheats.GetActiveCheats();
        for (int i = 0; i < cheats.Count; i++)
            playerModel.Cheats.Add((int)cheats[i]);

        ToEntityModel(playerModel);
        return playerModel;
    }

    public void VoodooSync(Player player)
    {
        Armor = player.Armor;
        ArmorDefinition = player.ArmorDefinition;
        if (player.ScriptAmmoCapacities != null && player.ScriptAmmoCapacities.Count > 0)
            ScriptAmmoCapacities = new Dictionary<string, int>(player.ScriptAmmoCapacities, StringComparer.OrdinalIgnoreCase);
        base.CopyProperties(player);
        // NoClip did not apply to the player
        Flags.ClearNoClip();

        var items = player.Inventory.GetInventoryItems();
        for (int i = 0; i < items.Count; i++)
        {
            InventoryItem item = items[i];
            Inventory.SetOrAddExact(item.Definition, item.Amount);
        }
    }

    public override void CopyProperties(Entity entity)
    {
        if (entity.PlayerObj != null)
        {
            Player player = entity.PlayerObj;
            if (player.ScriptAmmoCapacities != null && player.ScriptAmmoCapacities.Count > 0)
                ScriptAmmoCapacities = new Dictionary<string, int>(player.ScriptAmmoCapacities, StringComparer.OrdinalIgnoreCase);
            ScriptSpeedMultiplier = player.ScriptSpeedMultiplier;
            ScriptJumpZ = player.ScriptJumpZ;
            if (player.ScriptSpawnHealthOverride > 0)
                ScriptSpawnHealthOverride = player.ScriptSpawnHealthOverride;

            foreach (InventoryItem item in player.Inventory.GetInventoryItems())
            {
                if (!Inventory.IsPowerup(item.Definition))
                    Inventory.SetOrAddExact(item.Definition, item.Amount);
            }

            Inventory.CopyPersistentPowerupsFrom(player.Inventory, includeLevelLongPowerups: false);

            foreach (Weapon weapon in player.Inventory.Weapons.GetWeaponsInSelectionOrder())
            {
                if (player.IsMorphed && !string.IsNullOrEmpty(player.MorphWeaponName) &&
                    weapon.Definition.Name.Equals(player.MorphWeaponName, StringComparison.OrdinalIgnoreCase))
                    continue;
                GiveWeapon(weapon.Definition, giveDefaultAmmo: false, autoSwitch: false, amount: weapon.Amount);
            }

            // Copy custom ZScript weapon fields (e.g. akimboMode, fireMode, rocketLauncherMode)
            // before ChangeWeapon raises the restored weapon on the new map.
            World.ZScriptRuntime?.CopyWeaponScriptStates(player, this);

            string? restoreWeaponName = player.IsMorphed && !string.IsNullOrEmpty(player.PreMorphWeaponName)
                ? player.PreMorphWeaponName
                : player.Weapon?.Definition.Name;
            if (!string.IsNullOrEmpty(restoreWeaponName))
            {
                Weapon? setWeapon = Inventory.Weapons.GetWeapon(restoreWeaponName);
                if (setWeapon != null)
                    ChangeWeapon(setWeapon);
            }

            foreach (CheatType cheat in player.Cheats.GetActiveCheats())
                Cheats.SetCheatActive(cheat);

            ArmorDefinition = player.ArmorDefinition;
            Armor = player.Armor;
        }

        base.CopyProperties(entity);
        if (entity.PlayerObj is { IsMorphed: true } morphedPrev)
        {
            int maxHealth = GetEffectiveMaxHealth();
            Health = morphedPrev.PreMorphHealth > 0
                ? morphedPrev.PreMorphHealth
                : Math.Clamp(Health, 1, maxHealth);
        }
        m_hasNewWeapon = false;
    }

    private static bool IsVanillaCoopResetItem(EntityDefinition def) =>
        def.Name.Equals("Clip", StringComparison.OrdinalIgnoreCase) ||
        def.Name.Equals("Shell", StringComparison.OrdinalIgnoreCase) ||
        def.Name.Equals("RocketAmmo", StringComparison.OrdinalIgnoreCase) ||
        def.Name.Equals("Cell", StringComparison.OrdinalIgnoreCase) ||
        def.Name.Equals("Backpack", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Preserves persistent mod/script progression across cooperative (Solo-Net) player respawn
    /// while dropping keys, temporary powerups, and transient unslotted-weapon action-lock tokens
    /// (and preserving vanilla pistol-start semantics when no gameplay mod is active).
    /// </summary>
    public void CopyRespawnState(
        Player previousPlayer,
        bool preserveWeaponsAndAmmo,
        IReadOnlySet<string>? excludedTransientItems = null)
    {
        if (previousPlayer.ScriptAmmoCapacities != null && previousPlayer.ScriptAmmoCapacities.Count > 0)
            ScriptAmmoCapacities = new Dictionary<string, int>(previousPlayer.ScriptAmmoCapacities, StringComparer.OrdinalIgnoreCase);
        ScriptSpeedMultiplier = previousPlayer.ScriptSpeedMultiplier;
        ScriptJumpZ = previousPlayer.ScriptJumpZ;
        if (previousPlayer.ScriptSpawnHealthOverride > 0)
        {
            ScriptSpawnHealthOverride = previousPlayer.ScriptSpawnHealthOverride;
            Health = Math.Max(Health, ScriptSpawnHealthOverride);
        }

        // Clamp any default StartItem ammo to the restored script ammo capacities so lowered
        // weapon-mode capacities (e.g. PB_NailgunAmmo = 6 in JavelinMode vs StartItem 120) are
        // never silently inflated back to StartItem defaults on coop / Solo-Net respawn.
        if (ScriptAmmoCapacities != null && ScriptAmmoCapacities.Count > 0)
        {
            var defaultItems = Inventory.GetInventoryItems();
            for (int i = defaultItems.Count - 1; i >= 0; i--)
            {
                var defItem = defaultItems[i];
                if (!defItem.Definition.IsType(Inventory.AmmoClassName))
                    continue;
                int cap = GetAmmoCapacity(defItem.Definition);
                if (defItem.Amount > cap)
                {
                    if (cap <= 0)
                        Inventory.Remove(defItem.Definition.Name, defItem.Amount);
                    else
                        defItem.Amount = cap;
                }
            }
        }

        foreach (InventoryItem item in previousPlayer.Inventory.GetInventoryItems())
        {
            if (item.Amount <= 0)
                continue;
            if (item.Definition.IsType(Inventory.KeyClassName) || Inventory.IsPowerup(item.Definition))
                continue;
            if (!preserveWeaponsAndAmmo && IsVanillaCoopResetItem(item.Definition))
                continue;
            if (excludedTransientItems != null &&
                (excludedTransientItems.Contains(item.Definition.Name) ||
                 excludedTransientItems.Contains(Inventory.GetBaseInventoryName(item.Definition))))
                continue;

            int existingAmount = Inventory.Amount(item.Definition);
            int targetAmount = Math.Max(existingAmount, item.Amount);
            if (item.Definition.IsType(Inventory.AmmoClassName) && ScriptAmmoCapacities != null)
            {
                string baseAmmoName = Inventory.GetBaseInventoryName(Inventory.GetBaseAmmoDef(item.Definition));
                if (ScriptAmmoCapacities.TryGetValue(baseAmmoName, out int scriptCap) && targetAmount > scriptCap)
                    targetAmount = scriptCap;
            }
            if (targetAmount > 0)
                Inventory.SetOrAddExact(item.Definition, targetAmount);
        }

        Inventory.CopyPersistentPowerupsFrom(previousPlayer.Inventory, includeLevelLongPowerups: true);

        if (preserveWeaponsAndAmmo)
        {
            foreach (Weapon weapon in previousPlayer.Inventory.Weapons.GetWeaponsInSelectionOrder())
            {
                if (Inventory.Weapons.GetWeaponSlot(weapon.Definition).Slot < 0)
                    continue;
                GiveWeapon(weapon.Definition, giveDefaultAmmo: false, autoSwitch: false, amount: weapon.Amount);
            }

            World.ZScriptRuntime?.CopyWeaponScriptStates(previousPlayer, this);

            string? respawnWeaponName = previousPlayer.IsMorphed && !string.IsNullOrEmpty(previousPlayer.PreMorphWeaponName)
                ? previousPlayer.PreMorphWeaponName
                : previousPlayer.Weapon?.Definition.Name;
            if (!string.IsNullOrEmpty(respawnWeaponName))
            {
                Weapon? restoredWeapon = Inventory.Weapons.GetWeapon(respawnWeaponName);
                if (restoredWeapon != null &&
                    Inventory.Weapons.GetWeaponSlot(restoredWeapon.Definition).Slot >= 0 &&
                    restoredWeapon != Weapon &&
                    Inventory.Weapons.CanSelectWeapon(restoredWeapon))
                {
                    Weapon = null;
                    AnimationWeapon = null;
                    SetWeaponBottom();
                    PendingWeapon = restoredWeapon;
                    BringupWeapon();
                }
            }
        }

        m_hasNewWeapon = false;
    }

    public void SetDefaultInventory()
    {
        // First give all non-weapon start items (ammo, tokens, etc.) so weapons see starting ammo immediately
        var startWeapons = new List<(EntityDefinition Def, bool ForceInitialWeaponRaise)>();
        foreach (var item in Properties.Player.StartItem)
        {
            var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(item.Name);
            if (def == null)
            {
                Log.Warn($"Invalid player start item: {item.Name}");
                continue;
            }

            if (IsWeapon(def))
                startWeapons.Add((def, item.ForceInitialWeaponRaise));
            else
                GiveItemBase(def, null, false, item.Amount);
        }

        EntityDefinition? startWeaponDef = null;
        EntityDefinition? forceStartWeaponDef = null;
        int bestSelectionOrder = int.MaxValue;
        bool isCustomPlayerClass = !WorldStatic.Dehacked &&
            !Definition.Name.Equals(Constants.PlayerClass, StringComparison.OrdinalIgnoreCase);
        foreach (var (def, forceInitialWeaponRaise) in startWeapons)
        {
            GiveWeapon(def, null, giveDefaultAmmo: false, autoSwitch: false);
            if (forceInitialWeaponRaise)
                forceStartWeaponDef = def;

            if (WorldStatic.Dehacked)
            {
                startWeaponDef = def;
            }
            else if (isCustomPlayerClass)
            {
                // ZDoom APlayerPawn::GiveDefaultInventory raises the first weapon declared in Player.StartItem
                // (regardless of +WEAPON.NO_AUTO_SWITCH, which only suppresses switching on floor pickups).
                startWeaponDef ??= def;
            }
            else if (def.Flags.WeaponNoAutoSwitch())
            {
                continue;
            }
            else if (def.Properties.Weapons.SelectionOrder <= bestSelectionOrder)
            {
                bestSelectionOrder = def.Properties.Weapons.SelectionOrder;
                startWeaponDef = def;
            }
        }

        if (forceStartWeaponDef != null)
            startWeaponDef = forceStartWeaponDef;

        if (startWeaponDef == null && startWeapons.Count > 0)
            startWeaponDef = startWeapons[^1].Def;

        if (startWeaponDef != null)
        {
            var weapon = Inventory.Weapons.GetWeapon(startWeaponDef.Name);
            if (weapon != null)
            {
                SetWeaponBottom();
                PendingWeapon = weapon;
                BringupWeapon();
            }
        }

        Health = Definition.Properties.Health;
        Armor = 0;

        m_hasNewWeapon = false;
    }

    public bool HasNewWeapon() => m_hasNewWeapon;

    public Vec3D GetViewPosition() =>
        new(Position.X, Position.Y, Position.Z + m_viewZ);

    public Vec3D GetPrevViewPosition() =>
        new(PrevPosition.X, PrevPosition.Y, PrevPosition.Z + m_prevViewZ);

    public void SetAndSmoothZ(double z)
    {
        if (Position.Z < z)
        {
            ViewHeight -= z - Position.Z;
            DeltaViewHeight = (Definition.Properties.Player.ViewHeight - ViewHeight) / PlayerViewDivider;
            SetViewHeight();
        }

        Position.Z = z;
    }

    public override void Hit(in Vec3D velocity)
    {
        if (velocity.Z < 0 && OnGround)
        {
            // If we're airborne and just landed on the ground, we need a delay
            // for jumping. This should only happen if we've coming down from a manual jump.
            if (m_isJumping)
                m_jumpTics = JumpDelayTicks;

            // Check if the player is landing where they started. Otherwise a normal jump would play the oof sound.
            bool hardHit = (WorldStatic.World.Gravity > 1 || Position.Z != m_jumpStartZ) && velocity.Z < -(WorldStatic.World.Gravity * 8);
            if (hardHit && !Flags.NoGravity() && !IsDead())
            {
                PlayLandSound();
                DeltaViewHeight = velocity.Z / PlayerViewDivider;
            }

            m_isJumping = false;
            m_jumpStartZ = double.MaxValue;
        }

        if (!Flags.NoGravity() && !Flags.NoClip() && !IsDead() && BlockingBlockLineIndex != -1 &&
            Sector.Friction > Constants.DefaultFriction && (Sector.SectorEffect & SectorEffect.Friction) != 0 &&
            Position.Z <= Sector.Floor.Z &&
            Math.Abs(velocity.X) + Math.Abs(velocity.Y) > 8 &&
            CheckIcyBounceLineAngle(World.Blockmap.BlockLines[BlockingBlockLineIndex].Segment, velocity))
        {
            var existingSound = SoundChannels[(int)SoundChannel.Default];
            if (existingSound == null || !existingSound.AudioDataRef().SoundInfo.Name.EndsWithIgnoreCase("*grunt"))
                PlayGruntSound();
            var bounceVelocity = MathHelper.BounceVelocity(velocity.XY);
            Velocity.X = bounceVelocity.X / 2;
            Velocity.Y = bounceVelocity.Y / 2;
        }

        base.Hit(velocity);
    }

    private bool CheckIcyBounceLineAngle(in Seg2D segment, in Vec3D velocity)
    {
        var onFront = segment.OnRight(Position);
        var velocityAngle = Math.Atan2(velocity.Y, velocity.X);
        var lineAngle = onFront ? segment.Start.Angle(segment.End) : segment.End.Angle(segment.Start);
        var bounceAngle = MathHelper.GetPositiveAngle(velocityAngle - lineAngle);

        return bounceAngle > MathHelper.QuarterPi && bounceAngle < MathHelper.HalfPi + MathHelper.QuarterPi;
    }

    public override void ResetInterpolation()
    {
        ViewHeight = Definition.Properties.Player.ViewHeight;
        m_prevViewZ = m_viewZ;
        PrevAngle = AngleRadians;
        m_prevPitch = PitchRadians;
        DeltaViewHeight = 0;
        PrevWeaponOffset = WeaponOffset;
        PrevWeaponBobOffset = WeaponBobOffset;
        m_prevChaseCam = m_chaseCam;

        ViewAngleRadians = 0;
        ViewPitchRadians = 0;
        m_botVisualCamInitialized = false;

        base.ResetInterpolation();
    }

    public void ResetChaseCamInterpolation()
    {
        m_prevChaseCam = Vec3D.Zero;
    }

    public override void SetRaiseState(bool restoreFlags = true)
    {
        base.SetRaiseState();
        PendingWeapon = Weapon;
        BringupWeapon();
        m_killer = new WeakEntity(null);
    }

    public override bool CanDamage(Entity source, DamageType damageType)
    {
        // Always return true for now - this will likely change with multiplayer options
        return true;
    }

    public void AddToYaw(double delta, bool isMouse)
    {
        if (isMouse)
        {
            ViewAngleRadians += delta;
            return;
        }

        AngleRadians = MathHelper.GetPositiveAngle(AngleRadians + delta);
    }

    public void AddToPitch(double delta, bool isMouse)
    {
        if (isMouse)
        {
            ViewPitchRadians = AddPitch(ViewPitchRadians, delta);
            return;
        }

        PitchRadians = AddPitch(PitchRadians, delta);
    }

    public void SetScriptPitch(double pitchRadians, bool interpolate, bool clamp = false)
    {
        if (clamp)
            pitchRadians = MathHelper.Clamp(pitchRadians, -MaxPitch, MaxPitch);
        PitchRadians = pitchRadians;
        if (!interpolate)
        {
            m_prevPitch = pitchRadians;
            PrevPitchRadians = pitchRadians;
        }
    }

    private static double AddPitch(double pitch, double delta)
    {
        pitch = MathHelper.Clamp(pitch + delta, -MaxPitch, MaxPitch);
        return pitch;
    }

    private Vec3D CalculateChaseCamPos(Vec3D position, double angle, double pitch)
    {
        var unitBack = Vec3D.UnitSphere(angle, pitch) * World.Config.Game.ChaseDistance.Value;
        var unitLeft = Vec2D.UnitCircle(angle + MathHelper.QuarterPi) * World.Config.Game.ChaseOffset.Value;

        position -= unitBack;
        position.Z += World.Config.Game.ChaseHeight;

        position.X -= unitLeft.X;
        position.Y -= unitLeft.Y;

        return position;
    }

    private Vec3D ClampCameraPos(Vec3D playerPos, Vec3D cameraPos, double angle)
    {
        if (Flags.NoClip())
            return cameraPos;

        var distance = (double)World.Config.Game.ChaseDistance.Value;
        var testAngle = angle + MathHelper.Pi;
        // Need to recompute this for use with Math.Tan for slope space math. The world is using spherical coordinates and is not compatible.
        var pitch = Math.Atan((cameraPos.Z - playerPos.Z) / distance);
        var tanPitch = Math.Tan(pitch);
        var zOffset = tanPitch * distance;

        var intersect = Vec3D.Zero;
        var end = new Vec3D(cameraPos.X, cameraPos.Y, playerPos.Z + zOffset);

        var bi = World.FireHitScan(this, playerPos, end, testAngle, pitch, distance, Constants.HitscanTestDamage,
            HitScanOptions.IgnoreEntities | HitScanOptions.NoIgnoreSky, tanPitch, ref intersect, out var hitSector, out var hitPlane3D);

        if (bi.HasValue && bi.Value.GetIndex(out var blockLine) == Physics.Blockmap.IntersectType.Line)
        {
            ref var line = ref World.Blockmap.BlockLines[blockLine];
            var angleToWall = intersect.Angle(playerPos.XY);
            var unit = Vec2D.UnitCircle(angleToWall);
            cameraPos.X = intersect.X + unit.X;
            cameraPos.Y = intersect.Y + unit.Y;

            if (!ShaderVars.ReversedZ)
                cameraPos = PushFromWall(cameraPos, line.Segment);
        }

        if (hitSector != null && hitSector.Sector3D != null)
            hitPlane3D = hitSector.Floor;

        const double PlaneOffset = 4;
        if (hitPlane3D != null)
        {
            if (hitPlane3D.Facing == SectorPlaneFace.Floor)
                cameraPos.Z = Math.Min(hitPlane3D.Z - PlaneOffset, cameraPos.Z);
            else
                cameraPos.Z = Math.Min(hitPlane3D.Z + PlaneOffset, cameraPos.Z);
        }
        if (hitSector != null)
        {
            cameraPos.Z = Math.Max(hitSector.Floor.Z + PlaneOffset, cameraPos.Z);
            cameraPos.Z = Math.Min(hitSector.Ceiling.Z - PlaneOffset, cameraPos.Z);
        }
        else
        {
            cameraPos.Z = Math.Max(HighestFloorZ + PlaneOffset, cameraPos.Z);
            cameraPos.Z = Math.Min(LowestCeilingZ - PlaneOffset, cameraPos.Z);
        }

        if (hitSector == null && hitPlane3D == null)
        {
            var testEntity = World.TestClampEntity;
            testEntity.Radius = Radius;
            testEntity.Height = 1;
            testEntity.Position = cameraPos;
            testEntity.PrevPosition = cameraPos;

            World.Link(testEntity);

            var lowestCeilingZ = testEntity.LowestCeilingZ - PlaneOffset;
            var highestFloorZ = testEntity.HighestFloorZ + PlaneOffset;

            cameraPos.Z = Math.Max(highestFloorZ, cameraPos.Z);
            cameraPos.Z = Math.Min(lowestCeilingZ, cameraPos.Z);

            testEntity.UnlinkFromWorld();
        }

        return cameraPos;
    }

    private static Vec3D PushFromWall(Vec3D cameraPos, in Seg2D line)
    {
        var wallAngle = line.Start.Angle(line.End);
        var tx = Math.Cos(wallAngle);
        var ty = Math.Sin(wallAngle);
        var frontSide = line.OnRight(cameraPos);

        var normal = frontSide ? new Vec2D(ty, -tx) : new Vec2D(-ty, tx);
        normal.Normalize();

        cameraPos.X += normal.X * 8.0;
        cameraPos.Y += normal.Y * 8.0;
        return cameraPos;
    }

    public bool IsChaseCamera() => World.Config.Game.Chase.Value || (World.Config.Game.DeathCamera.Value && IsDead());

    public OldCamera GetCamera(double t, CameraOptions options = CameraOptions.Default)
    {
        var originalPos = GetViewPosition();
        var currentPos = originalPos;
        var prevPos = GetPrevViewPosition();

        var chase = IsChaseCamera() && !World.IsFreeCamMode;
        if (chase)
        {
            originalPos.Z -= m_viewBob;
            originalPos = CalculateChaseCamPos(originalPos, AngleRadians, PitchRadians);
            originalPos = ClampCameraPos(new Vec3D(Position.X, Position.Y, Position.Z + Height), originalPos, AngleRadians);
            currentPos = originalPos;

            if (m_prevChaseCam.X == 0 && m_prevChaseCam.Y == 0 && m_prevChaseCam.Z == 0)
                m_prevChaseCam = currentPos;

            m_chaseCam = currentPos;
            prevPos = m_prevChaseCam;
        }
        else
        {
            ResetChaseCamInterpolation();
        }

        if ((options & CameraOptions.EarthQuake) != 0)
            currentPos += UpdateQuake(t);

        var position = prevPos.Interpolate(currentPos, t);
        if (chase)
            position = ClampCameraPos(new Vec3D(Position.X, Position.Y, Position.Z + Height), position, AngleRadians);

        CheckLineClip(currentPos);
        position = CheckPlaneClip(currentPos, prevPos, position);
        if (!Flags.NoClip() && !chase)
        {
            if (position.Z <= HighestFloorZ)
                position.Z = HighestFloorZ + 1;
            if (!ShaderVars.ReversedZ && position.Z > LowestCeilingZ - 8)
                position.Z = LowestCeilingZ - 8;            
        }

        double playerAngle = AngleRadians;
        double playerPitch = PitchRadians;

        if (!m_strafeCommand && !WorldStatic.World.Config.ShouldInterpolateMouse() && !IsMaxFpsTickRate() &&
            !IsFrozen() && (ScriptCheatsMask & 2048) == 0)
        {
            playerAngle += ViewAngleRadians;
            playerPitch = MathHelper.Clamp(playerPitch + ViewPitchRadians, -MaxPitch, MaxPitch);
        }

        // When rendering, we always want the most up-to-date values. We
        // would only want to interpolate here if looking at another player
        // and would likely need to add more logic for wrapping around if
        // the player rotates from 359 degrees -> 2 degrees since that will
        // interpolate in the wrong direction.
        float roll = (float)(PrevRollRadians + t * (RollRadians - PrevRollRadians));
        double rawYaw;
        double rawPitch;
        if (m_interpolateAngle)
        {
            double prev = MathHelper.GetPositiveAngle(PrevAngle);
            double current = MathHelper.GetPositiveAngle(playerAngle);
            double diff = Math.Abs(prev - current);

            if (diff >= MathHelper.Pi)
            {
                if (prev > current)
                    prev -= MathHelper.TwoPi;
                else
                    current -= MathHelper.TwoPi;
            }

            rawYaw = MathHelper.GetPositiveAngle(prev + t * (current - prev));
            rawPitch = m_prevPitch + t * (playerPitch - m_prevPitch);
        }
        else
        {
            rawYaw = MathHelper.GetPositiveAngle(playerAngle);
            rawPitch = playerPitch;
        }

        if (World is WorldBase { PlaytestBot: not null } && !IsDead() && !World.IsFreeCamMode && !IsMaxFpsTickRate())
        {
            SmoothBotVisualCamera(rawYaw, rawPitch, t, out float smoothYaw, out float smoothPitch);
            m_camera.Set(position.Float, originalPos.Float, smoothYaw, smoothPitch, roll);
        }
        else
        {
            m_botVisualCamInitialized = false;
            m_camera.Set(position.Float, originalPos.Float, (float)rawYaw, (float)rawPitch, roll);
        }

        return m_camera;
    }

    private void SmoothBotVisualCamera(double rawYaw, double rawPitch, double tickFraction, out float yaw, out float pitch)
    {
        // Render-only One-Euro filter on the bot's visual camera orientation:
        // attenuates high-frequency obstacle-detour / aim micro-jitter while keeping cutoff wide open
        // on deliberate turns and snapping cleanly on large target switches or teleports.
        // Never touches gameplay AngleRadians / PitchRadians, aiming, movement, strafing, or steering.
        const double MinCutoffHz = 2.6;
        const double SpeedBeta = 4.5;
        const double DerivCutoffHz = 2.0;
        const double SnapYawRad = 0.78;   // ~45 deg instant target jump snap
        const double SnapPitchRad = 0.65;

        double clampedFrac = Math.Clamp(tickFraction, 0.0, 1.0);
        double now = (World.Gametick + clampedFrac) / Constants.TicksPerSecond;
        double dt = now - m_botVisualCamTime;

        if (!m_botVisualCamInitialized || Flags.Teleported() || dt < -1e-6 || dt > 0.25)
        {
            m_botVisualYaw = rawYaw;
            m_botVisualPitch = rawPitch;
            m_botVisualPrevRawYaw = rawYaw;
            m_botVisualPrevRawPitch = rawPitch;
            m_botVisualYawVel = 0.0;
            m_botVisualPitchVel = 0.0;
            m_botVisualCamTime = now;
            m_botVisualCamInitialized = true;
            yaw = (float)rawYaw;
            pitch = (float)rawPitch;
            return;
        }

        if (dt > 1e-6)
        {
            double yawErr = NormalizeSignedAngle(rawYaw - m_botVisualYaw);
            double pitchErr = rawPitch - m_botVisualPitch;

            if (Math.Abs(yawErr) > SnapYawRad || Math.Abs(pitchErr) > SnapPitchRad)
            {
                m_botVisualYaw = rawYaw;
                m_botVisualPitch = rawPitch;
                m_botVisualYawVel = 0.0;
                m_botVisualPitchVel = 0.0;
            }
            else
            {
                double derivAlpha = ComputeOneEuroAlpha(DerivCutoffHz, dt);
                double rawYawVel = NormalizeSignedAngle(rawYaw - m_botVisualPrevRawYaw) / dt;
                double rawPitchVel = (rawPitch - m_botVisualPrevRawPitch) / dt;

                m_botVisualYawVel += derivAlpha * (rawYawVel - m_botVisualYawVel);
                m_botVisualPitchVel += derivAlpha * (rawPitchVel - m_botVisualPitchVel);

                double yawCutoff = MinCutoffHz + SpeedBeta * Math.Abs(m_botVisualYawVel);
                double pitchCutoff = MinCutoffHz + SpeedBeta * Math.Abs(m_botVisualPitchVel);

                double yawAlpha = ComputeOneEuroAlpha(yawCutoff, dt);
                double pitchAlpha = ComputeOneEuroAlpha(pitchCutoff, dt);

                m_botVisualYaw = MathHelper.GetPositiveAngle(m_botVisualYaw + yawAlpha * yawErr);
                m_botVisualPitch = MathHelper.Clamp(m_botVisualPitch + pitchAlpha * pitchErr, -MaxPitch, MaxPitch);
            }

            m_botVisualPrevRawYaw = rawYaw;
            m_botVisualPrevRawPitch = rawPitch;
            m_botVisualCamTime = now;
        }

        yaw = (float)m_botVisualYaw;
        pitch = (float)m_botVisualPitch;
    }

    private static double ComputeOneEuroAlpha(double cutoffHz, double dt)
    {
        double tau = 1.0 / (MathHelper.TwoPi * cutoffHz);
        return 1.0 / (1.0 + tau / dt);
    }

    private static double NormalizeSignedAngle(double delta)
    {
        while (delta > MathHelper.Pi)
            delta -= MathHelper.TwoPi;
        while (delta < -MathHelper.Pi)
            delta += MathHelper.TwoPi;
        return delta;
    }

    private Vec3D UpdateQuake(double t)
    {
        // Update at 70 times per second instead of 35 so it's more smooth like my brain.
        var quakeTick = World.GameTicker * 2 + (t >= 0.5 ? 1 : 0);
        if (quakeTick != m_lastQuakeTick)
        {
            var quakeIntensity = World.SpecialManager.GetQuakeIntensity(this);
            if (quakeIntensity == Vec3D.Zero)
            {
                m_quake = Vec3D.Zero;
                return m_quake;
            }

            var angle = World.SecondaryRandom.NextAngle();
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            m_quake.X = cos * quakeIntensity.X * 2;
            m_quake.Y = sin * quakeIntensity.Y * 2;
            m_quake.Z = sin * quakeIntensity.Z * 2;
            m_lastQuakeTick = quakeTick;
        }
        return m_quake;
    }

    private void CheckLineClip(in Vec3D pos)
    {
        if (ShaderVars.ReversedZ)
            return;

        ViewLineClip = false;
        var box = new Box2D(pos.X, pos.Y, Radius);
        var blockmap = WorldStatic.World.Blockmap;
        var blockLines = WorldStatic.World.Blockmap.BlockLines;
        var it = blockmap.CreateBoxIteration(box);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref WorldStatic.World.Blockmap.Lines[by * it.Width + bx];
                int count = block.BlockLineIndex + block.BlockLineCount;
                for (int i = count - 1; i >= block.BlockLineIndex; i--)
                {
                    ref var blockLine = ref blockLines[i];
                    if (!box.Intersects(blockLine.Segment))
                        continue;

                    var line = WorldStatic.World.Lines[blockLine.LineId];
                    if (line.Front.Middle.TextureHandle != Constants.NoTextureIndex ||
                        (line.Back != null && line.Back.Middle.TextureHandle != Constants.NoTextureIndex))
                    {
                        ViewLineClip = true;
                        return;
                    }
                }
            }
        }
    }

    public void SetInterpolation()
    {
        m_interpolateAngle = ShouldInterpolate();

        PrevPosition = Position;
        PrevAngle = AngleRadians;
        m_prevPitch = PitchRadians;
        m_prevViewZ = m_viewZ;
        m_prevChaseCam = m_chaseCam;
    }

    public void PlayerTick()
    {
        // Matching Doom behavior for A_Saw
        if (Flags.JustAttacked())
        {
            TickCommand.AngleTurn = 0;
            TickCommand.SideMoveSpeed = 0;
            TickCommand.ForwardMoveSpeed = 3.125;
            Flags.ClearJustAttacked();
        }

        PrevWeaponOffset = WeaponOffset;
        PrevWeaponBobOffset = WeaponBobOffset;

        Inventory.Tick();
        AnimationWeapon?.Tick();
        StatusBar.Tick();

        // Match Boom functionality that continually checks to change weapons in G_BuildTickCmd
        if (AttackDown && !CheckAmmo() && PendingWeapon == null)
            TrySwitchWeapon();

        if (m_jumpTics > 0)
            m_jumpTics--;

        ViewHeight += DeltaViewHeight;

        if (DamageCount > 0)
            DamageCount--;

        if (BonusCount > 0)
            BonusCount--;

        if (ScriptMugshotTics > 0)
        {
            ScriptMugshotTics--;
            if (ScriptMugshotTics == 0)
                ScriptMugshotState = null;
        }

        if (m_deathTics > 0)
        {
            m_deathTics--;
            if (ViewHeight > DeathHeight)
                ViewHeight -= 1.0;
            else
                m_deathTics = 0;
        }

        SetBob();
        SetViewHeight();
        SetRunningFrameState();
        CheckAirSupply();

        if (IsDead())
            DeathTick();

        m_hasNewWeapon = false;
    }

    private void CheckAirSupply()
    {
        if (WaterSubmersionLevel < SubmersionLevel.Full || IsInvulnerable)
            ResetAirSupply();
        else
            AirTicks--;

        if (AirTicks < 0 && (World.Gametick & 31) == 0)
            World.DamageEntity(this, null, Math.Abs(AirTicks) / (int)Constants.TicksPerSecond, DamageType.Drowning, thrust: Thrust.None, customDamageType: "Drowning");
    }

    public void SetScriptMugshotState(string? state, int durationTics = 70)
    {
        if (string.IsNullOrEmpty(state))
        {
            ScriptMugshotState = null;
            ScriptMugshotTics = 0;
            return;
        }
        ScriptMugshotState = state;
        ScriptMugshotTics = Math.Max(1, durationTics);
    }

    public void ResetAirSupply(bool playSound = true)
    {
        if (playSound && AirTicks < 0)
            World.SoundManager.CreateSoundOn(this, "*gasp", new(this));
        AirTicks = World.MapInfo.AirSupply;
    }

    public override void SoundCreated(SoundInfo soundInfo, IAudioSource? audioSource, SoundChannel channel)
    {
        if (audioSource != null && (uint)audioSource.AudioDataRef().ChannelId >= (uint)SoundChannels.Length)
            return;
        if ((uint)channel < (uint)SoundChannels.Length)
            SoundChannels[(int)channel] = audioSource;
    }

    public override bool TryClearSound(string sound, SoundChannel channel, out IAudioSource? clearedSound)
    {
        if ((uint)channel >= (uint)SoundChannels.Length)
        {
            clearedSound = null;
            return false;
        }

        IAudioSource? audioSource = SoundChannels[(int)channel];
        if (audioSource != null &&
            (string.IsNullOrEmpty(sound) || audioSource.AudioDataRef().SoundInfo.Name.Equals(sound, StringComparison.OrdinalIgnoreCase)))
        {
            clearedSound = audioSource;
            SoundChannels[(int)channel] = null;
            return true;
        }

        clearedSound = null;
        return false;
    }

    public override bool HasSound(string sound, SoundChannel channel)
    {
        if ((uint)channel >= (uint)SoundChannels.Length)
            return false;
        var audioSource = SoundChannels[(int)channel];
        return audioSource != null && audioSource.AudioDataRef().SoundInfo.Name.EqualsIgnoreCase(sound);
    }

    public override void ClearSound(IAudioSource audioSource, SoundChannel channel)
    {
        if ((uint)channel < (uint)SoundChannels.Length && ReferenceEquals(SoundChannels[(int)channel], audioSource))
            SoundChannels[(int)channel] = null;
    }

    private Vec3D CheckPlaneClip(Vec3D pos, Vec3D prevPos, Vec3D interpolatedPos)
    {
        ViewPlaneClip = false;
        if (ShaderVars.ReversedZ || Sector.TransferHeights == null)
            return interpolatedPos;

        var transferView = TransferHeights.GetView(Sector, pos.Z);
        var prevTransferView = TransferHeights.GetView(Sector, prevPos.Z);
        var transferViewInterpolated = TransferHeights.GetView(Sector, interpolatedPos.Z);
        var sector = Sector.GetRenderSector(Sector, interpolatedPos.Z);

        double viewZ = interpolatedPos.Z;
        double viewClipZ = transferViewInterpolated == TransferHeightView.Middle ? sector.Floor.Z : sector.Ceiling.Z;
        double viewDiff = Math.Abs(viewZ - viewClipZ);
        if (viewDiff < 10)
            ViewPlaneClip = true;

        // Check for when the transfer height plane is really close to the player camera z
        // This forces the view to be +0.25 or -0.25 of the transfer heights floor
        // Otherwise the clip is too close and looks terrible
        const double MinPlaneView = 0.25;
        double viewOffsetZ = 0;
        if (viewDiff < MinPlaneView)
            viewOffsetZ = transferView == TransferHeightView.Middle ? MinPlaneView : -MinPlaneView;

        // Can't interpolate z if changing transfer heights views
        if (transferView != prevTransferView || viewOffsetZ != 0)
            return new Vec3D(interpolatedPos.X, interpolatedPos.Y, pos.Z + viewOffsetZ);

        interpolatedPos.Z += viewOffsetZ;
        return interpolatedPos;
    }

    private bool IsInSpawnSequence()
    {
        if (!Definition.SpawnState.HasValue)
            return false;

        int spawnIdx = Definition.SpawnState.Value;
        if (FrameState.Frame.MasterFrameIndex == spawnIdx)
            return true;

        var frames = WorldStatic.Frames;
        return (uint)spawnIdx < (uint)frames.Count &&
               frames[spawnIdx].ContainsInSequence(FrameState.Frame, frames);
    }

    private void SetRunningFrameState()
    {
        if (!Definition.SeeState.HasValue || IsDead())
            return;

        // Match GZDoom P_MovePlayer: frozen players (CF_FROZEN / CF_TOTALLYFROZEN / FrozenTics) cannot move
        // and must not transition Spawn -> See while frozen (interrupting Spawn initialization such as Brutal Doom's
        // brief SetPlayerProperty(0, 1, 0) ... SetPlayerProperty(0, 0, 0) respawn guard leaves the player stuck frozen).
        if (IsFrozen() || (ScriptCheatsMask & (64 | 2048)) != 0)
            return;

        bool hasMoveSpeed = TickCommand.ForwardMoveSpeed > 0 || TickCommand.SideMoveSpeed > 0;

        // Toggle between spawn and see states (stopped and running) based on movement
        if (hasMoveSpeed && Definition.SpawnState.HasValue && Definition.SeeState.HasValue)
        {
            if (IsInSpawnSequence())
                FrameState.SetFrameIndex(this, Definition.SeeState.Value);
        }
        else if (!hasMoveSpeed && Velocity == Vec3D.Zero && Definition.SpawnState.HasValue &&
            FrameState.Frame.MasterFrameIndex != Definition.SpawnState.Value &&
            // Doom hard-coded this to check for any of the 4 running states S_PLAY_RUN1 - S_PLAY_RUN4;
            // unsigned comparison prevents negative offsets (e.g. states before SeeState) from resetting to Spawn.
            (uint)(FrameState.Frame.MasterFrameIndex - Definition.SeeState.Value) < 4)
        {
            FrameState.SetFrameIndex(this, Definition.SpawnState.Value);
        }
    }

    private static bool IsMaxFpsTickRate() =>
        WorldStatic.World.Config.Render.MaxFPS != 0 && WorldStatic.World.Config.Render.MaxFPS <= Constants.TicksPerSecond;

    protected bool ShouldInterpolate()
    {
        if (IsMaxFpsTickRate())
            return false;

        if (WorldStatic.World.Config.ShouldInterpolateMouse())
            return true;

        return TickCommand.AngleTurn != 0 || TickCommand.PitchTurn != 0 || IsDead() || WorldStatic.World.PlayingDemo || World is WorldBase { PlaytestBot: not null };
    }

    public int GetAmmoCapacity(EntityDefinition definition)
    {
        var baseDef = Inventory.GetBaseAmmoDef(definition);
        string baseName = Inventory.GetBaseInventoryName(baseDef);
        if (ScriptAmmoCapacities != null && ScriptAmmoCapacities.TryGetValue(baseName, out int overrideCap))
            return overrideCap;

        int cap = baseDef.Properties.Inventory.MaxAmount;
        if (baseDef.IsType(Inventory.AmmoClassName) && Inventory.HasItemOfClass(Inventory.BackPackBaseClassName))
        {
            int bpCap = baseDef.Properties.Ammo.BackpackMaxAmount;
            if (bpCap > cap)
                cap = bpCap;
        }
        return cap;
    }

    public void SetAmmoCapacity(EntityDefinition definition, int amount)
    {
        var baseDef = Inventory.GetBaseAmmoDef(definition);
        string baseName = Inventory.GetBaseInventoryName(baseDef);
        ScriptAmmoCapacities ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ScriptAmmoCapacities[baseName] = Math.Max(0, amount);
    }

    /// <summary>
    /// Matches GZDoom BackpackItem::AttachToOwner: on first backpack pickup, raise any
    /// script-adjusted ammo capacity below the ammo's BackpackMaxAmount up to BackpackMaxAmount
    /// without ever lowering capacities already upgraded above it.
    /// </summary>
    public void ApplyBackpackAmmoCapacities(EntityDefinitionComposer definitionComposer)
    {
        if (ScriptAmmoCapacities == null || ScriptAmmoCapacities.Count == 0)
            return;

        var ammoDefinitions = definitionComposer.GetAmmoDefinitions();
        for (int i = 0; i < ammoDefinitions.Count; i++)
        {
            var baseDef = Inventory.GetBaseAmmoDef(ammoDefinitions[i]);
            string baseName = Inventory.GetBaseInventoryName(baseDef);
            if (!ScriptAmmoCapacities.TryGetValue(baseName, out int currentCap))
                continue;

            int bpCap = baseDef.Properties.Ammo.BackpackMaxAmount;
            if (bpCap > 0 && currentCap < bpCap)
                ScriptAmmoCapacities[baseName] = bpCap;
        }
    }

    private void UpdateScriptButtons()
    {
        PrevScriptButtons = ScriptButtons;
        PrevScriptUserButtons = m_lastTickScriptUserButtons;
        int userBtns = ScriptUserButtons | PendingScriptUserButtons;
        PendingScriptUserButtons = 0;
        m_lastTickScriptUserButtons = userBtns;
        int btns = userBtns;
        if (TickCommand.Has(TickCommands.Attack)) btns |= 0x1;
        if (TickCommand.Has(TickCommands.Use)) btns |= 0x2;
        if (TickCommand.Has(TickCommands.Jump)) btns |= 0x4;
        if (TickCommand.Has(TickCommands.Crouch)) btns |= 0x8;
        if (TickCommand.Has(TickCommands.AltAttack)) btns |= 0x20;
        if (TickCommand.Has(TickCommands.Speed)) btns |= 0x100;
        if (TickCommand.Has(TickCommands.Strafe)) btns |= 0x200;
        if (TickCommand.Has(TickCommands.Right) || TickCommand.SideMoveSpeed > 0) btns |= 0x400;
        if (TickCommand.Has(TickCommands.Left) || TickCommand.SideMoveSpeed < 0) btns |= 0x800;
        if (TickCommand.Has(TickCommands.Backward) || TickCommand.ForwardMoveSpeed < 0) btns |= 0x1000;
        if (TickCommand.Has(TickCommands.Forward) || TickCommand.ForwardMoveSpeed > 0) btns |= 0x2000;
        if (TickCommand.Has(TickCommands.TurnRight)) btns |= 0x4000;
        if (TickCommand.Has(TickCommands.TurnLeft)) btns |= 0x8000;
        if (TickCommand.Has(TickCommands.LookUp)) btns |= 0x10000;
        if (TickCommand.Has(TickCommands.LookDown)) btns |= 0x20000;
        if (TickCommand.Has(TickCommands.User1)) btns |= 0x200000;
        if (TickCommand.Has(TickCommands.User2)) btns |= 0x400000;
        if (TickCommand.Has(TickCommands.User3)) btns |= 0x800000;
        if (TickCommand.Has(TickCommands.User4)) btns |= 0x1000000;
        ScriptButtons = btns;

        double fwdNorm = ForwardMovementSpeedRun > 0 ? TickCommand.ForwardMoveSpeed / ForwardMovementSpeedRun : 0;
        double sideNorm = SideMovementSpeedRun > 0 ? TickCommand.SideMoveSpeed / SideMovementSpeedRun : 0;
        if (fwdNorm == 0)
        {
            if (TickCommand.Has(TickCommands.Forward)) fwdNorm = 1.0;
            else if (TickCommand.Has(TickCommands.Backward)) fwdNorm = -1.0;
        }
        if (sideNorm == 0)
        {
            if (TickCommand.Has(TickCommands.Right)) sideNorm = 1.0;
            else if (TickCommand.Has(TickCommands.Left)) sideNorm = -1.0;
        }
        ScriptForwardMove = (int)Math.Clamp(Math.Round(fwdNorm * 12800.0), -12800, 12800);
        ScriptSideMove = (int)Math.Clamp(Math.Round(sideNorm * 12800.0), -12800, 12800);
    }

    public void HandleTickCommand()
    {
        ScriptLastYawInput = TickCommand.MouseAngle + TickCommand.AngleTurn;
        ScriptLastPitchInput = TickCommand.MousePitch + TickCommand.PitchTurn;
        UpdateScriptButtons();
        m_strafeCommand = TickCommand.Has(TickCommands.Strafe);
        if (TickCommand.Has(TickCommands.Use))
            WorldStatic.World.EntityUse(this);

        if (IsDead() || IsFrozen() || (ScriptCheatsMask & 2048) != 0)
            return;

        if (TickCommand.AngleTurn != 0 && !m_strafeCommand)
            AddToYaw(TickCommand.AngleTurn, false);

        if (TickCommand.PitchTurn != 0)
            AddToPitch(TickCommand.PitchTurn, false);

        bool propFrozen = (ScriptCheatsMask & 64) != 0; // CF_FROZEN blocks movement/jump but allows look/weapons
        Vec3D movement = Vec3D.Zero;
        if (!propFrozen)
        {
            movement += CalculateForwardMovement(TickCommand.ForwardMoveSpeed);
            movement += CalculateStrafeMovement(TickCommand.SideMoveSpeed);

            if (TickCommand.ForwardMoveSpeed != 0 || TickCommand.SideMoveSpeed != 0)
            {
                var moveFactor = PhysicsManager.GetMoveFactor(this);
                movement.X *= moveFactor.Factor;
                movement.Y *= moveFactor.Factor;
            }

            if (TickCommand.Has(TickCommands.Jump))
            {
                if (Flags.NoGravity())
                {
                    // This z velocity overrides z movement velocity
                    movement.Z = 0;
                    Velocity.Z = GetForwardMovementSpeed() * 2;
                }
                else
                {
                    Jump();
                }
            }
        }

        if (movement != Vec3D.Zero)
        {
            if (!OnGround && !Flags.NoGravity() && WaterSubmersionLevel == SubmersionLevel.None)
                movement *= World.ScriptAirControl ?? World.MapInfo.AirControl ?? World.ArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GameDefaults?.AirControl ?? AirControl;

            Velocity.X += MathHelper.Clamp(movement.X, -MaxMovement, MaxMovement);
            Velocity.Y += MathHelper.Clamp(movement.Y, -MaxMovement, MaxMovement);
            Velocity.Z += MathHelper.Clamp(movement.Z, -MaxMovement, MaxMovement);
        }

        if (TickCommand.WeaponScroll != 0)
        {
            var slot = Inventory.Weapons.GetNextSlot(this, TickCommand.WeaponScroll);
            ChangePlayerWeaponSlot(slot);
        }
        else if (TickCommand.Has(TickCommands.NextWeapon))
        {
            var slot = Inventory.Weapons.GetNextSlot(this);
            ChangePlayerWeaponSlot(slot);
        }
        else if (TickCommand.Has(TickCommands.PreviousWeapon))
        {
            var slot = Inventory.Weapons.GetPreviousSlot(this);
            ChangePlayerWeaponSlot(slot);
        }
        else if (GetWeaponSlotCommand(TickCommand) != TickCommands.None)
        {
            TickCommands weaponSlotCommand = GetWeaponSlotCommand(TickCommand);
            int slot = GetWeaponSlot(weaponSlotCommand);
            Weapon? weapon = null;
            if (WeaponSlot == slot)
            {
                var nextSlot = Inventory.Weapons.GetNextSubSlot(this);
                if (nextSlot.Slot != -1)
                    weapon = Inventory.Weapons.GetWeapon(nextSlot.Slot, nextSlot.SubSlot);
            }
            else
            {
                weapon = Inventory.Weapons.GetWeapon(slot, Inventory.Weapons.GetBestSubSlot(slot));
            }

            if (weapon != null)
                ChangeWeapon(weapon, allowInstantInterrupt: false);
        }
        else if (GetWeaponGroupCommand(TickCommand) != TickCommands.None)
        {
            ExecuteWeaponGroup(TickCommand);
        }

        if (TickCommand.Has(TickCommands.CenterView))
            PitchRadians = 0;

        if (!m_strafeCommand)
        {
            AngleRadians += MathHelper.GetPositiveAngle(TickCommand.MouseAngle);
            PitchRadians = AddPitch(PitchRadians, TickCommand.MousePitch);
        }

        HasMovementXY = Math.Abs(movement.X) > 0 || Math.Abs(movement.Y) > 0;
        HasMovementZ = movement.Z > 0;
    }

    private Vec3D CalculateForwardMovement(double speed)
    {
        if (Flags.NoGravity() || WaterSubmersionLevel >= SubmersionLevel.MoreThanHalf)
            return Vec3D.UnitSphere(AngleRadians, PitchRadians) * speed;

        return new(Math.Cos(AngleRadians) * speed, Math.Sin(AngleRadians) * speed, 0);
    }

    private Vec3D CalculateStrafeMovement(double speed)
    {
        double rightRotateAngle = AngleRadians - MathHelper.HalfPi;
        double x = Math.Cos(rightRotateAngle) * speed;
        double y = Math.Sin(rightRotateAngle) * speed;

        return new Vec3D(x, y, 0);
    }

    private static int GetWeaponSlot(TickCommands tickCommand) => tickCommand switch
    {
        TickCommands.WeaponSlot1 => 1,
        TickCommands.WeaponSlot2 => 2,
        TickCommands.WeaponSlot3 => 3,
        TickCommands.WeaponSlot4 => 4,
        TickCommands.WeaponSlot5 => 5,
        TickCommands.WeaponSlot6 => 6,
        TickCommands.WeaponSlot7 => 7,
        TickCommands.WeaponSlot8 => 8,
        TickCommands.WeaponSlot9 => 9,
        TickCommands.WeaponSlot0 => 0,
        _ => -1,
    };

    private static readonly TickCommands[] WeaponSlotCommands =
    [
        TickCommands.WeaponSlot1,
        TickCommands.WeaponSlot2,
        TickCommands.WeaponSlot3,
        TickCommands.WeaponSlot4,
        TickCommands.WeaponSlot5,
        TickCommands.WeaponSlot6,
        TickCommands.WeaponSlot7,
        TickCommands.WeaponSlot8,
        TickCommands.WeaponSlot9,
        TickCommands.WeaponSlot0,
    ];

    private static TickCommands GetWeaponSlotCommand(TickCommand tickCommand)
    {
        for (int i = 0; i < WeaponSlotCommands.Length; i++)
        {
            if (tickCommand.Has(WeaponSlotCommands[i]))
                return WeaponSlotCommands[i];
        }
        return TickCommands.None;
    }

    private void ChangePlayerWeaponSlot(WeaponSlot slot)
    {
        if (slot.Slot != WeaponSlot || slot.SubSlot != WeaponSubSlot)
        {
            var weapon = Inventory.Weapons.GetWeapon(slot.Slot, slot.SubSlot);
            if (weapon != null)
                ChangeWeapon(weapon, allowInstantInterrupt: false);
        }
    }

    private static int GetWeaponGroupIndex(TickCommands tickCommand) =>
        (int)tickCommand - (int)TickCommands.WeaponGroup1;
    
    private static readonly TickCommands[] WeaponGroupCommands =
    [
        TickCommands.WeaponGroup1,
        TickCommands.WeaponGroup2,
        TickCommands.WeaponGroup3,
        TickCommands.WeaponGroup4
    ];

    private static TickCommands GetWeaponGroupCommand(TickCommand tickCommand)
    {
        for (int i = 0; i < WeaponGroupCommands.Length; i++) {
            if (tickCommand.Has(WeaponGroupCommands[i]))
                return WeaponGroupCommands[i];
        }
        return TickCommands.None;
    }

    private readonly WeaponSlots[,] m_WeaponGroups = new WeaponSlots[4,3];
    private WeaponSlots[,] GetWeaponGroups()
    {
        m_WeaponGroups[0,0] = WorldStatic.World.Config.Player.Group1Weapon1;
        m_WeaponGroups[0,1] = WorldStatic.World.Config.Player.Group1Weapon2;
        m_WeaponGroups[0,2] = WorldStatic.World.Config.Player.Group1Weapon3;
        m_WeaponGroups[1,0] = WorldStatic.World.Config.Player.Group2Weapon1;
        m_WeaponGroups[1,1] = WorldStatic.World.Config.Player.Group2Weapon2;
        m_WeaponGroups[1,2] = WorldStatic.World.Config.Player.Group2Weapon3;
        m_WeaponGroups[2,0] = WorldStatic.World.Config.Player.Group3Weapon1;
        m_WeaponGroups[2,1] = WorldStatic.World.Config.Player.Group3Weapon2;
        m_WeaponGroups[2,2] = WorldStatic.World.Config.Player.Group3Weapon3;
        m_WeaponGroups[3,0] = WorldStatic.World.Config.Player.Group4Weapon1;
        m_WeaponGroups[3,1] = WorldStatic.World.Config.Player.Group4Weapon2;
        m_WeaponGroups[3,2] = WorldStatic.World.Config.Player.Group4Weapon3;
        return m_WeaponGroups;
    }
    private int m_CurrentGroup = -1;
    private int m_CurrentGroupIndex = -1;

    private void ExecuteWeaponGroup(TickCommand tickCommand)
    {
        var groupNumber = GetWeaponGroupIndex(GetWeaponGroupCommand(tickCommand));
        var weaponGroups = GetWeaponGroups();
        int currentIndex = -1;
        if (groupNumber == m_CurrentGroup) 
        {
            currentIndex = m_CurrentGroupIndex;
        }
        int resultingIndex = 0;
        Weapon? selectedWeapon = null;
        for (int slotIndex = 0; slotIndex < weaponGroups.GetLength(1); slotIndex++) 
        {
            var slot = weaponGroups[groupNumber,slotIndex];
            if (slot != WeaponSlots.None) 
            {
                Weapon? weapon = null;
                if (WeaponSlot == (int)slot)
                {
                    var nextSlot = Inventory.Weapons.GetNextSubSlot(this);
                    if (nextSlot.Slot != -1 && nextSlot.SubSlot != WeaponSubSlot)
                        weapon = Inventory.Weapons.GetWeapon(nextSlot.Slot, nextSlot.SubSlot);
                }
                else
                {
                    weapon = Inventory.Weapons.GetWeapon((int)slot, Inventory.Weapons.GetBestSubSlot((int)slot));
                }

                if (weapon != null) 
                {
                    if (slotIndex > currentIndex) 
                    {
                        selectedWeapon = weapon;
                        resultingIndex = slotIndex;
                        break;
                    } 
                    else if (selectedWeapon == null && slotIndex != currentIndex) // Only grab the first result before the current index
                    {
                        selectedWeapon = weapon;
                        resultingIndex = slotIndex;
                    }
                }
            }
        }
        if (selectedWeapon != null)
        {
            ChangeWeapon(selectedWeapon, allowInstantInterrupt: false);
            m_CurrentGroup = groupNumber;
            m_CurrentGroupIndex = resultingIndex;
        }
    }

    private void DeathTick()
    {
        if (PitchRadians > 0.0)
        {
            PitchRadians -= Math.PI / Definition.Properties.Player.ViewHeight;
            if (PitchRadians < 0.0)
                PitchRadians = 0.0;
        }
        else if (PitchRadians < 0.0)
        {
            PitchRadians += Math.PI / Definition.Properties.Player.ViewHeight;
            if (PitchRadians > 0.0)
                PitchRadians = 0.0;
        }

        var killer = m_killer.Get();
        if (killer != null)
        {
            double angle = MathHelper.GetPositiveAngle(Position.Angle(killer.Position));
            double diff = angle - AngleRadians;
            double addAngle = 0.08726646; // 5 Degrees

            if (diff < addAngle && diff > -addAngle)
            {
                AngleRadians = angle;
            }
            else
            {
                if (MathHelper.GetPositiveAngle(diff) < Math.PI)
                    AngleRadians += addAngle;
                else
                    AngleRadians -= addAngle;

                AngleRadians = MathHelper.GetPositiveAngle(AngleRadians);
            }
        }
    }

    private void SetBob()
    {
        m_viewBob = CalculateBob(WorldStatic.World.Config.Hud.ViewBob);
        var weaponFireBob = WorldStatic.World.Config.Hud.WeaponFireBob.Value;
        // chainsaw is only ready to fire on tick 1 of its 4-tick A_WeaponReady -- this fixes the choppy bobbing
        if (Weapon != null && (weaponFireBob || Weapon.ReadyToFire || Weapon.FrameState.Frame.ActionFunction == EntityActionFunctions.A_WeaponReady))
        {
            const double WeaponSwayMultiplier = Math.PI / 32;
            double value = WeaponSwayMultiplier * WorldStatic.World.LevelTime;
            var weaponBob = CalculateBob(WorldStatic.World.Config.Hud.WeaponBob);
            WeaponBobOffset = (weaponBob * Math.Cos(value % MathHelper.TwoPi), weaponBob * Math.Sin(value % MathHelper.Pi));
        }

        double angle = MathHelper.TwoPi / 20 * WorldStatic.World.LevelTime % MathHelper.TwoPi;
        m_viewBob = m_viewBob / 2 * Math.Sin(angle);
    }

    private double CalculateBob(double bobAmount) =>
        Math.Min(16, ((Velocity.X * Velocity.X) + (Velocity.Y * Velocity.Y)) / 4) * bobAmount;

    public bool HasItemOrWeapon(EntityDefinition definition)
    {
        if (Inventory.HasItem(definition))
            return true;

        return Inventory.Weapons.OwnsWeapon(definition);
    }

    public bool GiveItem(EntityDefinition definition, EntityFlags? flags, bool pickupFlash = true, int amount = -1, bool allowWhenDead = false,
        int? weaponAmmoGive1 = null, int? weaponAmmoGive2 = null)
    {
        bool dead = IsDead();
        if (dead)
        {
            if (!allowWhenDead)
                return false;

            // Scripted GiveInventory on a dead player (e.g. delayed ACS cooldown/ready tokens
            // completing before respawn) must never heal/resurrect, grant armor/powerups,
            // or auto-switch weapons on a corpse, while still recording inventory/ammo/tokens
            // so CopyRespawnState preserves them on respawn (matching ZDoom GiveInventory).
            if (definition.IsType(Inventory.HealthClassName) ||
                definition.IsType(Inventory.ArmorClassName) ||
                definition.IsType("UpgradeStamina") ||
                Inventory.IsPowerup(definition))
                return false;
        }

        bool success = definition.Properties.Inventory.NoItem || definition.Properties.Inventory.MessageOnly;
        if (!success)
            success = GiveWeapon(definition, flags, autoSwitch: !dead, amount: amount, weaponAmmoGive1: weaponAmmoGive1, weaponAmmoGive2: weaponAmmoGive2);
        if (!success)
            success = GiveItemBase(definition, flags, autoSwitchWeapon: !dead, amount: amount, weaponAmmoGive1: weaponAmmoGive1, weaponAmmoGive2: weaponAmmoGive2);

        if (success && pickupFlash && !dead)
            BonusCount = definition.Properties.Inventory.PickupBonusCount;

        return success;
    }

    private bool GiveItemBase(EntityDefinition definition, EntityFlags? flags, bool autoSwitchWeapon = true, int amount = -1,
        int? weaponAmmoGive1 = null, int? weaponAmmoGive2 = null)
    {
        var invData = definition.Properties.Inventory;
        bool isHealth = definition.IsType(Inventory.HealthClassName);
        bool isArmor = definition.IsType(Inventory.ArmorClassName);
        bool isAmmo = IsAmmo(definition);
        if (amount == -1)
            amount = invData.Amount;

        if (isHealth)
        {
            return AddHealthOrArmor(definition, flags, ref Health, amount, false);
        }
        else if (definition.IsType("UpgradeStamina"))
        {
            int baseMax = Math.Max(Properties.Player.MaxHealth, Properties.Health);
            int currentMax = ScriptSpawnHealthOverride > 0 ? ScriptSpawnHealthOverride : baseMax;
            int currentStamina = Math.Max(0, currentMax - baseMax);
            int maxStamina = definition.Properties.Inventory.MaxAmount > 0 ? definition.Properties.Inventory.MaxAmount : 100;
            if (currentStamina >= maxStamina)
                return false;

            int gain = Math.Min(Math.Max(1, amount), maxStamina - currentStamina);
            int newMax = baseMax + currentStamina + gain;
            ScriptSpawnHealthOverride = newMax;
            if (Health < newMax)
                Health = newMax;
            return true;
        }
        else if (isArmor)
        {
            bool canIncrease = Armor < GetMaxAmount(definition, true);
            bool success = AddHealthOrArmor(definition, flags, ref Armor, definition.Properties.Armor.SaveAmount, true);
            if (success && (canIncrease || ArmorDefinition == null))
                ArmorDefinition = GetArmorDefinition(definition);
            return success;
        }

        if (IsWeapon(definition))
            return GiveWeaponAmmo(definition, flags, autoSwitchWeapon, weaponAmmoGive1, weaponAmmoGive2);

        if (definition.IsType(Inventory.BackPackBaseClassName))
        {
            var composer = WorldStatic.EntityManager.DefinitionComposer;
            bool firstBackpack = !Inventory.HasItemOfClass(Inventory.BackPackBaseClassName);
            Inventory.Add(definition, invData.Amount, flags);
            if (firstBackpack)
                ApplyBackpackAmmoCapacities(composer);
            Inventory.AddBackPackAmmo(composer, flags.HasValue && flags.Value.Dropped());
            return true;
        }

        if (isAmmo)
            return AddAmmo(definition, null, amount, flags, autoSwitchWeapon);

        return Inventory.Add(definition, amount, flags);
    }

    public bool GiveWeaponAmmo(EntityDefinition definition, EntityFlags? flags = null, bool autoSwitchWeapon = false,
        int? weaponAmmoGive1 = null, int? weaponAmmoGive2 = null)
    {
        if (!IsWeapon(definition))
            return false;

        var ammoDef = WorldStatic.EntityManager.DefinitionComposer.GetAmmoDefinition(definition.Properties.Weapons.AmmoType);
        if (ammoDef == null)
            return false;

        int ammoGive = weaponAmmoGive1 ?? definition.Properties.Weapons.AmmoGive;
        if (!weaponAmmoGive1.HasValue && flags.HasValue && (flags.Value.Dropped() || definition.Properties.Inventory.AmountModifier == AmountModifier.Dropped) && definition.Properties.Weapons.DroppedAmmoGive.HasValue)
        {
            ammoGive = definition.Properties.Weapons.DroppedAmmoGive.Value;
            flags = null;
        }

        if (!weaponAmmoGive1.HasValue && definition.Properties.Weapons.DeathmatchAmmoGive.HasValue && definition.Properties.Inventory.AmountModifier == AmountModifier.Deathmatch)
        {
            ammoGive = definition.Properties.Weapons.DeathmatchAmmoGive.Value;
            flags = null;
        }

        bool gavePrimary = ammoGive > 0 && AddAmmo(ammoDef, definition, ammoGive, flags, autoSwitchWeapon);
        bool gaveSecondary = false;
        int ammoGive2 = weaponAmmoGive2 ?? definition.Properties.Weapons.AmmoGive2;
        if (!string.IsNullOrEmpty(definition.Properties.Weapons.AmmoType2) &&
            ammoGive2 > 0 &&
            !definition.Properties.Weapons.AmmoType2.Equals(definition.Properties.Weapons.AmmoType, StringComparison.OrdinalIgnoreCase))
        {
            var ammoDef2 = WorldStatic.EntityManager.DefinitionComposer.GetAmmoDefinition(definition.Properties.Weapons.AmmoType2);
            if (ammoDef2 != null)
                gaveSecondary = AddAmmo(ammoDef2, definition, ammoGive2, flags, autoSwitchWeapon: false);
        }
        return gavePrimary || gaveSecondary;
    }

    private bool AddAmmo(EntityDefinition ammoDef, EntityDefinition? weaponDef, int amount, EntityFlags? flags, bool autoSwitchWeapon)
    {
        var baseAmmoDef = Inventory.GetBaseAmmoDef(ammoDef);
        int giveAmount = Inventory.GetAmmoGiveAmount(ammoDef, baseAmmoDef, weaponDef, amount, flags);

        if (giveAmount == 0)
            return true;

        int oldCount = Inventory.Amount(baseAmmoDef);
        bool success = Inventory.Add(baseAmmoDef, giveAmount, flags);
        if (success && autoSwitchWeapon && ShouldSwitch(weaponDef))
            CheckAutoSwitchAmmo(baseAmmoDef, oldCount);
        return success;
    }

    public double GetForwardMovementSpeed()
    {
        bool canRun = Properties.Player.RunHealth <= 0 || Health >= Properties.Player.RunHealth;
        if (canRun && TickCommand.IsFastSpeed(WorldStatic.World.Config.Game.AlwaysRun))
            return ForwardMovementSpeedRun * GetMoveSpeedFactor();

        return ForwardMovementSpeedWalk * GetMoveSpeedFactor();
    }

    public double GetSideMovementSpeed()
    {
        bool canRun = Properties.Player.RunHealth <= 0 || Health >= Properties.Player.RunHealth;
        if (canRun && TickCommand.IsFastSpeed(WorldStatic.World.Config.Game.AlwaysRun))
            return SideMovementSpeedRun * GetMoveSpeedFactor();

        return SideMovementSpeedWalk * GetMoveSpeedFactor();
    }

    private double GetMoveSpeedFactor()
    {
        double factor = WaterSubmersionLevel == SubmersionLevel.None ? 1.0 : 0.5;
        double classSpeed = Properties.MonsterMovementSpeed > 0 ? Properties.MonsterMovementSpeed : 1.0;
        return factor * classSpeed * ScriptSpeedMultiplier * Inventory.GetPowerSpeedMultiplier();
    }

    public bool MorphFromPowerup(EntityDefinition powerupDef, EntityDefinition? giverDef)
    {
        string playerClassName = !string.IsNullOrEmpty(powerupDef.Properties.MorphProjectile.PlayerClass)
            ? powerupDef.Properties.MorphProjectile.PlayerClass
            : giverDef?.Properties.MorphProjectile.PlayerClass ?? string.Empty;
        if (string.IsNullOrEmpty(playerClassName))
            return false;

        var morphDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(playerClassName);
        if (morphDef == null)
            return false;

        var morphStyle = powerupDef.Properties.MorphProjectile.MorphStyle != MorphStyle.None
            ? powerupDef.Properties.MorphProjectile.MorphStyle
            : (giverDef?.Properties.MorphProjectile.MorphStyle ?? MorphStyle.None);
        string morphFlash = !string.IsNullOrEmpty(powerupDef.Properties.MorphProjectile.MorphFlash)
            ? powerupDef.Properties.MorphProjectile.MorphFlash
            : giverDef?.Properties.MorphProjectile.MorphFlash ?? string.Empty;
        string unmorphFlash = !string.IsNullOrEmpty(powerupDef.Properties.MorphProjectile.UnmorphFlash)
            ? powerupDef.Properties.MorphProjectile.UnmorphFlash
            : giverDef?.Properties.MorphProjectile.UnmorphFlash ?? string.Empty;

        return Morph(morphDef, morphStyle, morphFlash, unmorphFlash);
    }

    public bool MorphFromScript(EntityDefinition morphClassDef, int durationTics, MorphStyle morphStyle = MorphStyle.None, string? morphFlash = null, string? unmorphFlash = null)
    {
        if (!Morph(morphClassDef, morphStyle, morphFlash, unmorphFlash))
            return false;

        Inventory.AddScriptMorphPowerup(morphClassDef, durationTics);
        return true;
    }

    public bool Morph(EntityDefinition morphClassDef, MorphStyle morphStyle = MorphStyle.None, string? morphFlash = null, string? unmorphFlash = null)
    {
        if (IsVooDooDoll || IsDead() || IsDisposed)
            return false;

        if (IsMorphed)
        {
            if (Definition.Id == morphClassDef.Id)
                return true;
            Unmorph(force: true);
        }

        UnmorphedDefinition = Definition;
        PreMorphHealth = Health;
        PreMorphWeaponName = (PendingWeapon ?? Weapon)?.Definition.Name;
        ActiveMorphStyle = morphStyle;
        ActiveUnmorphFlash = string.IsNullOrEmpty(unmorphFlash) ? null : unmorphFlash;

        Definition = morphClassDef;
        Properties = morphClassDef.Properties;
        Height = morphClassDef.Properties.Height > 0 ? morphClassDef.Properties.Height : 56.0;
        Radius = morphClassDef.Properties.Radius > 0 ? morphClassDef.Properties.Radius : 16.0;
        Scale = new Vec2D(morphClassDef.Properties.ScaleX ?? morphClassDef.Properties.Scale,
            morphClassDef.Properties.ScaleY ?? morphClassDef.Properties.Scale);

        double viewHeight = morphClassDef.Properties.Player.ViewHeight > 0 ? morphClassDef.Properties.Player.ViewHeight : 41.0;
        ScriptViewHeight = null;
        ViewHeight = viewHeight;
        m_viewZ = m_prevViewZ = viewHeight;
        DeltaViewHeight = 0;

        int morphHealth = morphClassDef.Properties.Health > 0 ? morphClassDef.Properties.Health : 100;
        if (morphStyle == MorphStyle.AddStamina)
            morphHealth += GetHealthStaminaBonus();
        Health = morphHealth;

        if (morphClassDef.SpawnState.HasValue)
            FrameState.SetFrameIndex(this, morphClassDef.SpawnState.Value);

        SpawnMorphFlash(morphFlash);

        string morphWeapon = morphClassDef.Properties.Player.MorphWeapon;
        if (!string.IsNullOrEmpty(morphWeapon))
        {
            var morphWeaponDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(morphWeapon);
            if (morphWeaponDef != null)
            {
                MorphWeaponName = morphWeaponDef.Name;
                var weapon = Inventory.Weapons.GetWeapon(morphWeaponDef.Name)
                    ?? Inventory.Weapons.Add(morphWeaponDef, this);
                if (weapon != null)
                {
                    Weapon = null;
                    AnimationWeapon = null;
                    SetWeaponBottom();
                    PendingWeapon = weapon;
                    BringupWeapon();
                }
            }
        }

        m_hasNewWeapon = false;
        return true;
    }

    public bool Unmorph(bool force = false)
    {
        if (!IsMorphed || UnmorphedDefinition == null)
            return false;

        if (IsDead() && !force)
            return false;

        var origDef = UnmorphedDefinition;
        int savedHealth = PreMorphHealth;
        string? prevWeaponName = PreMorphWeaponName;
        string? morphWeaponName = MorphWeaponName;
        var morphStyle = ActiveMorphStyle;
        string? unmorphFlash = ActiveUnmorphFlash;

        UnmorphedDefinition = null;
        PreMorphHealth = 0;
        PreMorphWeaponName = null;
        MorphWeaponName = null;
        ActiveMorphStyle = MorphStyle.None;
        ActiveUnmorphFlash = null;

        Inventory.RemoveActiveMorphPowerups();

        Definition = origDef;
        Properties = origDef.Properties;
        Height = origDef.Properties.Height > 0 ? origDef.Properties.Height : 56.0;
        Radius = origDef.Properties.Radius > 0 ? origDef.Properties.Radius : 16.0;
        Scale = new Vec2D(origDef.Properties.ScaleX ?? origDef.Properties.Scale,
            origDef.Properties.ScaleY ?? origDef.Properties.Scale);

        double viewHeight = origDef.Properties.Player.ViewHeight > 0 ? origDef.Properties.Player.ViewHeight : 41.0;
        ScriptViewHeight = null;
        ViewHeight = viewHeight;
        m_viewZ = m_prevViewZ = viewHeight;
        DeltaViewHeight = 0;

        if (!IsDead())
        {
            int maxHealth = GetEffectiveMaxHealth();
            Health = morphStyle == MorphStyle.FullHealth
                ? Math.Max(savedHealth, maxHealth)
                : (savedHealth > 0 ? savedHealth : Math.Clamp(Health, 1, maxHealth));

            if (origDef.SpawnState.HasValue)
                FrameState.SetFrameIndex(this, origDef.SpawnState.Value);
        }

        Weapon? restoredWeapon = !string.IsNullOrEmpty(prevWeaponName)
            ? Inventory.Weapons.GetWeapon(prevWeaponName)
            : null;

        if (!string.IsNullOrEmpty(morphWeaponName))
        {
            if (Weapon != null && Weapon.Definition.Name.Equals(morphWeaponName, StringComparison.OrdinalIgnoreCase))
                Weapon = null;
            if (AnimationWeapon != null && AnimationWeapon.Definition.Name.Equals(morphWeaponName, StringComparison.OrdinalIgnoreCase))
                AnimationWeapon = null;
            if (PendingWeapon != null && PendingWeapon.Definition.Name.Equals(morphWeaponName, StringComparison.OrdinalIgnoreCase))
                PendingWeapon = null;
            Inventory.Weapons.Remove(morphWeaponName);
        }

        if (!IsDead())
        {
            if (restoredWeapon != null && Inventory.Weapons.OwnsWeapon(restoredWeapon.Definition))
            {
                SetWeaponBottom();
                PendingWeapon = restoredWeapon;
                BringupWeapon();
            }
            else if (Weapon == null)
            {
                ForceSwitchWeapon();
                if (PendingWeapon != null)
                    BringupWeapon();
            }

            SpawnMorphFlash(unmorphFlash);
        }

        m_hasNewWeapon = false;
        return true;
    }

    private void SpawnMorphFlash(string? flashActorName)
    {
        if (IsVooDooDoll)
            return;
        if (flashActorName != null && flashActorName.Equals("None", StringComparison.OrdinalIgnoreCase))
            return;

        string name = string.IsNullOrEmpty(flashActorName) ? "TeleportFog" : flashActorName;
        var flashDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(name);
        if (flashDef != null)
            WorldStatic.EntityManager.Create(flashDef, Position, 0.0, AngleRadians, 0, default);
    }

    private bool IsWeaponLockedByMorph(EntityDefinition weaponDef) =>
        IsMorphed && !string.IsNullOrEmpty(MorphWeaponName) &&
        !weaponDef.Name.Equals(MorphWeaponName, StringComparison.OrdinalIgnoreCase);

    public double GetTurnAngle()
    {
        if (TurnTics < SlowTurnTicks)
            return SlowTurnSpeed;
        if (TickCommand.IsFastSpeed(WorldStatic.World.Config.Game.AlwaysRun))
            return FastTurnSpeed;

        return NormalTurnSpeed;
    }

    public void GiveAllWeapons(EntityDefinitionComposer definitionComposer)
    {
        foreach (string name in Inventory.Weapons.GetWeaponDefinitionNames())
        {
            var weapon = definitionComposer.GetByName(name);
            if (weapon != null)
                GiveWeapon(weapon, autoSwitch: false);
        }

        Inventory.GiveAllAmmo(definitionComposer);
    }

    private EntityDefinition? GetArmorDefinition(EntityDefinition definition)
    {
        bool isArmorBonus = definition.IsType(Inventory.BasicArmorBonusClassName);

        // Armor bonus keeps current property
        if (ArmorDefinition != null && isArmorBonus)
            return ArmorDefinition;

        // Find matching armor definition when picking up armor bonus with no armor
        if (ArmorDefinition == null && isArmorBonus)
        {
            IList<EntityDefinition> definitions = WorldStatic.EntityManager.DefinitionComposer.GetEntityDefinitions();
            EntityDefinition? armorDef = definitions.FirstOrDefault(x => x.Properties.Armor.SavePercent == definition.Properties.Armor.SavePercent &&
                x.IsType(Inventory.BasicArmorPickupClassName));

            if (armorDef != null)
                return armorDef;
        }

        return definition;
    }

    private bool AddHealthOrArmor(EntityDefinition definition, EntityFlags? flags, ref int value, int amount, bool isArmor)
    {
        int max = GetMaxAmount(definition, isArmor);
        bool alwaysPickup = flags.HasValue
            ? flags.Value.InventoryAlwaysPickup()
            : definition.Flags.InventoryAlwaysPickup();

        // A health or armor grant (world pickup or script GiveInventory/UseInventory) must never reduce
        // existing overheal or over-armor when the player is already at or above the item's cap.
        if (value >= max)
            return alwaysPickup;

        value = MathHelper.Clamp(value + amount, 0, max);
        return true;
    }

    public int GetEffectiveMaxHealth()
    {
        int baseMax = Math.Max(Properties.Player.MaxHealth, Properties.Health);
        if (baseMax <= 0)
            baseMax = 100;
        return ScriptSpawnHealthOverride > 0 ? ScriptSpawnHealthOverride : baseMax;
    }

    public int GetHealthStaminaBonus()
    {
        int baseMax = Math.Max(Properties.Player.MaxHealth, Properties.Health);
        if (baseMax <= 0)
            baseMax = 100;
        return ScriptSpawnHealthOverride > baseMax ? ScriptSpawnHealthOverride - baseMax : 0;
    }

    private int GetMaxAmount(EntityDefinition def, bool isArmor)
    {
        // I wish decorate made sense...
        if (isArmor)
        {
            if (def.Properties.Armor.MaxSaveAmount > 0)
                return def.Properties.Armor.MaxSaveAmount;
            else
                return def.Properties.Armor.SaveAmount;
        }

        if (def.Properties.Inventory.MaxAmount > 0)
            return def.Properties.Inventory.MaxAmount + GetHealthStaminaBonus();

        return GetEffectiveMaxHealth();
    }

    private void CheckAutoSwitchAmmo(EntityDefinition ammoDef, int oldCount)
    {
        if (IsMorphed && !string.IsNullOrEmpty(MorphWeaponName))
            return;
        if (Weapon != null && !Weapon.Definition.Flags.WeaponWimpyWeapon())
            return;

        string name = Inventory.GetBaseInventoryName(ammoDef);
        var weapons = Inventory.Weapons.GetWeaponsInSelectionOrder();
        Weapon? ammoWeapon = null;
        foreach (var weapon in weapons)
        {
            if (weapon.AmmoDefinition != null && weapon.AmmoDefinition.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                ammoWeapon = weapon;
                break;
            }
        }

        if (ammoWeapon != null)
        {
            if (CheckAmmo(ammoWeapon, oldCount))
                return;

            if (Weapon == null ||
                ammoWeapon.Definition.Properties.Weapons.SelectionOrder < Weapon.Definition.Properties.Weapons.SelectionOrder)
            {
                // Only switch to rocket launcher on fist.
                if (Weapon != null && !Weapon.Definition.Flags.WeaponWimpyWeapon() && ammoWeapon.Definition.Flags.WeaponNoAutoSwitch())
                    return;

                if (!Inventory.Weapons.CanSelectWeapon(ammoWeapon))
                    return;

                ChangeWeapon(ammoWeapon, allowInstantInterrupt: false);
            }
        }
    }

    private void CheckAutoSwitchWeapon(EntityDefinition definition, bool ownedWeapon)
    {
        if (ownedWeapon || (IsMorphed && !string.IsNullOrEmpty(MorphWeaponName)))
            return;

        if (Weapon != null && definition.Flags.WeaponNoAutoSwitch())
            return;

        var newWeapon = Inventory.Weapons.GetWeapon(definition.Name);
        if (newWeapon == null)
            return;

        if (!Inventory.Weapons.CanSelectWeapon(newWeapon))
            return;

        if (!ShouldSwitch(definition))
            return;

        ChangeWeapon(newWeapon, allowInstantInterrupt: false);
    }

    private bool ShouldSwitch(EntityDefinition? definition)
    {
        return World.Config.Weapons.SwitchPreference.Value switch
        {
            WeaponSwitch.Never => false,
            WeaponSwitch.AlwaysExceptAttack => !TickCommand.Has(TickCommands.Attack),
            WeaponSwitch.Preference => definition != null && ShouldSwitchPreference(definition),
            WeaponSwitch.PreferenceExceptAttack => !TickCommand.Has(TickCommands.Attack) && definition != null && ShouldSwitchPreference(definition),
            _ => true,
        };
    }

    private bool ShouldSwitchPreference(EntityDefinition definition)
    {
        var currentWeapon = PendingWeapon ?? Weapon;
        if (currentWeapon == null)
            return true;

        var currentPriority = World.Config.Weapons.GetWeaponPriority(currentWeapon.Definition);
        var pickupPriority = World.Config.Weapons.GetWeaponPriority(definition);
        return pickupPriority > currentPriority;
    }

    /// <summary>
    /// Selects the best owned weapon in SelectionOrder, prioritizing safe ranged weapons with ammo
    /// ahead of melee/no-autofire/wimpy weapons so a low SelectionOrder melee weapon never overrides
    /// usable ranged weapons while preserving vanilla Doom fallback order (Chainsaw before RL/BFG/Fist).
    /// </summary>
    private Weapon? SelectBestAutoSwitchWeapon(bool excludeCurrentWeapon, bool allowNoAutoSwitchFallback, bool allowEmptyFallback)
    {
        var weapons = Inventory.Weapons.GetWeaponsInSelectionOrder();
        Weapon? safeRanged = null;
        Weapon? wimpyRanged = null;
        Weapon? otherAuto = null;
        Weapon? wimpyAuto = null;
        Weapon? noAutoSwitch = null;
        Weapon? emptyFallback = null;

        for (int i = 0; i < weapons.Count; i++)
        {
            var weapon = weapons[i];
            if (excludeCurrentWeapon && ReferenceEquals(weapon, Weapon))
                continue;
            if (!Inventory.Weapons.CanSelectWeapon(weapon))
                continue;

            if (!CheckAmmo(weapon))
            {
                if (allowEmptyFallback && emptyFallback == null)
                    emptyFallback = weapon;
                continue;
            }

            var flags = weapon.Definition.Flags;
            if (flags.WeaponNoAutoSwitch() || Inventory.Weapons.GetWeaponSlot(weapon.Definition).Slot < 0)
            {
                if (allowNoAutoSwitchFallback && noAutoSwitch == null)
                    noAutoSwitch = weapon;
                continue;
            }

            if (!flags.WeaponMeleeWeapon() && !flags.WeaponNoAutofire())
            {
                if (!flags.WeaponWimpyWeapon())
                {
                    safeRanged = weapon;
                    break;
                }

                wimpyRanged ??= weapon;
                continue;
            }

            if (!flags.WeaponWimpyWeapon())
                otherAuto ??= weapon;
            else
                wimpyAuto ??= weapon;
        }

        return safeRanged ?? wimpyRanged ?? otherAuto ?? wimpyAuto ?? noAutoSwitch ?? emptyFallback;
    }

    /// <summary>
    /// Switches to the best available weapon based on Definition.Properties.Weapons.SelectionOrder / has enough ammo to fire.
    /// </summary>
    public void TrySwitchWeapon()
    {
        if (IsMorphed && !string.IsNullOrEmpty(MorphWeaponName))
            return;
        var selectWeapon = SelectBestAutoSwitchWeapon(excludeCurrentWeapon: true, allowNoAutoSwitchFallback: false, allowEmptyFallback: false);
        if (selectWeapon != null)
            ChangeWeapon(selectWeapon);
    }

    public bool ForceSwitchWeapon()
    {
        Weapon? selectWeapon = null;
        if (m_previousWeapon != null &&
            !ReferenceEquals(m_previousWeapon, Weapon) &&
            Inventory.Weapons.OwnsWeapon(m_previousWeapon.Definition) &&
            CheckAmmo(m_previousWeapon) &&
            Inventory.Weapons.CanSelectWeapon(m_previousWeapon))
        {
            selectWeapon = m_previousWeapon;
        }

        selectWeapon ??= SelectBestAutoSwitchWeapon(excludeCurrentWeapon: false, allowNoAutoSwitchFallback: true, allowEmptyFallback: true);

        if (selectWeapon == null)
        {
            ForceLowerWeapon(setTop: false);
            return false;
        }

        ChangeWeapon(selectWeapon);
        return true;
    }

    public bool GiveWeapon(EntityDefinition definition, EntityFlags? flags = null, bool giveDefaultAmmo = true, bool autoSwitch = true, int amount = -1,
        int? weaponAmmoGive1 = null, int? weaponAmmoGive2 = null)
    {
        if (!IsWeapon(definition))
            return false;

        int giveAmount = amount > 0 ? amount : Math.Max(1, definition.Properties.Inventory.Amount);
        int maxAmount = Math.Max(1, definition.Properties.Inventory.MaxAmount);

        if (!Inventory.Weapons.OwnsWeapon(definition))
        {
            Weapon? addedWeapon = Inventory.Weapons.Add(definition, this);
            if (giveDefaultAmmo)
                GiveItemBase(definition, flags, autoSwitch, weaponAmmoGive1: weaponAmmoGive1, weaponAmmoGive2: weaponAmmoGive2);

            if (addedWeapon != null)
            {
                addedWeapon.Amount = Math.Min(giveAmount, maxAmount);
                if (autoSwitch)
                    CheckAutoSwitchWeapon(definition, false);
                m_hasNewWeapon = true;
                return true;
            }
        }
        else if (maxAmount > 1)
        {
            Weapon? existing = Inventory.Weapons.GetWeapon(definition.Name);
            if (existing != null && existing.Amount < maxAmount)
            {
                existing.Amount = Math.Min(existing.Amount + giveAmount, maxAmount);
                if (giveDefaultAmmo)
                    GiveItemBase(definition, flags, autoSwitchWeapon: false, weaponAmmoGive1: weaponAmmoGive1, weaponAmmoGive2: weaponAmmoGive2);
                return true;
            }
        }

        return false;
    }

    public bool ChangeWeapon(Weapon weapon, bool allowInstantInterrupt = true)
    {
        if (IsWeaponLockedByMorph(weapon.Definition))
            return false;
        if (!Inventory.Weapons.OwnsWeapon(weapon.Definition) || Weapon == weapon || AnimationWeapon == weapon || !Inventory.Weapons.CanSelectWeapon(weapon))
            return false;

        bool hadWeapon = Weapon != null;
        var slot = Inventory.Weapons.GetWeaponSlot(weapon.Definition);
        WeaponSlot = slot.Slot;
        WeaponSubSlot = slot.SubSlot;

        if (!hadWeapon && PendingWeapon == null)
        {
            Weapon = weapon;
            AnimationWeapon = weapon;
            WeaponOffset.Y = Constants.WeaponBottom;
        }

        PendingWeapon = weapon;
        bool instantSwitch = (ScriptCheatsMask & 1024) != 0; // CF_INSTANTWEAPSWITCH
        bool currentReady = Weapon == null || Weapon.ReadyState ||
            EntityActionFunctions.IsWeaponRaiseOrLower(Weapon.FrameState.Frame.ActionFunction) ||
            Weapon.FrameState.IsState(Weapon.Definition, Constants.FrameStates.Select) ||
            Weapon.FrameState.IsState(Weapon.Definition, Constants.FrameStates.Deselect);
        bool currentStopped = Weapon != null && Weapon.FrameState.Frame.BranchType == ActorStateBranch.Stop;
        // Never abort an uninterruptible weapon animation (e.g. ArgentBlade / KickWeapon slash
        // before A_TakeInventory("Kicking", 1)) on player input or pickup auto-switch; only scripted
        // SetWeapon/A_SelectWeapon or already-ready/raising/lowering weapons may switch immediately under CF_INSTANTWEAPSWITCH.
        if (currentStopped || (instantSwitch && (allowInstantInterrupt || currentReady)))
        {
            BringupWeapon();
            if (instantSwitch && AnimationWeapon != null &&
                !AnimationWeapon.Definition.States.Labels.ContainsKey(Constants.FrameStates.Select))
            {
                SetWeaponTop();
                AnimationWeapon.SetReadyState();
            }
            return true;
        }

        LowerWeapon(hadWeapon);
        if (!hadWeapon)
            ForceLowerWeapon(setTop: false);

        return true;
    }

    public bool FireWeapon()
    {
        if (IsDead() || PendingWeapon != null || Weapon == null || !Weapon.ReadyToFire)
            return false;

        if (!CheckAmmo())
        {
            TrySwitchWeapon();
            return false;
        }

        SetWeaponTop(resetWeaponBob: !WorldStatic.World.Config.Hud.WeaponFireBob);
        Weapon.RequestFire();
        SetFireState();

        if (!Weapon.Definition.Flags.WeaponNoAlert())
            WorldStatic.World.NoiseAlert(this, this);

        return true;
    }

    public bool FireAltWeapon()
    {
        if (IsDead() || PendingWeapon != null || Weapon == null || !Weapon.ReadyToAltFire || !Weapon.HasAltFire)
            return false;

        if (!CheckAltAmmo())
        {
            if (CheckAmmo())
                return false;
            TrySwitchWeapon();
            return false;
        }

        SetWeaponTop(resetWeaponBob: !WorldStatic.World.Config.Hud.WeaponFireBob);
        Weapon.RequestAltFire();
        SetFireState();

        if (!Weapon.Definition.Flags.WeaponNoAlert())
            WorldStatic.World.NoiseAlert(this, this);

        return true;
    }

    public void SetFireState()
    {
        if (Weapon == null || IsDead())
            return;

        if ((IsFrozen() || (ScriptCheatsMask & (64 | 2048)) != 0) && IsInSpawnSequence())
            return;

        if (Weapon.Definition.Flags.WeaponMeleeWeapon())
        {
            if (Definition.MissileState.HasValue)
                FrameState.SetFrameIndex(this, Definition.MissileState.Value);
            return;
        }

        if (Definition.MeleeState.HasValue)
            FrameState.SetFrameIndex(this, Definition.MeleeState.Value);
    }

    /// <summary>
    /// Checks if the player's current weapon has enough ammo to fire at least once.
    /// </summary>
    public bool CheckAmmo() => CheckAmmo(altFire: false);

    public bool CheckAltAmmo() => CheckAmmo(altFire: true);

    public bool CheckAmmo(bool altFire)
    {
        if (Weapon == null)
            return false;

        return Inventory.CheckAmmo(Weapon, altFire);
    }

    /// <summary>
    /// Checks if the weapon has enough ammo to fire at least once.
    /// </summary>
    public bool CheckAmmo(Weapon weapon, int ammoCount = -1)
    {
        return Inventory.CheckAmmo(weapon, ammoCount);
    }

    public bool CanFireWeapon()
    {
        return !IsDead() && Weapon != null && TickCommand.Has(TickCommands.Attack) && CheckAmmo();
    }

    public bool CanAltFireWeapon()
    {
        return !IsDead() && Weapon != null && Weapon.HasAltFire && TickCommand.Has(TickCommands.AltAttack) && CheckAltAmmo();
    }

    public void LowerWeapon(bool setTop = true)
    {
        if (Weapon == null)
            return;

        if (Weapon.ReadyState)
            ForceLowerWeapon(setTop);
    }

    public void ForceLowerWeapon(bool setTop)
    {
        if (Weapon != null)
        {
            Weapon.IsAltFire = false;
            if (setTop)
                SetWeaponTop();
            SetWeaponFrameState(Weapon, Constants.FrameStates.Deselect);
        }
    }

    public void ForceWeaponTop()
    {
        if (Weapon != null)
            SetWeaponTop();
    }

    public double DefaultWeaponOffsetX =>
        Weapon?.Definition is { } def &&
        ((def.ScriptClass != null && !def.ScriptClass.IsNative) || def.IgnoreVanillaSpriteLookup)
            ? 0.0
            : 1.0;

    private void SetWeaponTop(bool resetWeaponBob = true)
    {
        WeaponOffset.X = PrevWeaponOffset.X = DefaultWeaponOffsetX;
        WeaponOffset.Y = PrevWeaponOffset.Y = Constants.WeaponTop;
        if (resetWeaponBob)
            WeaponBobOffset = PrevWeaponBobOffset = Vec2D.Zero;
    }

    private void SetWeaponBottom()
    {
        WeaponOffset.X = PrevWeaponOffset.X = DefaultWeaponOffsetX;
        WeaponOffset.Y = PrevWeaponOffset.Y = Constants.WeaponBottom;
        WeaponBobOffset = PrevWeaponBobOffset = Vec2D.Zero;
    }

    public void BringupWeapon()
    {
        WeaponFlipX = false;
        ScriptCrosshair = 0;
        Weapon?.ClearOverlays();
        AnimationWeapon?.ClearOverlays();

        // The Weapon reference exists on clear inventory while lowering the weapon. Need to clear the reference if no longer owned.
        if (PendingWeapon == null && Weapon != null && !Inventory.Weapons.OwnsWeapon(Weapon.Definition))
        {
            Weapon = null;
            AnimationWeapon = null;
            return;
        }

        PendingWeapon ??= Weapon;

        if (PendingWeapon == null)
            return;

        if (Weapon != null && !ReferenceEquals(Weapon, PendingWeapon) &&
            Inventory.Weapons.OwnsWeapon(Weapon.Definition) &&
            Inventory.Weapons.GetWeaponSlot(Weapon.Definition).Slot >= 0)
        {
            m_previousWeapon = Weapon;
        }

        if (PendingWeapon.Definition.Properties.Weapons.UpSound.Length > 0)
            WorldStatic.SoundManager.CreateSoundOn(this, PendingWeapon.Definition.Properties.Weapons.UpSound, new SoundParams(this, channel: SoundChannel.Weapon));

        AnimationWeapon = PendingWeapon;
        Weapon = PendingWeapon;
        Weapon.IsAltFire = false;

        var slot = Inventory.Weapons.GetWeaponSlot(Weapon.Definition);
        WeaponSlot = slot.Slot;
        WeaponSubSlot = slot.SubSlot;

        PendingWeapon = null;
        WeaponOffset.Y = Constants.WeaponBottom;
        SetWeaponFrameState(AnimationWeapon, Constants.FrameStates.Select);
    }

    private void SetWeaponFrameState(Weapon weapon, string label)
    {
        weapon.FrameState.SetState(this, weapon.Definition, label);
    }

    public void SetWeaponUp()
    {
        Weapon = AnimationWeapon;
    }

    public bool HasInfiniteAmmo()
    {
        if ((ScriptCheatsMask & (1048576 | 0x200000)) != 0 || Inventory.IsPowerupActive(PowerupType.InfiniteAmmo))
            return true;
        return World.ZScriptRuntime != null &&
            World.ZScriptRuntime.TryGetCVar("sv_infiniteammo", out var cv) &&
            cv.IntValue != 0;
    }

    public void DecreaseAmmoCompatibility(int amount = 0)
    {
        if (Weapon == null || HasInfiniteAmmo())
            return;

        // Doom hard coded the decrease amounts for each weapon fire. Have to check if ammo use was changed via dehacked.
        // Handles example case where weapon is rocket launcher but fire calls A_FireBFG.
        if (amount <= 0 || Weapon.Definition.Properties.Weapons.AmmoUseSet)
            amount = Weapon.Definition.Properties.Weapons.AmmoUse;

        Inventory.Remove(Weapon.Definition.Properties.Weapons.AmmoType, amount);
    }

    public void DecreaseAmmo(int amount)
    {
        if (Weapon == null || HasInfiniteAmmo())
            return;

        Inventory.Remove(Weapon.Definition.Properties.Weapons.AmmoType, amount);
    }

    public void DecreaseAltAmmo(int amount)
    {
        if (Weapon == null || amount <= 0 || HasInfiniteAmmo())
            return;

        var props = Weapon.Definition.Properties.Weapons;
        string ammoType = !string.IsNullOrEmpty(props.AmmoType2) ? props.AmmoType2 : props.AmmoType;
        if (!string.IsNullOrEmpty(ammoType))
            Inventory.Remove(ammoType, amount);
    }

    public void AddAmmo(int amount)
    {
        if (Weapon == null)
            return;
        var weapon = Weapon.Definition.Properties.Weapons;
        if (weapon.AmmoTypeDef != null)
            Inventory.Add(weapon.AmmoTypeDef, amount);
    }

    public override bool Damage(Entity? source, int damage, bool setPainState, DamageType damageType, DamageEntityOptions options = DamageEntityOptions.Default, string? customDamageType = null)
    {
        bool forced = (options & DamageEntityOptions.Forced) != 0;
        bool foilInvul = forced || (source != null && (source.ZDoomFlags & ZDoomEntityFlags.FoilInvul) != 0);
        bool godMode2 = (ScriptCheatsMask & 131072) != 0;
        if ((!forced && godMode2) || (!foilInvul && (Inventory.IsPowerupActive(PowerupType.Invulnerable) || (ScriptCheatsMask & 2) != 0) && damage < KillDamage))
            return false;

        if (Sector.SectorSpecialType == ZDoomSectorSpecialType.DamageEnd && damage >= Health)
            damage = Health - 1;

        if (damage < KillDamage)
        {
            if (!forced)
                damage = WorldStatic.World.SkillDefinition.GetDamage(damage);
            if (damageType != DamageType.Drowning && (options & DamageEntityOptions.NoArmor) == 0 && !forced)
                damage = ApplyArmorDamage(damage);
        }

        bool foilBuddha = forced || (source != null && (source.ZDoomFlags & ZDoomEntityFlags.FoilBuddha) != 0);
        bool buddha = !foilBuddha && ((ScriptCheatsMask & 262144) != 0 || (((ScriptCheatsMask & 32768) != 0 || Inventory.IsPowerupActive(PowerupType.Buddha)) && damage < KillDamage));
        if (buddha && damage >= Health && Health > 0)
        {
            damage = Math.Max(0, Health - 1);
            if (damage == 0)
            {
                // Player is already at 1 HP under PROP_BUDDHA: keep alive at 1 HP so Extra Life triggers cleanly.
                SetAttacker(source?.Owner() ?? source);
                PlayPainSound(1);
                return false;
            }
        }

        bool damageApplied = base.Damage(source, damage, setPainState, damageType, options, customDamageType);
        if (damageApplied && !IsDisposed)
        {
            SetAttacker(source?.Owner() ?? source);
            PlayPainSound(damage);
            DamageCount += damage;
            DamageCount = Math.Min(DamageCount, Definition.Properties.Health);
            DamageCount = (int)((float)DamageCount / Definition.Properties.Health * 100);
        }

        return damageApplied;
    }

    private void PlayPainSound(int damageAmount)
    {
        ushort effectIntensity = (ushort)Math.Min(ushort.MaxValue * damageAmount / 10, ushort.MaxValue);
        SoundContext context = new(SoundEventType.DamageReceived, effectIntensity, 0, Math.Clamp((uint)damageAmount * 10, 200, 1000));

        if (!string.IsNullOrEmpty(Definition.Properties.PainSound) && !Definition.Properties.PainSound.StartsWith('*'))
        {
            WorldStatic.SoundManager.CreateSoundOn(this, Definition.Properties.PainSound, new SoundParams(this, context: context));
            return;
        }

        if (Health < 26)
            WorldStatic.SoundManager.CreateSoundOn(this, "*pain25", new SoundParams(this, context: context));
        else if (Health < 51)
            WorldStatic.SoundManager.CreateSoundOn(this, "*pain50", new SoundParams(this, context: context));
        else if (Health < 76)
            WorldStatic.SoundManager.CreateSoundOn(this, "*pain75", new SoundParams(this, context: context));
        else
            WorldStatic.SoundManager.CreateSoundOn(this, "*pain100", new SoundParams(this, context: context));
    }

    public void PlayGruntSound()
    {
        WorldStatic.SoundManager.CreateSoundOn(this, "*grunt", new SoundParams(this));
    }

    public void PlayUseFailSound()
    {
        WorldStatic.SoundManager.CreateSoundOn(this, "*usefail", new SoundParams(this));
    }

    public void PlayLandSound()
    {
        WorldStatic.SoundManager.CreateSoundOn(this, "*land", new SoundParams(this));
    }

    protected override void SetDeath(Entity? source, DamageType damageType, bool gibbed)
    {
        PlayerStats.DeathCount++;
        base.SetDeath(source, damageType, gibbed);
        m_deathTics = MathHelper.Clamp((int)(Definition.Properties.Player.ViewHeight - DeathHeight), 0, (int)Definition.Properties.Player.ViewHeight);

        if (source != null)
            m_killer = new WeakEntity(source.Owner() ?? source);
        if (m_killer.Get() == this)
            m_killer = new WeakEntity(null);

        ForceLowerWeapon(true);
    }

    private int ApplyArmorDamage(int damage)
    {
        if (ArmorProperties == null || Armor == 0 || damage <= 0)
            return damage;
        if (ArmorProperties.Armor.SavePercent == 0)
            return damage;

        int armorDamage = (int)(damage * (ArmorProperties.Armor.SavePercent / 100.0));
        if (Armor < armorDamage)
            armorDamage = Armor;

        Armor -= armorDamage;
        damage = MathHelper.Clamp(damage - armorDamage, 0, damage);

        if (Armor <= 0)
            ArmorDefinition = null;

        return damage;
    }

    public void Jump()
    {
        if (AbleToJump())
        {
            m_jumpStartZ = Position.Z;
            m_isJumping = true;

            if (WaterSubmersionLevel == SubmersionLevel.None)
            {
                double jumpZ = ScriptJumpZ ?? Properties.Player.JumpZ;
                if (Inventory.IsPowerupActive(PowerupType.HighJump))
                    jumpZ *= 1.5;
                Velocity.Z = jumpZ;
                return;
            }    

            Velocity.Z = WaterJumpSpeed;
        }
    }

    private void SetViewHeight()
    {
        double baseViewHeight = ScriptViewHeight ?? Definition.Properties.Player.ViewHeight;
        double playerViewHeight = IsDead() && m_deathTics == 0 ? DeathHeight : baseViewHeight;
        double halfPlayerViewHeight = playerViewHeight / 2;

        if (ViewHeight > playerViewHeight)
        {
            DeltaViewHeight = 0;
            ViewHeight = playerViewHeight;
        }

        if (m_deathTics == 0)
        {
            if (ViewHeight < halfPlayerViewHeight)
            {
                ViewHeight = halfPlayerViewHeight;
                if (DeltaViewHeight < 0)
                    DeltaViewHeight = 0;
            }

            if (ViewHeight < playerViewHeight)
                DeltaViewHeight += 0.25;
        }

        m_viewZ = MathHelper.Clamp(ViewHeight + m_viewBob, ViewHeightMin, LowestCeilingZ - HighestFloorZ - ViewHeightMin);
    }

    private bool AbleToJump() => 
         WaterSubmersionLevel > SubmersionLevel.LessThanHalf ||
        (OnGround && Velocity.Z == 0 && m_jumpTics == 0 && !WorldStatic.World.MapInfo.HasOption(MapOptions.NoJump) && !IsClippedWithEntity());

    public override bool Equals(object? obj)
    {
        if (obj is not Player player)
            return false;

        return player.PlayerNumber == PlayerNumber &&
            player.PitchRadians == PitchRadians &&
            player.DamageCount == DamageCount &&
            player.BonusCount == BonusCount &&
            player.ExtraLight == ExtraLight &&
            player.PlayerStats == PlayerStats &&
            player.m_isJumping == m_isJumping &&
            player.m_jumpTics == m_jumpTics &&
            player.m_deathTics == m_deathTics &&
            player.ViewHeight == ViewHeight &&
            player.m_viewZ == m_viewZ &&
            player.DeltaViewHeight == DeltaViewHeight &&
            player.m_viewBob == m_viewBob &&
            player.m_killer.Get()?.Id == m_killer.Get()?.Id && player.Inventory.Equals(Inventory);
    }

    public override int GetHashCode()
    {
        return base.GetHashCode();
    }
}
