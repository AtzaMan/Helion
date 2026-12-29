using Helion.Audio;
using Helion.Geometry.Vectors;
using Helion.Graphics.Palettes;
using Helion.Maps.Specials;
using Helion.Maps.Specials.ZDoom;
using Helion.Maps.Shared;
using Helion.Models;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Zdoom;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.SoundInfo;
using Helion.Util;
using Helion.Util.Container;
using Helion.Util.Extensions;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Physics;
using Helion.World.Sound;
using Helion.ZScript.Runtime;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using static Helion.Util.Assertion.Assert;

namespace Helion.World.Entities;

public struct IntersectSectorNode(Sector sector, LinkableNode<Entity> node)
{
    public Sector Sector = sector;
    public LinkableNode<Entity> Node = node;
}

/// <summary>
/// An actor in a world.
/// </summary>
public partial class Entity : IDisposable, ITickable, ISoundSource, IFloorCeilingAnchor
{
    public const double WaterSinkSpeed = 0.5;
    public const double WaterSinkFactor = 0.125;
    private const double Speed = 47000 / 65536.0;
    protected const int ForceGibDamage = ushort.MaxValue;
    protected internal const int KillDamage = ushort.MaxValue - 1;
    private const int DefaultClosetChaseSpeed = 40;
    public const double FloatSpeed = 4.0;

    public int Index;
    public IWorld World;
    public Entity? Next;
    public Entity? Previous;
    internal Entity? ActiveTickNext;
    internal Entity? ActiveTickPrevious;
    public bool IsTickActive;
    internal byte StaticSleepTicks;
    internal Entity? TickWheelNext;
    internal Entity? TickWheelPrevious;
    internal int TickWheelSlot = -1;
    internal int ScheduledWakeTick;
    public bool IsInTickWheel => TickWheelSlot >= 0;
    internal int IdleLookIndex = -1;
    internal byte IdleLookTier; // 0 = none, 1 = near, 2 = far
    public bool IsInIdleLookSleep => IdleLookTier != 0;
    public bool ScriptTickQuiescent;
    public bool ScriptTickSkipsSuperTick;
    public bool HasTickQuiescentInventory;
    internal bool ScriptTickReadsCurState;
    internal bool InvTickReadsCurState;
    internal bool ScriptTickReadsPosition;
    internal bool InvTickReadsPosition;
    internal bool ScriptTickReadsInventory;
    internal bool InvTickReadsInventory;
    internal byte ScriptTickProbeCooldown;
    internal Entity? ScriptTickQuiescentWatcher;
    internal int TickQuiescentListIndex = -1;
    internal int DynamicLightListIndex = -1;
    internal double CachedLookAngle = double.NaN;
    internal double CachedLookCos;
    internal double CachedLookSin;
    public Line? MidTexLine;
    public Sector3D? Sector3D;

    public Entity? RenderBlockNext;
    public Entity? RenderBlockPrevious;
    public int RenderBlock = -1;
    public BlockRange BlockRange;
    public bool InPhysicsBlockmap;

    public int BlockmapCount;
    public EntityFlags Flags;
    public Vec3D Position;
    public double Radius;
    public double Height;
    public int SubsectorId;
    public FrameState FrameState;
    public double AngleRadians;
    public double PrevAngleRadians;
    public double PitchRadians;
    public double PrevPitchRadians;
    public double RollRadians;
    public double PrevRollRadians;
    internal int LastInterpolationTick = -1;
    public double SpriteAngleRadians;
    public double SpriteRotationRadians;
    public Vec2D Scale = Vec2D.One;
    public Vec2D SpriteOffset;
    public Vec3D WorldOffset;
    public int RenderFlags;
    public int ScriptSpriteIndex = -1;
    public int ScriptFrame = -1;
    internal int MoveDirInt { get => (int)m_direction; set => m_direction = (MoveDir)value; }
    public ZScriptObject? ScriptInstance;
    public System.Collections.Generic.List<ZScriptObject>? ScriptInventory;
    internal ulong ScriptInventoryBloom;
    public int TickingScriptInventoryCount;
    public int VisualOnlyScriptInventoryCount;
    public int DamageScriptInventoryCount;
    public bool HasQuiescentScriptInventory;
    public Dictionary<string, double>? ScriptUserVars;
    public Dictionary<string, Dictionary<int, double>>? ScriptUserArrays;
    public bool IsSwitchableActive;
    public int ScriptMassOverride;
    public double EffectiveMass => ScriptMassOverride > 0 ? ScriptMassOverride : Properties.Mass;
    public double? ScriptFloatSpeedOverride;
    public double? ScriptFrictionOverride;
    public int ScriptDropAmount;
    public int? ScriptWeaponAmmoGive1;
    public int? ScriptWeaponAmmoGive2;
    public bool ScriptPickupGood;
    public int ScriptDamageOverride = -1;
    public string? ScriptDamageType;
    public int ScriptPainThresholdOverride = -1;
    public int ScriptRipperLevel;
    public int ScriptRipMin;
    public int ScriptRipMax;
    public string? ScriptTeleFogSource;
    public string? ScriptTeleFogDest;
    public string? ScriptTranslation;
    public int WeaponReloadCounter;
    public int WeaveIndexXY;
    public int WeaveIndexZ;
    public int FloatBobPhase;

    public double GetUserVar(string name) =>
        ScriptUserVars != null && ScriptUserVars.TryGetValue(name, out double v) ? v : 0.0;

    public void SetUserVar(string name, double value)
    {
        ScriptUserVars ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        ScriptUserVars[name] = value;
    }

    public double GetUserArray(string name, int index) =>
        ScriptUserArrays != null && ScriptUserArrays.TryGetValue(name, out var arr) && arr.TryGetValue(index, out double v) ? v : 0.0;

    public void SetUserArray(string name, int index, double value)
    {
        ScriptUserArrays ??= new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase);
        if (!ScriptUserArrays.TryGetValue(name, out var arr))
        {
            arr = new Dictionary<int, double>();
            ScriptUserArrays[name] = arr;
        }
        arr[index] = value;
    }
    public uint ScriptShadeColor;
    public bool HasStencilColor;
    public bool ScriptNoDamage;
    public bool ScriptNoPain;
    public bool ScriptFrightened;
    internal bool SpecialMissileHitHandled;
    internal bool SkipNextScriptMissileDamage;
    public ZDoomEntityFlags ZDoomFlags;
    public string? ScriptSpecies;
    public double? ScriptSpeedOverride;
    public int ScriptSpawnHealthOverride;
    public double SpotInnerAngle;
    public double SpotOuterAngle;
    public bool LevelStatsCounted;
    public bool AllowOverlapEscape;
    public bool HasCrashed;
    public bool IsIceCorpse;
    public bool DontCorpse;
    public bool BossDeath;
    public bool NoExplodeFloor;
    public bool BounceOnCeilings;
    public bool UseBounceState;
    public bool CeilingHugger;
    public bool FloorHugger;
    public bool WasExtremeDeath;
    public bool InChase;
    public string? LastDeathDamageType;
    public Dictionary<string, int>? ActorInventory;
    internal ulong ActorInventoryBloom;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ComputeInventoryBloomMask(ReadOnlySpan<char> name)
    {
        uint h = 2166136261u;
        for (int i = 0; i < name.Length; i++)
        {
            uint c = name[i];
            if (c - 'A' <= ('Z' - 'A'))
                c |= 32u;
            h = (h ^ c) * 16777619u;
        }
        return (1UL << (int)(h & 63u)) | (1UL << (int)((h >> 6) & 63u));
    }
    public List<AttachedDynamicLight>? AttachedLights;

    public struct AttachedDynamicLight
    {
        public string Id;
        public DynamicLightType Type;
        public Vec3F Color;
        public float Size;
        public float SecondarySize;
        public float Interval;
        public float Chance;
        public Vec3F Offset;
        public bool Subtractive;
        public bool DontLightSelf;
        public bool IsWorldOffset;
        public int SpawnTick;
    }

    public void AttachDynamicLight(in AttachedDynamicLight light)
    {
        if (IsDisposed || string.IsNullOrEmpty(light.Id))
            return;

        AttachedLights ??= [];
        for (int i = 0; i < AttachedLights.Count; i++)
        {
            if (string.Equals(AttachedLights[i].Id, light.Id, StringComparison.OrdinalIgnoreCase))
            {
                AttachedLights[i] = light;
                World?.EntityManager.RegisterDynamicLightEntity(this);
                return;
            }
        }

        AttachedLights.Add(light);
        World?.EntityManager.RegisterDynamicLightEntity(this);
    }

    public void RemoveDynamicLight(string id)
    {
        if (AttachedLights == null || string.IsNullOrEmpty(id))
            return;

        for (int i = AttachedLights.Count - 1; i >= 0; i--)
        {
            if (string.Equals(AttachedLights[i].Id, id, StringComparison.OrdinalIgnoreCase))
                AttachedLights.RemoveAt(i);
        }
    }

    public void SetCountItemFlag(bool set)
    {
        bool had = Flags.CountItem();
        if (had == set)
            return;

        Flags.SetCountItem(set);
        if (!LevelStatsCounted || World == null || IsDisposed)
            return;

        if (set)
            World.LevelStats.TotalItems++;
        else if (World.LevelStats.TotalItems > 0)
            World.LevelStats.TotalItems--;
    }

    public void SetCountKillFlag(bool set)
    {
        bool had = Flags.CountKill();
        if (had == set)
            return;

        Flags.SetCountKill(set);
        if (!LevelStatsCounted || World == null || IsDisposed || Flags.Friendly() || IsDead())
            return;

        if (set)
            World.LevelStats.TotalMonsters++;
        else if (World.LevelStats.TotalMonsters > 0)
            World.LevelStats.TotalMonsters--;
    }

    public void SetFriendlyFlag(bool set)
    {
        bool had = Flags.Friendly();
        if (had == set)
            return;

        Flags.SetFriendly(set);
        if (!LevelStatsCounted || World == null || IsDisposed || !Flags.CountKill() || IsDead())
            return;

        if (set)
        {
            if (World.LevelStats.TotalMonsters > 0)
                World.LevelStats.TotalMonsters--;
        }
        else
        {
            World.LevelStats.TotalMonsters++;
        }
    }

    public int GetActorInventoryCount(ReadOnlySpan<char> itemName)
    {
        if (ActorInventory == null || ActorInventory.Count == 0 || itemName.IsEmpty)
            return 0;

        var lookup = ActorInventory.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(itemName, out int exact))
            return exact;

        var composer = World?.EntityManager?.DefinitionComposer;
        if (composer == null || !composer.HasDerivedDefinitions(itemName))
            return 0;

        int total = 0;
        foreach (var kv in ActorInventory)
        {
            var def = composer.GetByName(kv.Key);
            if (def != null && def.IsType(itemName))
                total += kv.Value;
        }
        return total;
    }

    public bool GiveActorInventory(EntityDefinition? def, string itemName, int amount)
    {
        if (string.IsNullOrEmpty(itemName) || IsDisposed)
            return false;

        string key = def?.Name ?? itemName;
        int maxAmount = def != null
            ? (def.Properties.Inventory.MaxAmount > 0 ? def.Properties.Inventory.MaxAmount : 1)
            : int.MaxValue;
        if (amount <= 0)
            amount = maxAmount;

        ActorInventory ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ActorInventory.TryGetValue(key, out int current);
        int next = (int)Math.Min((long)maxAmount, (long)current + amount);
        if (next <= current && current > 0)
            return false;

        ActorInventory[key] = next;
        ActorInventoryBloom |= ComputeInventoryBloomMask(key);
        WakeTickQuiescenceForInventoryChange();
        if (IsInIdleLookSleep)
            WakeForTick();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WakeTickQuiescenceForInventoryChange()
    {
        bool wakeScript = ScriptTickQuiescent && ScriptTickReadsInventory;
        bool wakeInv = HasTickQuiescentInventory && InvTickReadsInventory;
        if (wakeScript || wakeInv)
            World?.ZScriptRuntime?.WakeEntityTickQuiescence(this, wakeForTick: true, wakeScript: wakeScript, wakeInv: wakeInv);
    }

    public bool TakeActorInventory(string itemName, int amount)
    {
        if (ActorInventory == null || ActorInventory.Count == 0 || string.IsNullOrEmpty(itemName))
            return false;

        int takeAmount = amount <= 0 ? int.MaxValue : amount;
        if (ActorInventory.TryGetValue(itemName, out int exact))
        {
            if (takeAmount >= exact)
            {
                ActorInventory.Remove(itemName);
                if (ActorInventory.Count == 0)
                    ActorInventoryBloom = 0;
            }
            else
                ActorInventory[itemName] = exact - takeAmount;
            WakeTickQuiescenceForInventoryChange();
            return true;
        }

        var composer = World?.EntityManager?.DefinitionComposer;
        if (composer == null)
            return false;

        List<string>? toRemove = null;
        string? toDecrementKey = null;
        int toDecrementNewVal = 0;
        int remaining = takeAmount;
        bool removedAny = false;
        foreach (var kv in ActorInventory)
        {
            if (remaining <= 0)
                break;
            var def = composer.GetByName(kv.Key);
            if (def == null || !def.IsType(itemName))
                continue;

            removedAny = true;
            if (remaining >= kv.Value)
            {
                remaining -= kv.Value;
                toRemove ??= [];
                toRemove.Add(kv.Key);
            }
            else
            {
                toDecrementKey = kv.Key;
                toDecrementNewVal = kv.Value - remaining;
                remaining = 0;
            }
        }

        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                ActorInventory.Remove(toRemove[i]);
            if (ActorInventory.Count == 0)
                ActorInventoryBloom = 0;
        }
        if (toDecrementKey != null)
            ActorInventory[toDecrementKey] = toDecrementNewVal;

        if (removedAny)
            WakeTickQuiescenceForInventoryChange();

        return removedAny;
    }

    public void ClearActorInventory()
    {
        if (ActorInventory != null && ActorInventory.Count > 0)
        {
            ActorInventory.Clear();
            ActorInventoryBloom = 0;
            WakeTickQuiescenceForInventoryChange();
        }
    }
    private int m_remainingBounces;
    private bool m_zdoomBounceActive;
    private bool m_bouncedThisHit;
    private int m_lastReflectTick = int.MinValue / 2;
    private int m_lastReflectDefId = -1;
    private int m_lastReflectOwnerId = -1;
    public Vec3D Velocity;
    public IAudioSource? AudioSource;
    public SubmersionLevel WaterSubmersionLevel;
    public Sector? WaterControlSector;

    public int Health;
    public int MoveCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? Target() => m_target != null && m_target.Id == m_targetId ? m_target : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? Tracer() => m_tracer != null && m_tracer.Id == m_tracerId ? m_tracer : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? Owner() => m_owner != null && m_owner.Id == m_ownerId ? m_owner : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? Master() => m_master != null && m_master.Id == m_masterId ? m_master : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? OnEntity() => m_onEntity != null && m_onEntity.Id == m_onEntityId ? m_onEntity : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? OverEntity() => m_overEntity != null && m_overEntity.Id == m_overEntityId ? m_overEntity : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? LowestCeilingEntity() => LowestCeilingObject is Entity entity && entity.Id == m_lowCeilEntityId ? entity : null;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity? HighestFloorEntity() => HighestFloorObject is Entity entity && entity.Id == m_highFloorEntityId ? entity : null;

    public EntityDefinition Definition;
    public EntityProperties Properties;

    public Vec3D PrevPosition;
    public Vec3D SpawnPoint;
    public int SpawnGametick;
    public int ScriptSpawnTime;
    public int ScriptBounceCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetScriptAge() =>
        World != null ? Math.Max(0, World.GlobalData.TotalTime - ScriptSpawnTime) : 0;

    public Vec3D CenterPoint => new(Position.X, Position.Y, Position.Z + (Height / 2));
    public Vec3D ProjectileAttackPos => new(Position.X, Position.Y, Position.Z + 32 + GetPlayerAttackZDelta());
    public Vec3D HitscanAttackPos => new(Position.X, Position.Y, Position.Z + (Height / 2) + GetPlayerAttackZOffset());

    private double GetPlayerAttackZOffset() =>
        IsPlayer && Properties.Player.AttackZOffset > 0 ? Properties.Player.AttackZOffset : 8.0;

    private double GetPlayerAttackZDelta() =>
        IsPlayer && Properties.Player.AttackZOffset > 0 && Properties.Player.AttackZOffset != 8
            ? Properties.Player.AttackZOffset - 8.0
            : 0.0;
    public Vec3D CalcLastVelocity() => Position - PrevPosition;
    public int FrozenTics;
    public int SectorId;
    public Sector Sector;
    public Sector HighestFloorSector;
    public Sector LowestCeilingSector;
    // The sector's properties to use for rendering a sprite (light level, color, fog, etc). Entity rendering currently cannot generate different vertical slices so one is picked.
    public Sector? LightSector3D;
    // Can be Sector or Entity
    public IFloorCeilingAnchor HighestFloorObject;
    public IFloorCeilingAnchor LowestCeilingObject;
    public double LowestCeilingZ;
    public double HighestFloorZ;
    public DynamicArray<IntersectSectorNode> IntersectSectors = new(16, arrayPool: true);
    public int Id;
    public int ThingId { get; private set; }
    // Index in Blockmap.BlockLines
    public int BlockingBlockLineIndex;
    public Line? ScriptBlockingLine;
    public Entity? BlockingEntity;
    public SectorPlane? BlockingSectorPlane;
    public Sector3D? BlockingSector3D;

    // Values that are modified from EntityProperties
    public int Threshold;
    public int ReactionTime;

    public bool OnGround;
    public bool MoveLinked;
    public bool Respawn;
    public bool HadOnEntity;
    public bool StealthVisible;
    public bool HasMovementZ;
    public bool HasMovementXY;
    public bool SectorMovement3D;
    public bool IsBoomSentient;
    public float Alpha;
    public RenderStyle RenderStyle;

    public ZDoomLineSpecialType Special;
    public SpecialArgs Args;

    public int LastRenderGametick;
    public double RenderDistanceSquared = double.MaxValue;
    public short SlowTickMultiplier = 1;
    public short SlowTickMoveMultiplier = 1;
    public short ChaseFailureSkipCount;
    public int LastSightBlockerLineIndex = -1;
    internal int LastFailedSightTargetId = -1;
    internal int LastFailedSightGeometryVersion;
    internal ulong LastSightRayMask;
    internal int LastFailedSightGametick = int.MinValue;
    internal bool LastSightResult;
    internal Vec3D LastFailedSightFromPos;
    internal Vec3D LastFailedSightToPos;
    internal double LastFailedSightFromHeight;
    internal double LastFailedSightToHeight;
    public double ClosetChaseSpeed = DefaultClosetChaseSpeed;
    public virtual SoundChannel WeaponSoundChannel => SoundChannel.Default;
    public virtual int ProjectileKickBack => Properties.ProjectileKickBack;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBlocked() => BlockingEntity != null || BlockingBlockLineIndex != -1 || BlockingSectorPlane != null;
    public readonly DynamicArray<int> IntersectMidTexLines = new();
    public LinkableNode<Entity>? ThingIdNode;
    public bool IsDisposed;
    public bool WaitSoundDispose;

    public ClosetFlags ClosetFlags;

    public double Gravity;
    public int MaxTargetRange;
    public int MinMissileChance;
    public int MeleeThreshold;

    public MapUserProperties UserProperties;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsFrozen() => FrozenTics > 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsDead() => Health <= 0;
    public virtual double ViewZ => 8.0;
    public bool IsDeathStateFinished => IsDead() && FrameState.Frame.Ticks == -1;
    public virtual bool IsInvulnerable => Flags.Invulnerable();
    public virtual Player? PlayerObj => null;
    public virtual bool IsPlayer => false;
    public bool OnSectorFloorZ(Sector sector) => sector.ToFloorZ(Position) == Position.Z;

    // This follows the pattern from WeakEntity.cs. Unrolled the properties here to save the padding from the struct.
    private Entity? m_target;
    private Entity? m_tracer;
    private Entity? m_owner;
    private Entity? m_master;
    internal Entity? MasterChildHead;
    internal Entity? MasterChildNext;
    internal Entity? MasterChildPrev;
    public bool IsSleepingOnMaster;
    private ZScriptVec3? m_cachedScriptPos;
    private ZScriptVec3? m_cachedScriptVel;
    private Entity? m_onEntity;
    private Entity? m_overEntity;

    private int m_targetId;
    private int m_tracerId;
    private int m_ownerId;
    private int m_masterId;
    private int m_onEntityId;
    private int m_overEntityId;
    private int m_lowCeilEntityId;
    private int m_highFloorEntityId;

    public Entity()
    {
        World = null!;
        Definition = null!;
        HighestFloorObject = null!;
        HighestFloorSector = null!;
        LowestCeilingObject = null!;
        LowestCeilingSector = null!;
        Sector = Sector.Default;
        SubsectorId = 0;
        Properties = null!;
        BlockRange.StartX = Constants.ClearBlock;
        InPhysicsBlockmap = false;
        BlockingBlockLineIndex = -1;
    }

    public void Set(int index, int id, int thingId, EntityDefinition definition, in Vec3D position, double angleRadians,
        Sector sector, IWorld world, in SpecialArgs args)
    {
        IsDisposed = false;
        BlockRange.StartX = Constants.ClearBlock;
        InPhysicsBlockmap = false;
        MasterChildHead = null;
        MasterChildNext = null;
        MasterChildPrev = null;
        IsSleepingOnMaster = false;
        m_cachedScriptPos = null;
        m_cachedScriptVel = null;
        ActiveTickNext = null;
        ActiveTickPrevious = null;
        IsTickActive = false;
        StaticSleepTicks = 0;
        TickWheelNext = null;
        TickWheelPrevious = null;
        TickWheelSlot = -1;
        ScheduledWakeTick = 0;
        IdleLookIndex = -1;
        IdleLookTier = 0;
        ScriptTickQuiescent = false;
        ScriptTickSkipsSuperTick = false;
        HasTickQuiescentInventory = false;
        ScriptTickReadsCurState = false;
        InvTickReadsCurState = false;
        ScriptTickReadsPosition = false;
        InvTickReadsPosition = false;
        ScriptTickReadsInventory = false;
        InvTickReadsInventory = false;
        ScriptTickProbeCooldown = 0;
        ScriptTickQuiescentWatcher = null;
        TickQuiescentListIndex = -1;
        DynamicLightListIndex = -1;
        CachedLookAngle = double.NaN;
        Health = definition.Properties.Health;

        World = world;
        SpawnGametick = world.Gametick;
        ScriptSpawnTime = world.GlobalData.TotalTime;
        ScriptBounceCount = 0;
        Index = index;
        Id = id;
        world.EntityManager.SetThingId(this, thingId);
        Definition = definition;
        Flags = definition.Flags;
        Properties = definition.Properties;
        ReactionTime = world.SkillDefinition.InstantReaction && (definition.Flags.IsMonster() || definition.Flags.CountKill())
            ? 0
            : Properties.ReactionTime;

        AngleRadians = angleRadians;
        PrevAngleRadians = angleRadians;
        PitchRadians = 0;
        PrevPitchRadians = 0;
        RollRadians = 0;
        PrevRollRadians = 0;
        LastInterpolationTick = -1;
        SpriteAngleRadians = 0;
        SpriteRotationRadians = 0;
        Scale = new Vec2D(definition.Properties.ScaleX ?? definition.Properties.Scale, definition.Properties.ScaleY ?? definition.Properties.Scale);
        SpriteOffset = Vec2D.Zero;
        WorldOffset = Vec3D.Zero;
        RenderFlags = definition.RenderFlags;
        ScriptSpriteIndex = -1;
        ScriptFrame = -1;
        if (ScriptInventory != null && ScriptInventory.Count > 0)
        {
            World?.ZScriptRuntime?.DetachAllScriptInventory(this);
            ScriptInventory.Clear();
        }
        ScriptInventoryBloom = 0;
        TickingScriptInventoryCount = 0;
        VisualOnlyScriptInventoryCount = 0;
        DamageScriptInventoryCount = 0;
        HasQuiescentScriptInventory = false;
        if (ScriptInstance != null)
        {
            ScriptInstance.IsDestroyed = true;
            ScriptInstance = null;
        }
        ScriptUserVars?.Clear();
        ScriptUserArrays?.Clear();
        if (definition.DefaultUserVariables != null)
        {
            ScriptUserVars ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in definition.DefaultUserVariables)
                ScriptUserVars[kv.Key] = kv.Value;
        }
        IsSwitchableActive = false;
        ScriptMassOverride = 0;
        ScriptFloatSpeedOverride = null;
        ScriptFrictionOverride = null;
        ScriptDropAmount = 0;
        ScriptWeaponAmmoGive1 = null;
        ScriptWeaponAmmoGive2 = null;
        ScriptPickupGood = false;
        ScriptDamageOverride = -1;
        ScriptDamageType = null;
        ScriptPainThresholdOverride = -1;
        ScriptRipperLevel = 0;
        ScriptRipMin = 0;
        ScriptRipMax = 0;
        ScriptTeleFogSource = null;
        ScriptTeleFogDest = null;
        ScriptTranslation = null;
        WeaponReloadCounter = 0;
        WeaveIndexXY = 0;
        WeaveIndexZ = 0;
        FloatBobPhase = (int)definition.Properties.FloatBobPhase;
        HasStencilColor = definition.Properties.StencilColor.HasValue;
        ScriptShadeColor = definition.Properties.StencilColor.HasValue
            ? unchecked((uint)definition.Properties.StencilColor.Value)
            : 0u;
        ScriptNoDamage = (definition.ZDoomFlags & ZDoomEntityFlags.NoDamage) != 0;
        ScriptNoPain = (definition.ZDoomFlags & ZDoomEntityFlags.NoPain) != 0;
        ScriptFrightened = (definition.ZDoomFlags & ZDoomEntityFlags.Frightened) != 0;
        SpecialMissileHitHandled = false;
        SkipNextScriptMissileDamage = false;
        ZDoomFlags = definition.ZDoomFlags;
        ScriptSpecies = null;
        ScriptBounceCount = 0;
        ScriptSpeedOverride = null;
        ScriptSpawnHealthOverride = 0;
        SpotInnerAngle = 0;
        SpotOuterAngle = 0;
        LevelStatsCounted = false;
        AllowOverlapEscape = false;
        HasCrashed = false;
        IsIceCorpse = false;
        DontCorpse = definition.DontCorpse;
        BossDeath = definition.BossDeath;
        NoExplodeFloor = definition.NoExplodeFloor;
        BounceOnCeilings = definition.BounceOnCeilings;
        UseBounceState = definition.UseBounceState;
        CeilingHugger = definition.CeilingHugger;
        FloorHugger = definition.FloorHugger;
        WasExtremeDeath = false;
        LastDeathDamageType = null;
        ActorInventory?.Clear();
        ActorInventoryBloom = 0;
        AttachedLights?.Clear();
        m_remainingBounces = definition.Properties.BounceCount;
        m_zdoomBounceActive = HasZDoomBounceConfigured(definition.Properties.BounceType, definition.ZDoomFlags, definition.BounceOnCeilings);
        m_bouncedThisHit = false;
        m_lastReflectTick = int.MinValue / 2;
        m_lastReflectDefId = -1;
        m_lastReflectOwnerId = -1;
        Height = definition.Properties.Height;
        Radius = definition.Properties.Radius;
        Position = position;
        PrevPosition = Position;
        Sector = sector;
        SectorId = sector.Id;
        LowestCeilingZ = sector.Ceiling.Z;
        HighestFloorZ = sector.Floor.Z;
        HighestFloorSector = sector;
        HighestFloorObject = sector;
        LowestCeilingSector = sector;
        LowestCeilingObject = sector;
        LightSector3D = null;
        CheckOnGround();

        Threshold = 0;
        Gravity = 1;

        Alpha = (float)Properties.Alpha;
        RenderStyle = Properties.RenderStyle;
        MonsterMovementSpeed = Properties.MonsterMovementSpeed;
        MaxTargetRange = Properties.MaxTargetRange;
        MinMissileChance = Properties.MinMissileChance;
        MeleeThreshold = Properties.MeleeThreshold;
        IsBoomSentient = GetBoomSentient();

        if (definition.Properties.VSpeed != 0.0)
            Velocity.Z = definition.Properties.VSpeed;
        if (definition.Properties.StencilColor.HasValue)
        {
            ScriptShadeColor = unchecked((uint)definition.Properties.StencilColor.Value);
            HasStencilColor = true;
        }

        FrameState = new(FrameStateOptions.DestroyOnStop);
        Args = args;
        LastSightBlockerLineIndex = -1;
        LastFailedSightTargetId = -1;
    }

    public void Set(int index, EntityModel entityModel, EntityDefinition definition, IWorld world)
    {
        World = world;
        SpawnGametick = world.Gametick;
        ScriptSpawnTime = entityModel.ScriptSpawnTime ?? world.GlobalData.TotalTime;
        ScriptBounceCount = 0;
        Index = index;
        IsDisposed = false;
        BlockRange.StartX = Constants.ClearBlock;
        InPhysicsBlockmap = false;
        MasterChildHead = null;
        MasterChildNext = null;
        MasterChildPrev = null;
        IsSleepingOnMaster = false;
        m_cachedScriptPos = null;
        m_cachedScriptVel = null;
        ActiveTickNext = null;
        ActiveTickPrevious = null;
        IsTickActive = false;
        StaticSleepTicks = 0;
        TickWheelNext = null;
        TickWheelPrevious = null;
        TickWheelSlot = -1;
        ScheduledWakeTick = 0;
        IdleLookIndex = -1;
        IdleLookTier = 0;
        ScriptTickQuiescent = false;
        ScriptTickSkipsSuperTick = false;
        HasTickQuiescentInventory = false;
        ScriptTickReadsCurState = false;
        InvTickReadsCurState = false;
        ScriptTickReadsPosition = false;
        InvTickReadsPosition = false;
        ScriptTickReadsInventory = false;
        InvTickReadsInventory = false;
        ScriptTickProbeCooldown = 0;
        ScriptTickQuiescentWatcher = null;
        TickQuiescentListIndex = -1;
        DynamicLightListIndex = -1;
        CachedLookAngle = double.NaN;
        Id = entityModel.Id;
        world.EntityManager.SetThingId(this, entityModel.ThingId);
        Definition = definition;
        Flags = new EntityFlags(entityModel.Flags);
        Properties = definition.Properties;
        Threshold = entityModel.Threshold;
        ReactionTime = entityModel.ReactionTime;

        Health = entityModel.Health;

        AngleRadians = SanitizeFinite(entityModel.AngleRadians, 0.0);
        PrevAngleRadians = AngleRadians;
        PitchRadians = SanitizeFinite(entityModel.PitchRadians ?? 0.0, 0.0);
        PrevPitchRadians = PitchRadians;
        RollRadians = SanitizeFinite(entityModel.RollRadians ?? 0.0, 0.0);
        PrevRollRadians = RollRadians;
        LastInterpolationTick = -1;
        SpriteAngleRadians = SanitizeFinite(entityModel.SpriteAngleRadians ?? 0.0, 0.0);
        SpriteRotationRadians = SanitizeFinite(entityModel.SpriteRotationRadians ?? 0.0, 0.0);
        double defaultScaleX = definition.Properties.ScaleX ?? definition.Properties.Scale;
        double defaultScaleY = definition.Properties.ScaleY ?? definition.Properties.Scale;
        Scale = new Vec2D(
            SanitizeFinite(entityModel.ScaleX ?? defaultScaleX, defaultScaleX),
            SanitizeFinite(entityModel.ScaleY ?? defaultScaleY, defaultScaleY));
        SpriteOffset = Vec2D.Zero;
        WorldOffset = Vec3D.Zero;
        RenderFlags = entityModel.RenderFlags ?? definition.RenderFlags;
        ScriptSpriteIndex = !string.IsNullOrEmpty(entityModel.ScriptSprite)
            ? world.ArchiveCollection.EntityFrameTable.GetSpriteIndex(entityModel.ScriptSprite)
            : -1;
        ScriptFrame = entityModel.ScriptFrame ?? -1;
        if (ScriptInventory != null && ScriptInventory.Count > 0)
        {
            World?.ZScriptRuntime?.DetachAllScriptInventory(this);
            ScriptInventory.Clear();
        }
        ScriptInventoryBloom = 0;
        TickingScriptInventoryCount = 0;
        VisualOnlyScriptInventoryCount = 0;
        DamageScriptInventoryCount = 0;
        HasQuiescentScriptInventory = false;
        if (ScriptInstance != null)
        {
            ScriptInstance.IsDestroyed = true;
            ScriptInstance = null;
        }
        ScriptUserVars?.Clear();
        ScriptUserArrays?.Clear();
        if (definition.DefaultUserVariables != null)
        {
            ScriptUserVars ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in definition.DefaultUserVariables)
                ScriptUserVars[kv.Key] = kv.Value;
        }
        if (entityModel.ScriptUserVars != null && entityModel.ScriptUserVars.Count > 0)
        {
            ScriptUserVars ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in entityModel.ScriptUserVars)
                ScriptUserVars[kv.Key] = SanitizeFinite(kv.Value);
        }
        IsSwitchableActive = false;
        ScriptMassOverride = 0;
        ScriptFloatSpeedOverride = null;
        ScriptFrictionOverride = null;
        ScriptDropAmount = entityModel.ScriptDropAmount ?? 0;
        ScriptWeaponAmmoGive1 = entityModel.ScriptWeaponAmmoGive1;
        ScriptWeaponAmmoGive2 = entityModel.ScriptWeaponAmmoGive2;
        ScriptDamageOverride = -1;
        ScriptDamageType = null;
        ScriptPainThresholdOverride = -1;
        ScriptRipperLevel = 0;
        ScriptRipMin = 0;
        ScriptRipMax = 0;
        ScriptTeleFogSource = null;
        ScriptTeleFogDest = null;
        ScriptTranslation = null;
        WeaponReloadCounter = 0;
        WeaveIndexXY = 0;
        WeaveIndexZ = 0;
        FloatBobPhase = (int)definition.Properties.FloatBobPhase;
        HasStencilColor = definition.Properties.StencilColor.HasValue;
        ScriptShadeColor = definition.Properties.StencilColor.HasValue
            ? unchecked((uint)definition.Properties.StencilColor.Value)
            : 0u;
        ScriptNoDamage = (definition.ZDoomFlags & ZDoomEntityFlags.NoDamage) != 0;
        ScriptNoPain = (definition.ZDoomFlags & ZDoomEntityFlags.NoPain) != 0;
        ScriptFrightened = (definition.ZDoomFlags & ZDoomEntityFlags.Frightened) != 0;
        SpecialMissileHitHandled = false;
        SkipNextScriptMissileDamage = false;
        ZDoomFlags = definition.ZDoomFlags;
        ScriptSpecies = null;
        ScriptBounceCount = 0;
        ScriptSpeedOverride = null;
        int scaledSpawnHealth = GetSkillScaledSpawnHealth(world);
        ScriptSpawnHealthOverride = scaledSpawnHealth != definition.Properties.Health ? scaledSpawnHealth : 0;
        SpotInnerAngle = entityModel.SpotInnerAngle ?? 0;
        SpotOuterAngle = entityModel.SpotOuterAngle ?? 0;
        AllowOverlapEscape = false;
        HasCrashed = entityModel.HasCrashed ?? false;
        IsIceCorpse = false;
        DontCorpse = definition.DontCorpse;
        BossDeath = definition.BossDeath;
        NoExplodeFloor = definition.NoExplodeFloor;
        BounceOnCeilings = definition.BounceOnCeilings;
        UseBounceState = definition.UseBounceState;
        CeilingHugger = definition.CeilingHugger;
        FloorHugger = definition.FloorHugger;
        WasExtremeDeath = false;
        LastDeathDamageType = null;
        m_remainingBounces = definition.Properties.BounceCount;
        m_zdoomBounceActive = HasZDoomBounceConfigured(definition.Properties.BounceType, definition.ZDoomFlags, definition.BounceOnCeilings);
        m_bouncedThisHit = false;
        m_lastReflectTick = int.MinValue / 2;
        m_lastReflectDefId = -1;
        m_lastReflectOwnerId = -1;
        InPhysicsBlockmap = false;

        Position = entityModel.Box.GetCenter();
        Height = entityModel.Box.Height;
        Radius = entityModel.Box.Radius;

        PrevPosition = entityModel.Box.GetCenter();
        Velocity.X = entityModel.VelocityX;
        Velocity.Y = entityModel.VelocityY;
        Velocity.Z = entityModel.VelocityZ;
        Sector = world.Sectors[entityModel.Sector];
        SectorId = Sector.Id;
                
        MoveLinked = entityModel.MoveLinked;
        Respawn = entityModel.Respawn;

        m_direction = (MoveDir)entityModel.MoveDir;
        Flags.SetInFloat(entityModel.BlockFloat);
        MoveCount = entityModel.MoveCount;
        FrozenTics = entityModel.FrozenTics;
        Gravity = entityModel.Gravity;

        HighestFloorSector = Sector;
        LowestCeilingSector = Sector;
        HighestFloorObject = Sector;
        LowestCeilingObject = Sector;
        LightSector3D = null;
        LastSightBlockerLineIndex = -1;
        LastFailedSightTargetId = -1;

        MonsterMovementSpeed = Properties.MonsterMovementSpeed;

        FrameState = new(this, entityModel.Frame);

        if (entityModel.OnGround.HasValue)
            OnGround = entityModel.OnGround.Value;

        Alpha = entityModel.Alpha ?? (float)Properties.Alpha;
        RenderStyle = (RenderStyle?)entityModel.RenderStyle ?? Properties.RenderStyle;
        MaxTargetRange = entityModel.MaxTargetRange ?? Properties.MaxTargetRange;
        MinMissileChance = entityModel.MinMissileChance ?? Properties.MinMissileChance;
        MeleeThreshold = entityModel.MeleeThreshold ?? Properties.MeleeThreshold;
        IsBoomSentient = GetBoomSentient();
        Args = entityModel.Args;
        LevelStatsCounted = false;
        AllowOverlapEscape = false;
        ActorInventory?.Clear();
        ActorInventoryBloom = 0;
        if (entityModel.ActorInventory != null && entityModel.ActorInventory.Count > 0)
        {
            ActorInventory ??= new Dictionary<string, int>(entityModel.ActorInventory.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entityModel.ActorInventory.Count; i++)
            {
                var item = entityModel.ActorInventory[i];
                if (!string.IsNullOrEmpty(item.Name) && item.Amount > 0)
                {
                    ActorInventory[item.Name] = item.Amount;
                    ActorInventoryBloom |= ComputeInventoryBloomMask(item.Name);
                }
            }
        }

        if (entityModel.IsBlood.HasValue && entityModel.IsBlood.Value)
            Definition.Type = EntityType.Blood;

        if (Flags.Stealth())
            StealthVisible = IsDead();
    }

    private bool GetBoomSentient() => Definition.Properties.Health > 0 && Definition.SeeState.HasValue;

    internal static double SanitizeFinite(double value, double fallback = 0.0) =>
        double.IsFinite(value) ? value : fallback;

    internal static float SanitizeFiniteFloat(float value, float fallback = 0.0f) =>
        float.IsFinite(value) ? value : fallback;

    public EntityModel ToEntityModel(EntityModel entityModel)
    {
        entityModel.Name = Definition.Name;
        entityModel.Id = Id;
        entityModel.ThingId = ThingId;
        entityModel.AngleRadians = SanitizeFinite(AngleRadians);
        double pitch = SanitizeFinite(PitchRadians);
        entityModel.PitchRadians = pitch != 0 ? pitch : null;
        double roll = SanitizeFinite(RollRadians);
        entityModel.RollRadians = roll != 0 ? roll : null;
        double spriteAngle = SanitizeFinite(SpriteAngleRadians);
        entityModel.SpriteAngleRadians = spriteAngle != 0 ? spriteAngle : null;
        double spriteRot = SanitizeFinite(SpriteRotationRadians);
        entityModel.SpriteRotationRadians = spriteRot != 0 ? spriteRot : null;
        double defaultScaleX = Definition.Properties.ScaleX ?? Definition.Properties.Scale;
        double defaultScaleY = Definition.Properties.ScaleY ?? Definition.Properties.Scale;
        double scaleX = SanitizeFinite(Scale.X, defaultScaleX);
        double scaleY = SanitizeFinite(Scale.Y, defaultScaleY);
        entityModel.ScaleX = scaleX != defaultScaleX ? scaleX : null;
        entityModel.ScaleY = scaleY != defaultScaleY ? scaleY : null;
        entityModel.RenderFlags = RenderFlags != 0 ? RenderFlags : null;
        entityModel.ScriptSprite = ScriptSpriteIndex >= 0
            ? World.ArchiveCollection.EntityFrameTable.GetSpriteName(ScriptSpriteIndex)
            : null;
        entityModel.ScriptFrame = ScriptFrame >= 0 ? ScriptFrame : null;
        if (ScriptUserVars is { Count: > 0 })
        {
            var sanitizedUserVars = new Dictionary<string, double>(ScriptUserVars.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in ScriptUserVars)
                sanitizedUserVars[kv.Key] = SanitizeFinite(kv.Value);
            entityModel.ScriptUserVars = sanitizedUserVars;
        }
        else
        {
            entityModel.ScriptUserVars = null;
        }
        entityModel.SpawnPointX = SanitizeFinite(SpawnPoint.X);
        entityModel.SpawnPointY = SanitizeFinite(SpawnPoint.Y);
        entityModel.SpawnPointZ = SanitizeFinite(SpawnPoint.Z);

        entityModel.Box.CenterX = SanitizeFinite(Position.X);
        entityModel.Box.CenterY = SanitizeFinite(Position.Y);
        entityModel.Box.CenterZ = SanitizeFinite(Position.Z);
        entityModel.Box.Radius = SanitizeFinite(Radius);
        entityModel.Box.Height = SanitizeFinite(Height);

        entityModel.VelocityX = SanitizeFinite(Velocity.X);
        entityModel.VelocityY = SanitizeFinite(Velocity.Y);
        entityModel.VelocityZ = SanitizeFinite(Velocity.Z);
        entityModel.Health = Health;
        entityModel.FrozenTics = FrozenTics;
        entityModel.MoveCount = MoveCount;
        entityModel.Owner = Owner()?.Id;
        entityModel.Target = Target()?.Id;
        entityModel.Master = Master()?.Id;
        entityModel.Tracer = Tracer()?.Id;
        entityModel.MoveLinked = MoveLinked;
        entityModel.Respawn = Respawn;
        entityModel.Sector = Sector.Id;
        entityModel.MoveDir = (int)m_direction;
        entityModel.BlockFloat = Flags.InFloat();

        entityModel.Frame.FrameIndex = FrameState.FrameIndex;
        entityModel.Frame.Tics = GetEffectiveCurrentTick();
        entityModel.Frame.Destroy = (FrameState.Options & FrameStateOptions.DestroyOnStop) != 0;
        entityModel.Frame.PlayerSprite = (FrameState.Options & FrameStateOptions.PlayerSprite) != 0;

        entityModel.Flags.Flags1 = Flags.Flags1;
        entityModel.Flags.Flags2 = Flags.Flags2;
        entityModel.Flags.Flags3 = Flags.Flags3;

        entityModel.Threshold = Threshold;
        entityModel.ReactionTime = ReactionTime;

        entityModel.HighSec = HighestFloorSector.Id;
        entityModel.LowSec = LowestCeilingSector.Id;

        entityModel.HighEntity = GetBoundingEntityForModel(HighestFloorObject, m_highFloorEntityId);
        entityModel.LowEntity = GetBoundingEntityForModel(LowestCeilingObject, m_lowCeilEntityId);
        entityModel.OnGround = OnGround;
        entityModel.Gravity = SanitizeFinite(Gravity, 1.0);
        entityModel.Alpha = SanitizeFiniteFloat(Alpha, (float)Properties.Alpha);
        entityModel.RenderStyle = (int)RenderStyle;
        entityModel.MaxTargetRange = MaxTargetRange;
        entityModel.MinMissileChance = MinMissileChance;
        entityModel.MeleeThreshold = MeleeThreshold;
        entityModel.IsBlood = Definition.Type == EntityType.Blood;
        entityModel.Args = Args;
        double innerAngle = SanitizeFinite(SpotInnerAngle);
        double outerAngle = SanitizeFinite(SpotOuterAngle);
        entityModel.SpotInnerAngle = innerAngle != 0 ? innerAngle : null;
        entityModel.SpotOuterAngle = outerAngle != 0 ? outerAngle : null;
        entityModel.HasCrashed = HasCrashed ? true : null;
        entityModel.ScriptDropAmount = ScriptDropAmount > 0 ? ScriptDropAmount : null;
        entityModel.ScriptWeaponAmmoGive1 = ScriptWeaponAmmoGive1;
        entityModel.ScriptWeaponAmmoGive2 = ScriptWeaponAmmoGive2;
        entityModel.ScriptSpawnTime = ScriptSpawnTime;
        if (ActorInventory != null && ActorInventory.Count > 0)
        {
            var list = new List<InventoryItemModel>(ActorInventory.Count);
            foreach (var kv in ActorInventory)
                list.Add(new InventoryItemModel { Name = kv.Key, Amount = kv.Value });
            entityModel.ActorInventory = list;
        }
        else
        {
            entityModel.ActorInventory = null;
        }
        return entityModel;
    }

    private static int? GetBoundingEntityForModel(IFloorCeilingAnchor obj, int validateEntityId)
    {
        if (obj is not Entity entity || entity.Id != validateEntityId)
            return null;

        if (entity.MidTexLine != null)
            return entity.MidTexLine.Id | EntityModel.MidTexEntityFlag;

        if (entity.Sector3D != null)
            return entity.Sector3D.SectorId | EntityModel.Sector3DEntityFlag;

        if (entity.Id < 0)
            return null;

        return entity.Id;
    }

    public virtual void CopyProperties(Entity entity)
    {
        Flags = entity.Flags;
        Health = entity.Health;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetEffectiveCurrentTick()
    {
        if (FrameState.CurrentTick == -1)
            return -1;
        if (TickWheelSlot >= 0 && World != null)
        {
            int rem = ScheduledWakeTick - World.EntityManager.WheelTick;
            return rem > 0 ? rem : 1;
        }
        if (IsInIdleLookSleep)
            return 1;
        return FrameState.CurrentTick;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanSkipStationaryPhysics() =>
        Velocity.X == 0 && Velocity.Y == 0 && Velocity.Z == 0 &&
        (OnGround || Flags.NoGravity()) &&
        BlockingBlockLineIndex == -1 &&
        BlockingEntity == null &&
        BlockingSectorPlane == null &&
        BlockingSector3D == null &&
        !m_bouncedThisHit &&
        !Flags.Skullfly() &&
        !Flags.Missile() &&
        !Flags.IgnoreDropOff() &&
        OnEntity() == null &&
        !HasPendingCorpseCrash() &&
        !CanEnemyFloatMove();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasNonZeroProjectileDamage() =>
        ScriptDamageOverride > 0 ||
        Definition.ScriptDamageFunction != null ||
        !string.IsNullOrEmpty(Definition.DamageExpression) ||
        Properties.Damage.Value > 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySkipStationaryPhysics()
    {
        if (Velocity.X != 0 || Velocity.Y != 0 || Velocity.Z != 0 ||
            (!OnGround && !Flags.NoGravity()) ||
            Flags.Skullfly() ||
            (Flags.Missile() && (!Flags.NoGravity() || HasZDoomBounceAutoOff() ||
                ((ZDoomFlags & ZDoomEntityFlags.FastProjectile) != 0 &&
                 HasNonZeroProjectileDamage() &&
                 Position.Z != HighestFloorZ &&
                 Position.Z != LowestCeilingZ - Height))) ||
            Flags.IgnoreDropOff() ||
            OnEntity() != null ||
            HasPendingCorpseCrash() ||
            CanEnemyFloatMove())
            return false;

        BlockingEntity = null;
        BlockingBlockLineIndex = -1;
        BlockingSectorPlane = null;
        BlockingSector3D = null;
        m_bouncedThisHit = false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ZScriptVec3 GetCachedScriptPos()
    {
        double x = Position.X, y = Position.Y, z = Position.Z;
        if (x == 0.0 && y == 0.0 && z == 0.0)
            return ZScriptVec3.SharedZero;
        var cached = m_cachedScriptPos;
        if (cached != null && cached.X == x && cached.Y == y && cached.Z == z)
            return cached;
        cached = new ZScriptVec3(x, y, z, isShared: true);
        m_cachedScriptPos = cached;
        return cached;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ZScriptVec3 GetCachedScriptVel()
    {
        double x = Velocity.X, y = Velocity.Y, z = Velocity.Z;
        if (x == 0.0 && y == 0.0 && z == 0.0)
            return ZScriptVec3.SharedZero;
        var cached = m_cachedScriptVel;
        if (cached != null && cached.X == x && cached.Y == y && cached.Z == z)
            return cached;
        cached = new ZScriptVec3(x, y, z, isShared: true);
        m_cachedScriptVel = cached;
        return cached;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WakeSleepingMasterChildren()
    {
        var child = MasterChildHead;
        while (child != null)
        {
            var next = child.MasterChildNext;
            if (child.IsSleepingOnMaster && !child.IsDisposed)
                child.WakeForTick();
            child = next;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WakeForTick()
    {
        StaticSleepTicks = 0;
        IsSleepingOnMaster = false;
        if (!IsDisposed && World != null)
        {
            var em = World.EntityManager;
            bool isCurrentWheel = ReferenceEquals(em.CurrentTickingWheelEntity, this);
            if (!isCurrentWheel && MasterChildHead != null)
                WakeSleepingMasterChildren();
            if (!isCurrentWheel && (ScriptTickQuiescent || HasTickQuiescentInventory))
            {
                bool wakeScript = ScriptTickQuiescent && (!IsTickActive || ScriptTickReadsPosition);
                bool wakeInv = HasTickQuiescentInventory && (!IsTickActive || InvTickReadsPosition);
                if (wakeScript || wakeInv)
                    World.ZScriptRuntime?.WakeEntityTickQuiescence(this, wakeForTick: false, wakeScript: wakeScript, wakeInv: wakeInv);
            }
            if (!isCurrentWheel && m_master != null && m_master.Id == m_masterId &&
                !m_master.IsDisposed && m_master.ScriptTickQuiescent && m_master.ScriptTickReadsPosition)
            {
                World.ZScriptRuntime?.WakeEntityTickQuiescence(m_master, wakeForTick: true, wakeScript: true, wakeInv: false);
            }
            if (!isCurrentWheel && ScriptTickQuiescentWatcher is { } watcher)
            {
                if (watcher.IsDisposed)
                {
                    ScriptTickQuiescentWatcher = null;
                }
                else if (watcher.ScriptTickQuiescent)
                {
                    ScriptTickQuiescentWatcher = null;
                    World.ZScriptRuntime?.WakeEntityTickQuiescence(watcher, wakeForTick: true, wakeScript: true, wakeInv: false);
                }
            }
            if (!IsTickActive)
            {
                if (isCurrentWheel)
                    return;
                if (IsInIdleLookSleep)
                    em.WakeFromIdleLookSleep(this);
                else if (TickWheelSlot >= 0)
                    em.WakeFromTickWheel(this);
                else
                    em.AddToActiveTickList(this);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTarget(Entity? entity)
    {
        bool changed = !ReferenceEquals(m_target, entity);
        m_target = entity;
        m_targetId = entity == null ? 0 : entity.Id;
        if (entity != null)
        {
            if (changed)
            {
                if (HasQuiescentScriptInventory)
                    World?.ZScriptRuntime?.WakeEntityScriptInventory(this);
                if (ScriptTickQuiescent || HasTickQuiescentInventory)
                    World?.ZScriptRuntime?.WakeEntityTickQuiescence(this);
            }
            if (Flags.Float() || IsInIdleLookSleep)
                WakeForTick();
        }
        else if (changed)
        {
            ScriptTickProbeCooldown = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTracer(Entity? entity)
    {
        m_tracer = entity;
        m_tracerId = entity == null ? 0 : entity.Id;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetOnEntity(Entity? entity)
    {
        HadOnEntity = HadOnEntity || OnEntity() != null;
        m_onEntity = entity;
        m_onEntityId = entity == null ? 0 : entity.Id;
        if (entity != null || HadOnEntity)
            WakeForTick();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetOverEntity(Entity? entity)
    {
        m_overEntity = entity;
        m_overEntityId = entity == null ? 0 : entity.Id;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetOwner(Entity? entity)
    {
        m_owner = entity;
        m_ownerId = entity == null ? 0 : entity.Id;
    }

    private void UnlinkFromMasterChildren()
    {
        var oldMaster = m_master;
        if (oldMaster != null && oldMaster.Id == m_masterId)
        {
            if (MasterChildPrev != null)
                MasterChildPrev.MasterChildNext = MasterChildNext;
            else if (ReferenceEquals(oldMaster.MasterChildHead, this))
                oldMaster.MasterChildHead = MasterChildNext;

            if (MasterChildNext != null)
                MasterChildNext.MasterChildPrev = MasterChildPrev;
        }
        MasterChildPrev = null;
        MasterChildNext = null;
    }

    public void SetMaster(Entity? entity)
    {
        int newId = entity == null ? 0 : entity.Id;
        if (ReferenceEquals(m_master, entity) && m_masterId == newId)
            return;

        if (m_master != null && m_master.Id == m_masterId && !m_master.IsDisposed && m_master.ScriptTickQuiescent)
            World?.ZScriptRuntime?.WakeEntityTickQuiescence(m_master, wakeForTick: true, wakeScript: true, wakeInv: false);
        UnlinkFromMasterChildren();
        if (IsSleepingOnMaster)
            WakeForTick();

        m_master = entity;
        m_masterId = newId;

        if (entity != null && !ReferenceEquals(entity, this) && !entity.IsDisposed)
        {
            var head = entity.MasterChildHead;
            MasterChildNext = head;
            MasterChildPrev = null;
            if (head != null)
                head.MasterChildPrev = this;
            entity.MasterChildHead = this;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetLowestCeilingEntity(Entity entity)
    {
        LowestCeilingObject = entity;
        m_lowCeilEntityId = entity.Id;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHighestFloorEntity(Entity entity)
    {
        HighestFloorObject = entity;
        m_highFloorEntityId = entity.Id;
    }

    public double PitchTo(Entity entity) => Position.Pitch(entity.Position, Position.XY.Distance(entity.Position.XY));
    public double PitchTo(Vec3D start, Entity entity) => start.Pitch(entity.Position, Position.XY.Distance(entity.Position.XY));

    public EntityDefinition GetBloodDefinition()
    {
        if (Definition.DefinitionSet)
            return Definition.BloodDefinition;

        Definition.DefinitionSet = true;

        if (!string.IsNullOrEmpty(Definition.Properties.BloodType))
        {
            Definition.BloodDefinition = WorldStatic.EntityManager.DefinitionComposer.GetByNameOrDefault(Definition.Properties.BloodType);
            return Definition.BloodDefinition;
        }

        Definition.BloodDefinition = WorldStatic.EntityManager.DefinitionComposer.GetByNameOrDefault("BLOOD");
        return Definition.BloodDefinition;
    }

    /// <summary>
    /// Resets any interpolation tracking variables.
    /// </summary>
    /// <remarks>
    /// Intended to be used when we have some kind of movement which we do
    /// not want any interpolation with the previous spot being done in the
    /// renderer. An example of this would be going through a teleporter.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureAngleInterpolationCurrent()
    {
        if (World != null && LastInterpolationTick != World.Gametick)
        {
            PrevAngleRadians = AngleRadians;
            PrevPitchRadians = PitchRadians;
            PrevRollRadians = RollRadians;
            LastInterpolationTick = World.Gametick;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInterpolatedAngle(double angleRadians, bool interpolate)
    {
        if (Math.Abs(AngleRadians - angleRadians) <= 1e-12)
        {
            if (!interpolate)
                PrevAngleRadians = AngleRadians;
            return;
        }
        EnsureAngleInterpolationCurrent();
        AngleRadians = angleRadians;
        if (!interpolate)
            PrevAngleRadians = angleRadians;
        else if (AngleRadians != PrevAngleRadians)
            WakeForTick();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInterpolatedPitch(double pitchRadians, bool interpolate)
    {
        if (Math.Abs(PitchRadians - pitchRadians) <= 1e-12)
        {
            if (!interpolate)
                PrevPitchRadians = PitchRadians;
            return;
        }
        EnsureAngleInterpolationCurrent();
        PitchRadians = pitchRadians;
        if (!interpolate)
            PrevPitchRadians = pitchRadians;
        else if (PitchRadians != PrevPitchRadians)
            WakeForTick();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInterpolatedRoll(double rollRadians, bool interpolate)
    {
        if (Math.Abs(RollRadians - rollRadians) <= 1e-12)
        {
            if (!interpolate)
                PrevRollRadians = RollRadians;
            return;
        }
        EnsureAngleInterpolationCurrent();
        RollRadians = rollRadians;
        if (!interpolate)
            PrevRollRadians = RollRadians;
        else if (RollRadians != PrevRollRadians)
            WakeForTick();
    }

    public virtual void ResetInterpolation()
    {
        PrevPosition = Position;
        PrevAngleRadians = AngleRadians;
        PrevPitchRadians = PitchRadians;
        PrevRollRadians = RollRadians;
        if (World != null)
            LastInterpolationTick = World.Gametick;
    }

    /// <summary>
    /// Unlinks this entity from the world it is in, but not the entity
    /// list it belongs to.
    /// </summary>
    /// <remarks>
    /// When moving from position to position, we want to unlink from
    /// everything except the entity list (which should be unlinked from
    /// when the entity is fully removed from the world).
    /// </remarks>
    public void UnlinkFromWorld(bool unlinkBlockmapBlocks = true)
    {
        for (int i = IntersectSectors.Length - 1; i >= 0; i--)
        {
            IntersectSectors.Data[i].Node.Unlink();
            IntersectSectors.Data[i].Node = null!;
        }
        IntersectSectors.Clear();

        if (unlinkBlockmapBlocks)
            UnlinkBlockMapBlocks();

        if (RenderBlock != -1)
        {
            World.RenderBlockmap.RemoveRenderLink(this);
            RenderBlock = -1;
        }

        IntersectMidTexLines.Clear();
        BlockingBlockLineIndex = -1;
        ScriptBlockingLine = null;
        BlockingEntity = null;
        BlockingSectorPlane = null;
        BlockingSector3D = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBlockmapPhysicsEntity() =>
        (ZDoomFlags & ZDoomEntityFlags.NoInteraction) == 0 &&
        ((Flags.Flags1 & (EntityFlags.SpecialFlag | EntityFlags.SolidFlag | EntityFlags.ShootableFlag)) != 0 ||
         (Flags.Flags2 & EntityFlags.TouchyFlag) != 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SyncBlockmapPhysicsState()
    {
        if (BlockRange.StartX == Constants.ClearBlock)
            return;

        bool wantPhysics = IsBlockmapPhysicsEntity();
        if (wantPhysics != InPhysicsBlockmap)
            World?.Blockmap.UpdatePhysicsLink(this, wantPhysics);
    }

    public void UnlinkBlockMapBlocks()
    {
        if (BlockRange.StartX == Constants.ClearBlock)
            return;

        bool wasInPhysics = InPhysicsBlockmap;
        InPhysicsBlockmap = false;

        for (var by = BlockRange.StartY; by <= BlockRange.EndY; by++)
        {
            for (var bx = BlockRange.StartX; bx <= BlockRange.EndX; bx++)
            {
                var blockIndex = by * World.Blockmap.Width + bx;
                ref var block = ref World.Blockmap.Entities[blockIndex];
                var data = block.EntityIndices;
                for (int index = block.EntityIndicesLength - 1; index >= 0; index--)
                {
                    if (data[index] == Index)
                    {
                        block.EntityIndicesLength--;
                        if (index < block.EntityIndicesLength)
                            Array.Copy(data, index + 1, data, index, block.EntityIndicesLength - index);
                        break;
                    }
                }

                if (wasInPhysics)
                {
                    var pdata = block.PhysicsEntities;
                    for (int index = block.PhysicsEntityIndicesLength - 1; index >= 0; index--)
                    {
                        if (ReferenceEquals(pdata[index], this))
                        {
                            block.PhysicsEntityIndicesLength--;
                            if (index < block.PhysicsEntityIndicesLength)
                                Array.Copy(pdata, index + 1, pdata, index, block.PhysicsEntityIndicesLength - index);
                            pdata[block.PhysicsEntityIndicesLength] = null!;
                            break;
                        }
                    }
                }
            }
        }

        BlockRange.StartX = Constants.ClearBlock;
    }

    public virtual void Tick()
    {
        if (IsDisposed)
            return;

        EnsureAngleInterpolationCurrent();
        Flags.ClearTeleported();

        if (!IsDisposed && Definition != null && Definition.HasScriptTickOverride && !ScriptTickQuiescent)
        {
            World.ZScriptRuntime?.TickEntity(this);
            if (!IsDisposed && TickingScriptInventoryCount > 0)
                World.ZScriptRuntime?.TickEntityInventory(this);
            return;
        }

        if (!IsDisposed && TickingScriptInventoryCount > 0)
        {
            World.ZScriptRuntime?.TickEntityInventory(this);
            if (IsDisposed)
                return;
        }

        if (ScriptTickQuiescent && ScriptTickSkipsSuperTick)
            return;

        TickBaseBehavior();
    }

    public void TickBaseFromScript()
    {
        if (IsDisposed)
            return;

        if (!IsPlayer && !TrySkipStationaryPhysics())
            World.PhysicsManager.Move(this);

        if (!IsDisposed)
            TickBaseBehavior();
    }

    private void TickBaseBehavior()
    {
        if (Flags.Dormant())
            return;

        if (FrozenTics > 0)
            FrozenTics--;

        if (Flags.BossSpawnShot() && ReactionTime > 0)
            ReactionTime--;

        var definition = Definition;
        bool hasNoStateMachine = definition != null &&
            definition.HasScriptTickOverride &&
            !definition.SpawnState.HasValue &&
            definition.States.Labels.Count == 0;
        if (!hasNoStateMachine)
            FrameState.TickEntity(this);

        if (IsDisposed)
            return;

        if (Flags.Stealth())
        {
            if (StealthVisible || Flags.Attacking())
            {
                Alpha += 2 / (float)Constants.TicksPerSecond;
                if (Alpha >= 1)
                {
                    Alpha = 1;
                    StealthVisible = false;
                }
            }
            else if (!IsDead())
            {
                Alpha -= 1.5f / (float)Constants.TicksPerSecond;
                if (Alpha < 0)
                    Alpha = 0;
            }
        }

        if (Flags.CountKill() && IsDeathStateFinished)
        {
            int checkCount = Properties.RespawnTicks ?? WorldStatic.RespawnTicks;
            if (checkCount == 0 || Flags.NoRespawn())
                return;

            MoveCount++;

            if (MoveCount < checkCount)
                return;

            if ((WorldStatic.World.LevelTime & 31) != 0)
                return;

            if (WorldStatic.Random.NextByte() > Properties.RespawnDice)
                return;

            Respawn = true;
        }

        RunDebugSanityChecks();
    }

    public bool AddHealth(int amount, int max)
    {
        if (IsDead())
            return false;

        if (amount < 0)
        {
            amount = max * -amount / 100;
            if (Health < amount)
            {
                Health = amount;
                return true;
            }
        }
        else if (Health < max)
        {
            Health = Math.Min(Health + amount, max);
            return true;
        }

        return false;
    }

    public void ForceGib() =>
        Damage(null, ForceGibDamage, false, DamageType.AlwaysApply);

    public void Kill(Entity? source) =>
        Damage(source, Health, false, DamageType.AlwaysApply);

    public void KillWithDamageType(Entity? source, string? customDamageType)
    {
        if (IsDisposed || IsDead())
            return;

        bool isExtreme = !string.IsNullOrEmpty(customDamageType) &&
            customDamageType.Equals("Extreme", StringComparison.OrdinalIgnoreCase);

        Health = isExtreme ? -Math.Max(1, Properties.Health) - 1 : 0;
        if (source != null && !source.IsDisposed)
        {
            var killer = source.Owner() ?? source;
            if (!killer.IsDisposed && !ReferenceEquals(killer, this))
                SetTarget(killer);
        }
        Height = Definition.Properties.Height / 4.0;
        ClosetFlags = ClosetFlags.None;
        Flags.ClearAttacking();
        StealthVisible = true;

        if (WorldStatic.MirrorCorpse && IsDead() && Flags.IsMonster() && !Flags.DontMirrorCorpse() && (World.SecondaryRandom.NextByte() & 1) != 0)
            Flags.FlipMirror();

        int stateIdx;
        bool gib = isExtreme;
        LastDeathDamageType = string.IsNullOrEmpty(customDamageType) ? null : customDamageType;
        if (!string.IsNullOrEmpty(customDamageType))
        {
            if (isExtreme && Definition.XDeathState.HasValue)
                stateIdx = Definition.XDeathState.Value;
            else if (Definition.States.Labels.TryGetValue($"Death.{customDamageType}", out int typedIdx))
                stateIdx = typedIdx;
            else if (customDamageType.Equals("Ice", StringComparison.OrdinalIgnoreCase) &&
                     Definition.States.Labels.TryGetValue("Ice", out int iceIdx))
                stateIdx = iceIdx;
            else
                stateIdx = Definition.DeathState ?? 0;
        }
        else
        {
            stateIdx = Definition.DeathState ?? 0;
        }

        if (!IsDisposed)
            SetDeath(source, DamageType.AlwaysApply, gib);

        if (!IsDisposed)
        {
            FrameState.SetFrameIndex(this, stateIdx);
            if (!IsDisposed)
                SetDeathRandomizeTicks();
        }
    }

    private void KillInternal(Entity? source, DamageType damageType, string? customDamageType = null)
    {
        if (Health > 0)
            Health = 0;

        // Match GZDoom AActor::Die (p_interaction.cpp): point target at the killer before Die/Death states
        // so dying monsters' A_GiveToTarget (e.g. infighting fatalities) credit the actual killer even when Threshold > 0.
        if (source != null && !source.IsDisposed)
        {
            var killer = source.Owner() ?? source;
            if (!killer.IsDisposed && !ReferenceEquals(killer, this))
                SetTarget(killer);
        }

        if (!IsDisposed && Definition.HasScriptDie && World?.ZScriptRuntime != null)
        {
            var dmgSrc = source != null && !source.IsDisposed ? (source.Owner() ?? source) : null;
            if (World.ZScriptRuntime.TryInvokeDie(this, dmgSrc, source, 0, customDamageType))
                return;
        }

        ExecuteNativeDie(source, damageType, customDamageType);
    }

    public void ExecuteNativeDie(Entity? source, DamageType damageType, string? customDamageType = null)
    {
        if (IsDisposed)
            return;

        if (Health > 0)
            Health = 0;

        if (source != null && !source.IsDisposed)
        {
            var killer = source.Owner() ?? source;
            if (!killer.IsDisposed && !ReferenceEquals(killer, this))
                SetTarget(killer);
        }

        bool gib = Health < -(Properties.GibHealth > 0 ? Properties.GibHealth : GetSpawnHealth());
        if (source != null)
        {
            if ((source.ZDoomFlags & ZDoomEntityFlags.ExtremeDeath) != 0)
                gib = true;
            else if ((source.ZDoomFlags & ZDoomEntityFlags.NoExtremeDeath) != 0)
                gib = false;
        }
        Height = Definition.Properties.DeathHeight ?? (Definition.Properties.Height / 4.0);
        ClosetFlags = ClosetFlags.None;
        Flags.ClearAttacking();
        StealthVisible = true;

        if (WorldStatic.MirrorCorpse && IsDead() && Flags.IsMonster() && !Flags.DontMirrorCorpse() && (World.SecondaryRandom.NextByte() & 1) != 0)
            Flags.FlipMirror();

        LastDeathDamageType = string.IsNullOrEmpty(customDamageType) ? null : customDamageType;
        if (!string.IsNullOrEmpty(customDamageType))
        {
            if (gib && Definition.States.Labels.TryGetValue($"XDeath.{customDamageType}", out int xTypedIdx))
            {
                SetCustomDeathState(source, damageType, xTypedIdx, gib: true);
                return;
            }
            if (Definition.States.Labels.TryGetValue($"Death.{customDamageType}", out int typedIdx))
            {
                SetCustomDeathState(source, damageType, typedIdx, gib: false);
                return;
            }
            if (customDamageType.Equals("Ice", StringComparison.OrdinalIgnoreCase) &&
                (ZDoomFlags & ZDoomEntityFlags.NoIceDeath) == 0 &&
                Definition.States.Labels.TryGetValue("Ice", out int iceIdx))
            {
                SetCustomDeathState(source, damageType, iceIdx, gib: false);
                return;
            }
        }

        if (gib && Definition.XDeathState != null)
            SetXDeathState(source, damageType);
        else
            SetDeathState(source, damageType);
    }

    private void SetCustomDeathState(Entity? source, DamageType damageType, int stateIdx, bool gib)
    {
        if (!IsDisposed)
            SetDeath(source, damageType, gib);
        if (!IsDisposed)
        {
            FrameState.SetFrameIndex(this, stateIdx);
            if (!IsDisposed)
                SetDeathRandomizeTicks();
        }
    }

    public void SetSpawnState()
    {
        if (!IsDisposed && Definition.SpawnState != null)
            FrameState.SetFrameIndex(this, Definition.SpawnState.Value);
    }

    public void SetIdleState()
    {
        if (IsDisposed)
            return;
        if (Definition.States.Labels.TryGetValue("Idle", out int idleIdx))
            FrameState.SetFrameIndex(this, idleIdx);
        else
            SetSpawnState();
    }

    public void SetSeeState()
    {
        if (!IsDisposed && Definition.SeeState != null)
            FrameState.SetFrameIndex(this, Definition.SeeState.Value);
    }

    public void SetMissileState()
    {
        if (!IsDisposed && Definition.MissileState != null)
            FrameState.SetFrameIndex(this, Definition.MissileState.Value);
    }

    public void SetMeleeState()
    {
        if (!IsDisposed && Definition.MeleeState != null)
            FrameState.SetFrameIndex(this, Definition.MeleeState.Value);
    }

    public void SetDeathState(Entity? source, DamageType damageType)
    {
        if (IsDisposed)
            return;

        // Doom didn't check null death states
        var deathState = Definition.DeathState ?? 0;
        SetDeath(source, damageType, false);

        if (!IsDisposed)
            FrameState.SetFrameIndex(this, deathState);

        if (!IsDisposed)
            SetDeathRandomizeTicks();
    }

    public void SetXDeathState(Entity? source, DamageType damageType)
    {
        if (IsDisposed)
            return;

        SetDeath(source, damageType, true);

        if (!IsDisposed && Definition.XDeathState.HasValue)
            FrameState.SetFrameIndex(this, Definition.XDeathState.Value);

        if (!IsDisposed)
            SetDeathRandomizeTicks();
    }

    public void ExplodeMissileToState(int stateIdx)
    {
        if (IsDisposed)
            return;

        SetDeath(null, DamageType.Normal, false);

        if (!IsDisposed)
            FrameState.SetFrameIndex(this, stateIdx);

        if (!IsDisposed)
            SetDeathRandomizeTicks();
    }

    private void SetDeathRandomizeTicks()
    {
        if (FrameState.CurrentTick == -1)
            return;

        if (Flags.Missile())
        {
            if (Flags.RandomizeProjectile())
                SetRandomizeTicks();
            if (FrameState.CurrentTick < 1)
                FrameState.SetTics(1);
            return;
        }

        SetRandomizeTicks();
        if (FrameState.CurrentTick < 1)
            FrameState.SetTics(1);
    }

    public bool SetCrushState()
    {
        // Check if there is a Crush state, otherwise default to GenericCrush
        if (FrameState.SetState(this, Definition, Constants.FrameStates.Crush, warn: false) ||
            FrameState.SetState(this, Definition, Constants.FrameStates.GenericCrush, warn: false))
        {
            if (IsDisposed)
                return true;

            HasCrashed = true;
            Flags.SetDontGib();
            Flags.ClearSolid();
            Flags.ClearShootable();
            SyncBlockmapPhysicsState();
            Height = 0.0;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasPendingCorpseCrash() =>
        Flags.Corpse() &&
        !HasCrashed &&
        !IsIceCorpse &&
        (!Flags.Missile() || Flags.NoClip()) &&
        !Flags.NoGravity() &&
        (Definition.CrashState.HasValue || Definition.XCrashState.HasValue || Definition.HasTypedCrashStates);

    public bool TryEnterCorpseCrash()
    {
        int? crashState = null;
        if (!string.IsNullOrEmpty(LastDeathDamageType) && Definition.HasTypedCrashStates)
        {
            if (WasExtremeDeath && Definition.States.Labels.TryGetValue($"XCrash.{LastDeathDamageType}", out int xTypedIdx))
                crashState = xTypedIdx;
            else if (Definition.States.Labels.TryGetValue($"Crash.{LastDeathDamageType}", out int typedIdx))
                crashState = typedIdx;
        }

        if (!crashState.HasValue && WasExtremeDeath && Definition.XCrashState.HasValue)
            crashState = Definition.XCrashState.Value;
        else if (!crashState.HasValue && Definition.CrashState.HasValue)
            crashState = Definition.CrashState.Value;

        HasCrashed = true;
        if (!crashState.HasValue)
            return false;

        FrameState.SetFrameIndex(this, crashState.Value);
        return true;
    }

    public virtual void SetRaiseState(bool restoreFlags = true)
    {
        if (IsDisposed || Definition.RaiseState == null)
            return;

        FrameState.SetFrameIndex(this, Definition.RaiseState.Value);
        if (IsDisposed)
            return;

        int raiseHealth = GetSkillScaledSpawnHealth();
        Health = raiseHealth > 0 ? raiseHealth : Definition.Properties.Health;
        ScriptSpawnHealthOverride = raiseHealth != Definition.Properties.Health ? raiseHealth : 0;
        ReactionTime = World.SkillDefinition.InstantReaction && (Flags.IsMonster() || Flags.CountKill())
            ? 0
            : Properties.ReactionTime;
        Height = Definition.Properties.Height;
        HasCrashed = false;
        IsIceCorpse = false;
        WasExtremeDeath = false;
        LastDeathDamageType = null;
        Flags.ClearCrushGiblets();
        if (restoreFlags)
        {
            Flags = Definition.Flags;
            DontCorpse = Definition.DontCorpse;
            BossDeath = Definition.BossDeath;
            NoExplodeFloor = Definition.NoExplodeFloor;
            BounceOnCeilings = Definition.BounceOnCeilings;
            UseBounceState = Definition.UseBounceState;
            CeilingHugger = Definition.CeilingHugger;
            FloorHugger = Definition.FloorHugger;
        }
        World?.EntityManager.DeQueueCorpse(this);
        SyncBlockmapPhysicsState();
        if (HasQuiescentScriptInventory)
            World?.ZScriptRuntime?.WakeEntityScriptInventory(this);
        World?.ZScriptRuntime?.Events.OnWorldThingRevived(this);
    }

    public void SetHealState()
    {
        if (!IsDisposed)
            FrameState.SetState(this, Definition, Constants.FrameStates.Heal);
    }

    public void PlaySeeSound(SoundContext ctx = default)
    {
        if (IsDisposed || Definition == null || Definition.Properties.SeeSound.Length == 0)
            return;

        Attenuation attenuation = (Flags.FullVolSee() || Flags.Boss()) ? Attenuation.None : Attenuation.Default;
        WorldStatic.SoundManager.CreateSoundOn(this, Definition.Properties.SeeSound,
            new SoundParams(this, attenuation: attenuation, type: SoundType.See, context: ctx));
    }

    public void PlayDeathSound()
    {
        if (IsDisposed || Definition == null || Definition.Properties.DeathSound.Length == 0)
            return;

        Attenuation attenuation = (Flags.FullVolDeath() || Flags.Boss()) ? Attenuation.None : Attenuation.Default;
        // Missiles play DeathSound on CHAN_VOICE (matching GZDoom P_ExplodeMissile) so impact/explosion
        // sounds never cut off the projectile's launch SeeSound playing on CHAN_BODY (Default).
        SoundChannel channel = Flags.Missile() ? SoundChannel.Voice : SoundChannel.Default;
        WorldStatic.SoundManager.CreateSoundOn(this, Definition.Properties.DeathSound,
            new SoundParams(this, attenuation: attenuation, channel: channel));
    }

    public void PlayAttackSound()
    {
        if (Properties.AttackSound.Length > 0)
            WorldStatic.SoundManager.CreateSoundOn(this, Definition.Properties.AttackSound, new SoundParams(this));
    }

    public void PlayActiveSound()
    {
        if (Properties.ActiveSound.Length > 0)
            WorldStatic.SoundManager.CreateSoundOn(this, Definition.Properties.ActiveSound,
                new SoundParams(this, type: SoundType.Active));
    }

    public string GetSpeciesName()
    {
        if (!string.IsNullOrEmpty(ScriptSpecies))
            return ScriptSpecies;

        if (IsDisposed || Definition == null)
            return string.Empty;

        if (!string.IsNullOrEmpty(Definition.Properties.Species))
            return Definition.Properties.Species;

        if (Definition.MonsterSpeciesDefinition != null)
            return Definition.MonsterSpeciesDefinition.Name;

        // In decorate the lowest class that is a monster is the definition of the species
        EntityDefinition speciesDef = Definition;
        for (int i = 0; i < Definition.ParentClassNames.Count; i++)
        {
            var def = WorldStatic.EntityManager.DefinitionComposer.GetByExactName(Definition.ParentClassNames[i]);
            if (def == null || !def.Flags.IsMonster())
                continue;

            speciesDef = def;
            break;
        }

        Definition.MonsterSpeciesDefinition = speciesDef;
        return speciesDef.Name;
    }

    public bool CannotHarmSameSpecies()
    {
        if ((ZDoomFlags & ZDoomEntityFlags.DontHarmSpecies) != 0)
            return true;

        sbyte cached = Definition.SameSpeciesBlockedMeleeState;
        if (cached != 0)
            return cached > 0;

        bool result = ComputeHasSameSpeciesBlockedMelee(Definition);
        Definition.SameSpeciesBlockedMeleeState = result ? (sbyte)1 : (sbyte)-1;
        return result;
    }

    private static bool ComputeHasSameSpeciesBlockedMelee(EntityDefinition def)
    {
        if (!def.Flags.IsMonster() || def.Flags.DoHarmSpecies() || !def.MeleeState.HasValue)
            return false;

        if (WorldStatic.EntityManager == null || WorldStatic.Frames == null)
            return false;

        var frames = WorldStatic.Frames;
        var composer = WorldStatic.EntityManager.DefinitionComposer;
        int frameCount = frames.Count;

        // Walk Melee state: classify as same-species-blocked only if Melee attacks exclusively via
        // projectiles that cannot damage same-species (no direct melee/hitscan/splash/ZScript actions).
        bool hasBlockedMeleeProjectile = false;
        HashSet<int>? visited = null;
        int idx = def.MeleeState.Value;
        int steps = 0;
        while (idx >= 0 && idx < frameCount && steps < 64)
        {
            if (visited != null && !visited.Add(idx))
                break;

            var frame = frames[idx];
            if (frame.IsNullFrame)
                break;

            if (frame.ScriptAction != null)
                return false;

            if (frame.ActionFunction != null)
            {
                if (EntityActionFunctions.IsChaseOrLookAction(frame.ActionFunction))
                    break;

                if (EntityActionFunctions.IsDirectMeleeOrSameSpeciesDamageAction(frame.ActionFunction))
                    return false;

                if (EntityActionFunctions.IsCustomMissileAction(frame.ActionFunction) && frame.Args.Count > 0)
                {
                    var projDef = frame.Args.GetCachedEntityDefinition(0, composer);
                    if (projDef != null && projDef.Flags.Missile())
                    {
                        bool hasDamage = projDef.Properties.Damage.Value > 0 ||
                            !string.IsNullOrEmpty(projDef.DamageExpression) ||
                            projDef.ScriptDamageFunction != null;
                        bool canSplash = projDef.HasExplodeState &&
                            (!def.Flags.NoRadiusDmg() || projDef.Flags.ForceRadiusDmg() || (projDef.ZDoomFlags & ZDoomEntityFlags.ForceRadiusDmg) != 0);

                        if ((projDef.ZDoomFlags & (ZDoomEntityFlags.DontHarmSpecies | ZDoomEntityFlags.DontHarmClass)) != 0)
                        {
                            if (hasDamage)
                                hasBlockedMeleeProjectile = true;
                        }
                        else if (canSplash || projDef.Flags.DoHarmSpecies())
                        {
                            return false;
                        }
                        else if (hasDamage)
                        {
                            hasBlockedMeleeProjectile = true;
                        }
                    }
                }
            }

            if (frame.BranchType is Resources.Definitions.Decorate.States.ActorStateBranch.Stop or
                Resources.Definitions.Decorate.States.ActorStateBranch.Fail or
                Resources.Definitions.Decorate.States.ActorStateBranch.Wait)
                break;

            int next = frame.NextFrameIndex;
            if (next == idx || next == def.SeeState || next == def.SpawnState)
                break;

            visited ??= [idx];
            idx = next;
            steps++;
        }

        if (!hasBlockedMeleeProjectile)
            return false;

        // Also check Missile state (if any): if the monster has a ranged hitscan/splash/DoHarmSpecies
        // attack that can damage same species, keep normal infighting enabled.
        if (def.MissileState.HasValue)
        {
            visited?.Clear();
            idx = def.MissileState.Value;
            steps = 0;
            while (idx >= 0 && idx < frameCount && steps < 96)
            {
                if (visited != null && !visited.Add(idx))
                    break;

                var frame = frames[idx];
                if (frame.IsNullFrame)
                    break;

                if (frame.ScriptAction != null)
                    return false;

                if (frame.ActionFunction != null)
                {
                    if (EntityActionFunctions.IsChaseOrLookAction(frame.ActionFunction))
                        break;

                    if (EntityActionFunctions.IsRangedSameSpeciesDamageAction(frame.ActionFunction))
                        return false;

                    if (EntityActionFunctions.IsCustomMissileAction(frame.ActionFunction) && frame.Args.Count > 0)
                    {
                        var projDef = frame.Args.GetCachedEntityDefinition(0, composer);
                        if (projDef != null && projDef.Flags.Missile())
                        {
                            bool blockedByFlag = (projDef.ZDoomFlags & (ZDoomEntityFlags.DontHarmSpecies | ZDoomEntityFlags.DontHarmClass)) != 0;
                            bool canSplash = projDef.HasExplodeState &&
                                (!def.Flags.NoRadiusDmg() || projDef.Flags.ForceRadiusDmg() || (projDef.ZDoomFlags & ZDoomEntityFlags.ForceRadiusDmg) != 0);
                            if (!blockedByFlag && (canSplash || projDef.Flags.DoHarmSpecies()))
                                return false;
                        }
                    }
                }

                if (frame.BranchType is Resources.Definitions.Decorate.States.ActorStateBranch.Stop or
                    Resources.Definitions.Decorate.States.ActorStateBranch.Fail or
                    Resources.Definitions.Decorate.States.ActorStateBranch.Wait)
                    break;

                int next = frame.NextFrameIndex;
                if (next == idx || next == def.SeeState || next == def.SpawnState)
                    break;

                visited ??= [idx];
                idx = next;
                steps++;
            }
        }

        return true;
    }

    public virtual bool CanDamage(Entity source, DamageType damageType)
    {
        Entity damageSource = source.Owner() ?? source;
        if (damageSource.IsPlayer)
            return true;

        if (IsDisposed || damageSource.IsDisposed)
            return true;

        if (WorldStatic.World.IsTotalInfighting)
            return true;

        if (damageType == DamageType.AlwaysApply)
            return true;

        if (Properties.ProjectileGroup.HasValue)
            return !ProjectileGroupEquals(Properties.ProjectileGroup, damageSource.Properties.ProjectileGroup);

        var combinedZDoomFlags = source.ZDoomFlags | damageSource.ZDoomFlags;
        if ((combinedZDoomFlags & ZDoomEntityFlags.DontHarmClass) != 0 &&
            Definition.Name.EqualsIgnoreCase(damageSource.Definition.Name))
            return false;

        if ((combinedZDoomFlags & ZDoomEntityFlags.DontHarmSpecies) != 0 &&
            GetSpeciesName().EqualsIgnoreCase(damageSource.GetSpeciesName()))
            return false;

        if (GetSpeciesName().EqualsIgnoreCase(damageSource.GetSpeciesName()) && !Flags.DoHarmSpecies())
            return false;

        return true;
    }

    public bool CanApplyRadiusExplosionDamage(Entity source) =>
        !Properties.SplashGroup.HasValue || !Properties.SplashGroup.NullableEquals(source.Properties.SplashGroup);

    private static bool ProjectileGroupEquals(int? thisGroup, int? otherGroup)
    {
        if (thisGroup < 0)
            return false;

        return thisGroup.NullableEquals(otherGroup);
    }

    public virtual bool Damage(Entity? source, int damage, bool setPainState, DamageType damageType, DamageEntityOptions options = DamageEntityOptions.Default, string? customDamageType = null)
    {
        bool forced = (options & DamageEntityOptions.Forced) != 0;
        if (IsDisposed || damage <= 0 || (!forced && (Flags.Invulnerable() || ScriptNoDamage)))
            return false;

        // Match GZDoom DamageMobj (p_interaction.cpp): already-dead actors (Health <= 0) do not re-enter
        // Death/Pain states when hit again by secondary hitboxes, splash damage, or multi-pellet weapons.
        if (Health <= 0)
        {
            if (IsIceCorpse && !(customDamageType != null && customDamageType.Equals("Ice", StringComparison.OrdinalIgnoreCase)))
            {
                FrameState.SetTics(1);
                Velocity = Vec3D.Zero;
            }
            return false;
        }
        int painThreshold = ScriptPainThresholdOverride >= 0 ? ScriptPainThresholdOverride : Properties.PainThreshold;
        if (ScriptNoPain || (options & DamageEntityOptions.NoPain) != 0 || (painThreshold > 0 && damage < painThreshold))
            setPainState = false;

        Entity? damageSource = source;
        bool canRetaliate = false;
        bool willRetaliate = false;
        if (source != null)
        {
            damageSource = source.Owner();
            if (damageSource == null && (options & DamageEntityOptions.IgnoreNullDamageSource) == 0)
                damageSource = source;

            if (!forced && !CanDamage(source, damageType))
                return false;

            if (damageSource != null)
            {
                canRetaliate = CanRetaliateFrom(source, damageSource);
                willRetaliate = canRetaliate && damageSource != Target();
                if (willRetaliate && !damageSource.Flags.NoTarget() && !IsFriend(damageSource))
                    SetTarget(damageSource);
            }
        }

        if (damage == ForceGibDamage)
        {
            // Smooth Doom 21 has A_JumpIfHealthBelow that relies on instant kill sectors setting health very negative
            Health = -10000;
        }
        else if (damage == KillDamage)
        {
            Health = 0;
        }
        else
        {
            Health -= damage;
        }

        if (Flags.Stealth())
            StealthVisible = true;

        ReactionTime = 0;

        if (Health <= 0)
        {
            KillInternal(source, damageType, customDamageType);
            return true;
        }
        else if (setPainState && !Flags.Skullfly())
        {
            int? painIdx = null;
            if (!string.IsNullOrEmpty(customDamageType) &&
                Definition.States.Labels.TryGetValue($"Pain.{customDamageType}", out int typedPainIdx))
                painIdx = typedPainIdx;
            else
                painIdx = Definition.PainState;

            if (painIdx.HasValue)
            {
                Flags.SetJustHit();
                FrameState.SetFrameIndex(this, painIdx.Value);
            }
        }

        // Entering the Pain state can destroy/dispose this entity synchronously (e.g. 0-tic Stop,
        // A_Explode chain-kill, or A_Remove in DECORATE hitbox actors), which frees it and nulls Definition.
        if (IsDisposed)
            return true;

        // Skullfly is not turned off here as the original game did not do this
        if (Flags.Skullfly())
            Velocity = Vec3D.Zero;

        if (damageSource != null && canRetaliate && !Flags.QuickToRetaliate())
            Threshold = Properties.DefThreshold;
        if (damageSource != null && willRetaliate)
        {
            if (Definition.SeeState != null && Definition.SpawnState != null && FrameState.FrameIndex == Definition.SpawnState.Value)
                SetSeeState();
        }

        return true;
    }

    public void SetRandomizeTicks(int opAnd = 3) =>
        FrameState.SetTics(FrameState.CurrentTick - (WorldStatic.Random.NextByte() & opAnd));

    protected static bool IsWeapon(EntityDefinition definition) => definition.IsType(Inventory.WeaponClassName);
    protected static bool IsAmmo(EntityDefinition definition) => definition.IsType(Inventory.AmmoClassName);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCrushing() => LowestCeilingZ - HighestFloorZ < Height;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CheckOnGround() => OnGround = HighestFloorZ >= Position.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsFriend(Entity entity) => Flags.Friendly() && entity.Flags.Friendly();

    public bool CanCollideWithEntity(Entity other)
    {
        if (this == other || Owner() == other || other.Flags.NoClip() || Flags.ThruActors() || other.Flags.ThruActors())
            return false;

        if (m_lastReflectDefId >= 0 && Flags.Missile() && ShouldIgnoreReflectiveSibling(other, World.Gametick))
            return false;

        if (((ZDoomFlags & ZDoomEntityFlags.ThruGhost) != 0 && (other.ZDoomFlags & ZDoomEntityFlags.Ghost) != 0) ||
            ((other.ZDoomFlags & ZDoomEntityFlags.ThruGhost) != 0 && (ZDoomFlags & ZDoomEntityFlags.Ghost) != 0))
            return false;

        if (((ZDoomFlags & ZDoomEntityFlags.ThruSpecies) != 0 || (other.ZDoomFlags & ZDoomEntityFlags.ThruSpecies) != 0) &&
            GetSpeciesName().EqualsIgnoreCase(other.GetSpeciesName()))
            return false;

        if (Flags.Missile() && (ZDoomFlags & ZDoomEntityFlags.MThruSpecies) != 0)
        {
            var owner = Owner();
            if (owner != null && owner.GetSpeciesName().EqualsIgnoreCase(other.GetSpeciesName()))
                return false;
        }

        return true;
    }

    public bool CanBlockEntity(Entity other)
    {
        if (Flags.Ripper() || !CanCollideWithEntity(other))
            return false;

        return Flags.Missile() ? other.Flags.Shootable() || other.Flags.Solid() :
            other.Flags.Solid();
    }

    /// <summary>
    /// Matches GZDoom AActor::IsZeroDamage(): true when the actor has no damage value,
    /// no exact/expression DECORATE damage, and no ZScript damage function.
    /// Zero-damage vertical missiles (such as Brutal Doom's DetectFloorCrater / DetectCeilCrater)
    /// must pass straight up/down through actors without detonating in mid-air.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsZeroDamage()
    {
        if (ScriptDamageOverride >= 0)
            return ScriptDamageOverride == 0;
        return Properties.Damage.Value == 0 &&
               !Properties.Damage.Exact &&
               Definition.ScriptDamageFunction == null &&
               string.IsNullOrEmpty(Definition.DamageExpression);
    }

    public bool CanRipEntity(Entity other) =>
        other.Flags.Shootable() && CanCollideWithEntity(other);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetMaxStepHeight()
    {
        if (Flags.Missile())
            return Flags.StepMissile() ? Properties.MaxStepHeight : 0.0;

        return Properties.MaxStepHeight;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ShouldApplyGravity()
    {
        return
            !Flags.NoGravity() &
            !CeilingHugger &
            !FloorHugger &
            !(WaterSubmersionLevel >= SubmersionLevel.MoreThanHalf & HasMovementZ) &
            !OnGround;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ShouldApplyFriction()
    {
        // Need to apply friction for player fly
        return
            !Flags.NoFriction() &&
            !Flags.Missile() &&
            !Flags.Skullfly() &&
            (OnGround || Flags.Fly() || WaterSubmersionLevel > SubmersionLevel.None);
    }

    /// <summary>
    /// Validates ClippedWithEntity. Iterates through the intersecting entities in the sector.
    /// </summary>
    public bool IsClippedWithEntity()
    {
        if (!Flags.Solid())
            return false;

        DynamicArray<Entity> entities = WorldStatic.DataCache.GetEntityList();
        WorldStatic.World.BlockmapTraverser.GetSolidEntityIntersections2D(this, entities);
        for (int i = entities.Length - 1; i >= 0; i--)
        {
            if (entities[i].OverlapsZ(this))
            {
                WorldStatic.DataCache.FreeEntityList(entities);
                return true;
            }
        }

        WorldStatic.DataCache.FreeEntityList(entities);
        return false;
    }

    const int DropOffFlags = EntityFlags.FloatFlag | EntityFlags.DropOffFlag;

    public bool CheckDropOff(TryMoveData tryMove)
    {
        bool forceNoDropOff = (ZDoomFlags & ZDoomEntityFlags.NoDropoff) != 0;
        if (forceNoDropOff ||
            (((Flags.Flags1 & DropOffFlags) == 0) &&
             !(WorldStatic.AllowItemDropoff && !IsBoomSentient) &&
             ((IsBoomSentient && Flags.MonsterMove()) || !Flags.IgnoreDropOff())))
        {
            var maxStepHeight = GetMaxStepHeight();
            var dropOffZ = tryMove.DropOffZ;
            // Walking on things test
            Entity? highestWalk = null;
            for (int i = tryMove.IntersectEntities2D.Length - 1; i >= 0; i--)
                highestWalk = GetHighestWalkEntity(tryMove, highestWalk, tryMove.IntersectEntities2D.Data[i], maxStepHeight, ref dropOffZ);

            for (int i = tryMove.IntersectMidTexLines.Length - 1; i >= 0; i--)
                highestWalk = GetHighestWalkEntity(tryMove, highestWalk, World.Lines[tryMove.IntersectMidTexLines.Data[i]].GetMidTexEntity(World), maxStepHeight, ref dropOffZ);

            if (WorldStatic.Sector3D)
            {
                // TODO this could be removed if the move crossed lines.
                WorldStatic.CheckCounter++;
                for (int i = tryMove.IntersectSectors.Length - 1; i >= 0; i--)
                    highestWalk = GetHighestWalkEntitySector3D(tryMove, maxStepHeight, highestWalk, tryMove.IntersectSectors.Data[i], ref dropOffZ);

                if (tryMove.Subsector != null)
                    highestWalk = GetHighestWalkEntitySector3D(tryMove, maxStepHeight, highestWalk, tryMove.Subsector.Sector, ref dropOffZ);

                if (tryMove.HasDropOff3D)
                    dropOffZ = tryMove.DropOffZ_3D;
            }

            tryMove.DropOffZ = dropOffZ;
            if (highestWalk != null && !highestWalk.Flags.ActLikeBridge() &&
                highestWalk.Position.Z + highestWalk.Height > tryMove.DropOffZ &&
                highestWalk.Position.Z + highestWalk.Height <= Position.Z)
                return false;

            // Entities can walk over the edge of another entity unlike normal sector lines.
            // Check drop off from the entity they are on.
            var onEntity = highestWalk ?? OnEntity();
            if (onEntity != null && onEntity.Flags.ActLikeBridge())
                return onEntity.Position.Z + onEntity.Height - dropOffZ <= maxStepHeight;

            return tryMove.HighestFloorZ - dropOffZ <= maxStepHeight;
        }

        return true;
    }

    private Entity? GetHighestWalkEntitySector3D(TryMoveData tryMove, double maxStepHeight, Entity? highestWalk, Sector sector, ref double dropOffZ)
    {
        if (sector.CheckCount == WorldStatic.CheckCounter)
            return highestWalk;

        sector.CheckCount = WorldStatic.CheckCounter;
        for (int i = 0; i < sector.Sectors3D.Length; i++)
            highestWalk = GetHighestWalkEntity(tryMove, highestWalk, sector.Sectors3D[i].GetSectorEntity3D(), maxStepHeight, ref dropOffZ);

        return highestWalk;
    }

    private Entity? GetHighestWalkEntity(TryMoveData tryMove, Entity? highestWalk, Entity entity, double maxStepHeight, ref double dropOffZ)
    {
        var topZ = entity.Position.Z + entity.Height;

        if (CanBlockEntity(entity) && topZ >= dropOffZ)
        {
            // Ignore if can't step up / step down
            if ((topZ > Position.Z && topZ - Position.Z > maxStepHeight) || (topZ < Position.Z && Position.Z - topZ > maxStepHeight))
                return highestWalk;

            // ActLikeBridge takes precedence when z is equal
            if (topZ == dropOffZ)
            {
                if (highestWalk == null || !highestWalk.Flags.ActLikeBridge())
                    highestWalk = entity;
            }
            else
            {
                highestWalk = entity;
            }

            if (entity.Flags.ActLikeBridge())
                dropOffZ = topZ;
        }

        return highestWalk;
    }

    public virtual void Hit(in Vec3D velocity)
    {
        m_bouncedThisHit = false;

        if (Flags.Skullfly())
        {
            if (IsDead() || IsDisposed)
            {
                Flags.ClearSkullfly();
                return;
            }

            if (BlockingEntity != null)
            {
                int damage = WorldStatic.World is WorldBase wb ? wb.GetProjectileDamage(this) : Properties.Damage.Get(WorldStatic.Random);
                WorldStatic.World.DamageEntity(BlockingEntity, this, damage, DamageType.AlwaysApply, Thrust.Horizontal);
                // The charging monster may have died during the target's damage/death actions (e.g. barrel/explosion/script).
                if (IsDead() || IsDisposed)
                    return;
            }

            // Bounce off plane if it's the only thing blocking
            if (BlockingSectorPlane != null && BlockingBlockLineIndex == -1 && BlockingEntity == null)
            {
                Velocity = velocity;
                Velocity.Z = -velocity.Z;
            }
            else if (!IsDead())
            {
                Flags.ClearSkullfly();
                Velocity = Vec3D.Zero;
                SetSpawnState();
            }
        }
        else if (Flags.MbfBouncer())
        {
            if (BlockingSectorPlane != null)
            {
                Velocity.Z = -velocity.Z * GetBounceDecay();
                if (Math.Abs(Velocity.Z) <= GetMbfBouncerGravity(4))
                    Velocity.Z = 0;
            }

            if (!Flags.Missile() && BlockingBlockLineIndex != -1)
            {
                var bounceVelocity = MathHelper.BounceVelocity(velocity.XY, World.Blockmap.BlockLines[BlockingBlockLineIndex].Segment);
                Velocity.X = bounceVelocity.X;
                Velocity.Y = bounceVelocity.Y;
            }
        }
        else if (m_zdoomBounceActive && Flags.Missile())
        {
            HandleZDoomBounce(velocity);
        }
    }

    private const int ReflectSameDefGraceTicks = 6;

    public bool BouncedThisHit => m_bouncedThisHit;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearBouncedThisHit() => m_bouncedThisHit = false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsReflective() =>
        (ZDoomFlags & (ZDoomEntityFlags.Reflective | ZDoomEntityFlags.MirrorReflect | ZDoomEntityFlags.AimReflect)) != 0;

    public Entity ResolveReflectorOwner()
    {
        Entity current = this;
        for (int depth = 0; depth < 8; depth++)
        {
            var owner = current.Owner();
            if (owner == null || owner.IsDisposed || ReferenceEquals(owner, current))
                break;
            current = owner;
        }
        return current;
    }

    public void MarkReflectedBy(Entity reflector, Entity newOwner, int gametick)
    {
        m_bouncedThisHit = true;
        m_lastReflectTick = gametick;
        m_lastReflectDefId = reflector.Definition.Id;
        m_lastReflectOwnerId = ReferenceEquals(newOwner, reflector) ? -1 : newOwner.Id;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool WasReflectedBySameShieldGroup(Entity other)
    {
        if (m_lastReflectDefId < 0 || !other.IsReflective() || other.Definition.Id != m_lastReflectDefId)
            return false;

        if (m_lastReflectOwnerId >= 0)
        {
            var otherOwner = other.ResolveReflectorOwner();
            if (!ReferenceEquals(otherOwner, other) && otherOwner.Id != m_lastReflectOwnerId)
                return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ShouldIgnoreReflectiveSibling(Entity other, int gametick)
    {
        if (!WasReflectedBySameShieldGroup(other))
            return false;

        int elapsed = gametick - m_lastReflectTick;
        return (uint)elapsed <= ReflectSameDefGraceTicks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasZDoomBounceConfigured(DecorateBounceType bounceType, ZDoomEntityFlags zdoomFlags, bool bounceOnCeilings) =>
        bounceType != DecorateBounceType.None ||
        bounceOnCeilings ||
        (zdoomFlags & (ZDoomEntityFlags.BounceOnFloors | ZDoomEntityFlags.BounceOnWalls | ZDoomEntityFlags.BounceOnActors)) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RefreshZDoomBounceActive()
    {
        m_zdoomBounceActive = HasZDoomBounceConfigured(Properties.BounceType, ZDoomFlags, BounceOnCeilings);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DisableZDoomBounce()
    {
        m_zdoomBounceActive = false;
        m_bouncedThisHit = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasZDoomBounceAutoOff()
    {
        if (Properties.BounceAutoOff.HasValue)
            return Properties.BounceAutoOff.Value;

        return Properties.BounceType is DecorateBounceType.Doom or DecorateBounceType.DoomCompat
            or DecorateBounceType.Grenade or DecorateBounceType.Classic;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasExplicitBounceSurfaceFlags() =>
        BounceOnCeilings || (ZDoomFlags & (ZDoomEntityFlags.BounceOnFloors | ZDoomEntityFlags.BounceOnWalls)) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanBounceOnFloor() =>
        HasExplicitBounceSurfaceFlags()
            ? (ZDoomFlags & ZDoomEntityFlags.BounceOnFloors) != 0
            : Properties.BounceType != DecorateBounceType.None;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanBounceOnCeiling() =>
        HasExplicitBounceSurfaceFlags()
            ? BounceOnCeilings
            : Properties.BounceType != DecorateBounceType.None;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanBounceOnWall() =>
        HasExplicitBounceSurfaceFlags()
            ? (ZDoomFlags & ZDoomEntityFlags.BounceOnWalls) != 0
            : Properties.BounceType is not (DecorateBounceType.None or DecorateBounceType.Heretic or DecorateBounceType.HereticCompat);

    private void HandleZDoomBounce(in Vec3D velocity)
    {
        if (BlockingSectorPlane != null)
        {
            if (World.ArchiveCollection.TextureManager.IsSkyTexture(BlockingSectorPlane.TextureHandle))
                return;

            bool isFloorHit = BlockingSectorPlane.Facing == SectorPlaneFace.Floor ||
                (BlockingSectorPlane.Facing != SectorPlaneFace.Ceiling && velocity.Z <= 0);
            if (isFloorHit ? !CanBounceOnFloor() : !CanBounceOnCeiling())
                return;

            if (Definition.HasScriptSpecialBounceHit && World.ZScriptRuntime != null)
            {
                int sbh = World.ZScriptRuntime.InvokeSpecialBounceHit(this, null, null, BlockingSectorPlane, is3dFloor: BlockingSector3D != null);
                if (IsDisposed)
                    return;
                if (sbh == 1)
                {
                    m_bouncedThisHit = true;
                    return;
                }
                if (sbh == 0)
                    return;
            }

            if (Properties.BounceCount > 0 && --m_remainingBounces <= 0)
            {
                m_zdoomBounceActive = false;
                return;
            }

            double factor = Properties.BounceFactor;
            if (Properties.BounceType is DecorateBounceType.Heretic or DecorateBounceType.HereticCompat)
            {
                Velocity = new Vec3D(velocity.X, velocity.Y, -velocity.Z);
                m_zdoomBounceActive = false;
                return;
            }

            double newVelZ = -velocity.Z * factor;

            // GZDoom FloorBounceMissile: BOUNCE_AutoOff (DOOMBOUNCE / Grenade / Classic) stops bouncing
            // and enters Death immediately when a gravity-affected projectile's reflected upward velocity
            // drops below 3 map units/tic, preventing low-energy floor stall and infinite spin loops.
            if (isFloorHit && !Flags.NoGravity() && (newVelZ <= 0.0 || (HasZDoomBounceAutoOff() && newVelZ < 3.0)))
            {
                m_zdoomBounceActive = false;
                return;
            }

            Velocity = new Vec3D(velocity.X * factor, velocity.Y * factor, newVelZ);
            if (Velocity.X != 0 || Velocity.Y != 0)
                AngleRadians = Math.Atan2(Velocity.Y, Velocity.X);

            PlayBounceSound(isWall: false);
            TryEnterBounceState(isFloorHit ? "Floor" : "Ceiling");
            m_bouncedThisHit = true;
            return;
        }

        if (BlockingEntity != null)
        {
            var hitActor = BlockingEntity;
            if (Definition.HasScriptSpecialBounceHit && World.ZScriptRuntime != null)
            {
                int sbh = World.ZScriptRuntime.InvokeSpecialBounceHit(this, hitActor, null, null);
                if (IsDisposed)
                    return;
                if (sbh == 1)
                {
                    m_bouncedThisHit = true;
                    return;
                }
                if (sbh == 0)
                    return;
            }

            if ((ZDoomFlags & ZDoomEntityFlags.BounceOnActors) == 0)
                return;

            if (Properties.BounceCount > 0 && --m_remainingBounces <= 0)
            {
                m_zdoomBounceActive = false;
                return;
            }

            if ((ZDoomFlags & ZDoomEntityFlags.HitTarget) != 0)
                SetTarget(hitActor);
            if ((ZDoomFlags & ZDoomEntityFlags.HitMaster) != 0)
                SetMaster(hitActor);
            if ((ZDoomFlags & ZDoomEntityFlags.HitTracer) != 0)
                SetTracer(hitActor);

            double topSlack = Math.Max(4.0, Math.Abs(velocity.Z) + 1.0);
            bool onTop = (velocity.Z < 0 && Position.Z >= hitActor.Position.Z + hitActor.Height - topSlack) ||
                         (velocity.Z > 0 && Position.Z + Height <= hitActor.Position.Z + topSlack);

            if (!onTop)
            {
                double jitterDeg = (WorldStatic.Random.NextByte() % 16) - 8;
                double angle = hitActor.Position.Angle(Position) + jitterDeg * (Math.PI / 180.0);
                double speed = velocity.XY.Length() * Properties.WallBounceFactor;
                if (Math.Abs(speed) < 1e-6)
                    speed = 0.0;
                if (speed > 0.0)
                    AngleRadians = angle;
                Velocity = new Vec3D(speed * Math.Cos(angle), speed * Math.Sin(angle), velocity.Z);
                PlayBounceSound(isWall: true);
            }
            else
            {
                double factor = Properties.BounceFactor;
                double newVelZ = -velocity.Z * factor;
                Velocity = new Vec3D(velocity.X * factor, velocity.Y * factor, newVelZ);
                PlayBounceSound(isWall: false);
                if (!Flags.NoGravity() && HasZDoomBounceAutoOff() && newVelZ < 3.0)
                    m_zdoomBounceActive = false;
            }

            TryEnterActorBounceState(hitActor);
            m_bouncedThisHit = true;
            return;
        }

        if (BlockingBlockLineIndex != -1)
        {
            if (!CanBounceOnWall())
                return;

            if (Definition.HasScriptSpecialBounceHit && World.ZScriptRuntime != null)
            {
                int lineId = World.Blockmap.BlockLines[BlockingBlockLineIndex].LineId;
                var hitLine = (uint)lineId < (uint)World.Lines.Count ? World.Lines[lineId] : null;
                int sbh = World.ZScriptRuntime.InvokeSpecialBounceHit(this, null, hitLine, null);
                if (IsDisposed)
                    return;
                if (sbh == 1)
                {
                    m_bouncedThisHit = true;
                    return;
                }
                if (sbh == 0)
                    return;
            }

            if (Properties.BounceCount > 0 && --m_remainingBounces <= 0)
            {
                m_zdoomBounceActive = false;
                return;
            }

            var bounceVelocity = ReflectVelocityOffSegment(velocity.XY, World.Blockmap.BlockLines[BlockingBlockLineIndex].Segment);
            double wallFactor = Properties.WallBounceFactor;
            Velocity.X = bounceVelocity.X * wallFactor;
            Velocity.Y = bounceVelocity.Y * wallFactor;
            Velocity.Z = velocity.Z;
            if (Velocity.X != 0 || Velocity.Y != 0)
                AngleRadians = Math.Atan2(Velocity.Y, Velocity.X);

            PlayBounceSound(isWall: true);
            TryEnterBounceState("Wall");
            m_bouncedThisHit = true;
        }
    }

    private bool TryEnterActorBounceState(Entity hitActor)
    {
        if (IsDisposed || !UseBounceState)
            return false;

        if (hitActor.Flags.Shootable() && !hitActor.Flags.NoBlood() &&
            Definition.States.Labels.TryGetValue("Bounce.Actor.Creature", out int creatureState))
        {
            FrameState.SetFrameIndex(this, creatureState);
            return true;
        }

        return TryEnterBounceState("Actor");
    }

    private static Vec2D ReflectVelocityOffSegment(in Vec2D velocity, in Helion.Geometry.Segments.Seg2D segment)
    {
        double dx = segment.End.X - segment.Start.X;
        double dy = segment.End.Y - segment.Start.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-12)
            return -velocity;

        double invLen = 1.0 / Math.Sqrt(lenSq);
        double nx = -dy * invLen;
        double ny = dx * invLen;
        double dot = velocity.X * nx + velocity.Y * ny;
        if (Math.Abs(dot) < 1e-6)
            return -velocity;

        return new Vec2D(velocity.X - 2.0 * dot * nx, velocity.Y - 2.0 * dot * ny);
    }

    public bool TryEnterBounceState(string? surfaceLabel)
    {
        if (IsDisposed || !UseBounceState)
            return false;

        if (!string.IsNullOrEmpty(surfaceLabel) &&
            Definition.States.Labels.TryGetValue($"Bounce.{surfaceLabel}", out int surfaceState))
        {
            FrameState.SetFrameIndex(this, surfaceState);
            return true;
        }

        if (Definition.States.Labels.TryGetValue("Bounce", out int bounceState))
        {
            FrameState.SetFrameIndex(this, bounceState);
            return true;
        }

        return false;
    }

    public bool TryScriptBounceWall()
    {
        if (IsDisposed || !CanBounceOnWall())
            return false;

        Helion.Geometry.Segments.Seg2D seg;
        if (BlockingBlockLineIndex != -1 && (uint)BlockingBlockLineIndex < (uint)World.Blockmap.BlockLines.Length)
            seg = World.Blockmap.BlockLines[BlockingBlockLineIndex].Segment;
        else if (ScriptBlockingLine != null)
            seg = ScriptBlockingLine.Segment;
        else
            return false;

        if (Properties.BounceCount > 0 && --m_remainingBounces <= 0)
        {
            m_zdoomBounceActive = false;
            return false;
        }

        var bounceVelocity = ReflectVelocityOffSegment(Velocity.XY, seg);
        double wallFactor = Properties.WallBounceFactor;
        Velocity.X = bounceVelocity.X * wallFactor;
        Velocity.Y = bounceVelocity.Y * wallFactor;
        if (Velocity.X != 0 || Velocity.Y != 0)
            AngleRadians = Math.Atan2(Velocity.Y, Velocity.X);

        PlayBounceSound(isWall: true);
        TryEnterBounceState("Wall");
        WakeForTick();
        return true;
    }

    public bool TryScriptBouncePlane(SectorPlane? plane)
    {
        if (IsDisposed)
            return false;

        bool isFloor = plane != null ? plane.Facing == SectorPlaneFace.Floor : Velocity.Z <= 0;
        var checkPlane = plane ?? (isFloor ? HighestFloorSector.Floor : LowestCeilingSector.Ceiling);
        if (World.ArchiveCollection.TextureManager.IsSkyTexture(checkPlane.TextureHandle) &&
            (ZDoomFlags & ZDoomEntityFlags.SkyExplode) == 0)
        {
            World.EntityManager.Destroy(this);
            return false;
        }

        if ((isFloor ? !CanBounceOnFloor() : !CanBounceOnCeiling()) ||
            (Properties.BounceCount > 0 && --m_remainingBounces <= 0))
        {
            m_zdoomBounceActive = false;
            World.ExplodeScriptMissile(this, null, null, onSky: false);
            return false;
        }

        double factor = Properties.BounceFactor;
        if (Properties.BounceType is DecorateBounceType.Heretic or DecorateBounceType.HereticCompat)
        {
            Velocity = new Vec3D(Velocity.X, Velocity.Y, -Velocity.Z);
            m_zdoomBounceActive = false;
            PlayBounceSound(isWall: false);
            TryEnterBounceState(isFloor ? "Floor" : "Ceiling");
            WakeForTick();
            return true;
        }

        double newVelZ = -Velocity.Z * factor;
        if (isFloor && (newVelZ <= 0.0 || (!Flags.NoGravity() && HasZDoomBounceAutoOff() && newVelZ < 3.0)))
        {
            m_zdoomBounceActive = false;
            World.ExplodeScriptMissile(this, null, null, onSky: false);
            return false;
        }

        if (!isFloor && newVelZ >= 0.0)
        {
            m_zdoomBounceActive = false;
            World.ExplodeScriptMissile(this, null, null, onSky: false);
            return false;
        }

        Velocity = new Vec3D(Velocity.X * factor, Velocity.Y * factor, newVelZ);
        if (Velocity.X != 0 || Velocity.Y != 0)
            AngleRadians = Math.Atan2(Velocity.Y, Velocity.X);

        PlayBounceSound(isWall: false);
        TryEnterBounceState(isFloor ? "Floor" : "Ceiling");
        WakeForTick();
        return true;
    }

    private void PlayBounceSound(bool isWall)
    {
        string sound = isWall && Properties.WallBounceSound.Length > 0
            ? Properties.WallBounceSound
            : Properties.BounceSound;
        if (sound.Length > 0)
            WorldStatic.SoundManager.CreateSoundOn(this, sound, new SoundParams(this));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetMbfBouncerGravity(int factor)
    {
        return Properties.Mass * (World.Gravity * Properties.Gravity * Sector.Gravity * Gravity * factor / 256);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double GetBounceDecay()
    {
        if (Flags.NoGravity())
            return 1.0;

        if (Flags.Float())
        {
            if (Flags.Dropoff())
                return 0.85;
            return 0.7;
        }

        return 0.45;
    }

    public bool IsBlockedOnlyByFloorPlane() =>
        BlockingEntity == null &&
        BlockingBlockLineIndex == -1 &&
        BlockingSectorPlane != null &&
        (ReferenceEquals(BlockingSectorPlane, HighestFloorSector.Floor) ||
         (HighestFloorEntity()?.Sector3D is { } floor3D && ReferenceEquals(BlockingSectorPlane, floor3D.ControlTop)));

    public bool IsBlockedOnlyByCeilingPlane() =>
        BlockingEntity == null &&
        BlockingBlockLineIndex == -1 &&
        BlockingSectorPlane != null &&
        (ReferenceEquals(BlockingSectorPlane, LowestCeilingSector.Ceiling) ||
         (LowestCeilingEntity()?.Sector3D is { } ceil3D && ReferenceEquals(BlockingSectorPlane, ceil3D.ControlBottom)));

    public bool ShouldDieOnCollision()
    {
        if (m_bouncedThisHit)
            return false;

        // Match Doom/GZDoom P_ZMovement: +NOCLIP missiles do not explode on plane/wall/actor
        // contact, allowing +NOCLIP +MISSILE +CORPSE actors (e.g. NashGore blood droplets)
        // to fall through to TryEnterCorpseCrash() when landing on the floor.
        if (Flags.NoClip())
            return false;

        if ((NoExplodeFloor || FloorHugger) && Flags.Missile() && IsBlockedOnlyByFloorPlane())
            return false;

        if (CeilingHugger && Flags.Missile() && IsBlockedOnlyByCeilingPlane())
            return false;

        if (Flags.MbfBouncer() && Flags.Missile())
            return BlockingEntity != null || BlockingBlockLineIndex != -1;

        return Flags.Missile();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetTranslationColorMap()
    {
        // Player colormaps start index 0 (green)
        if (PlayerObj != null)
            return PlayerObj.PlayerNumber % ((int)TranslateColor.Count + 1);

        return (Flags.Flags3 & EntityFlags.TranslationFlag) >> 11;
    }

    public void SetSectorProperties3D()
    {
        Sector.GetSectorProperties3D(this, out var waterHeight, out var waterSector, out var lightSector3D);
        LightSector3D = lightSector3D;

        if (waterSector == null)
        {
            WaterControlSector = null;
            WaterSubmersionLevel = SubmersionLevel.None;
            return;
        }

        WaterControlSector = waterSector.ControlSector;
        var depth = waterHeight - Position.Z;
        if (depth <= 0)
        {
            WaterSubmersionLevel = SubmersionLevel.None;
            return;
        }

        if (depth > Height / 2)
        {
            if (depth >= Height || (PlayerObj != null && depth >= PlayerObj.ViewHeight))
                WaterSubmersionLevel = SubmersionLevel.Full;
            else
                WaterSubmersionLevel = SubmersionLevel.MoreThanHalf;
        }
        else
        {
            WaterSubmersionLevel = SubmersionLevel.LessThanHalf;
        }
    }

    public bool IsNormalByContext(double heightZ, SolidContext context)
    {
        if (!WorldStatic.Sector3D)
            return true;

        var sector3d = GetSectorByHeight3D(heightZ);
        if (sector3d == null)
            return true;

        if (context == SolidContext.LineOfSight)
            return (sector3d.Flags & SectorFlags3D.SightInvert) == 0;

        return (sector3d.Flags & SectorFlags3D.ShootInvert) == 0;
    }

    public Sector3D? GetSectorByHeight3D(double heightZ)
    {
        for (int i = 0; i < Sector.Sectors3D.Length; i++)
        {
            var sector3d = Sector.Sectors3D[i];
            if (sector3d.ControlTop.Z < heightZ || sector3d.ControlBottom.Z > heightZ)
                continue;

            return sector3d;
        }

        return null;
    }

    public void Dispose()
    {
        if (IsDisposed)
            return;

        // Stop any looping sounds (playing, queued, or waiting out-of-range) since they would play indefinitely.
        World?.SoundManager.StopLoopingSoundsBySource(this);

        // The sound has a reference back to this entity to update based on position it can't be reused until all sounds complete.
        WaitSoundDispose = AudioSource != null || World?.SoundManager.FindBySource(this) != null;

        Id = int.MinValue;
        IsDisposed = true;
        World?.EntityManager.RemoveFromActiveTickList(this);
        World?.EntityManager.RemoveFromTickWheel(this);
        World?.EntityManager.RemoveFromIdleLookSleep(this);
        ScriptTickQuiescent = false;
        ScriptTickSkipsSuperTick = false;
        HasTickQuiescentInventory = false;
        ScriptTickReadsCurState = false;
        InvTickReadsCurState = false;
        ScriptTickReadsPosition = false;
        InvTickReadsPosition = false;
        ScriptTickReadsInventory = false;
        InvTickReadsInventory = false;
        ScriptTickProbeCooldown = 0;
        if (ScriptTickQuiescentWatcher is { IsDisposed: false, ScriptTickQuiescent: true } disposeWatcher)
            World?.ZScriptRuntime?.WakeEntityTickQuiescence(disposeWatcher, wakeForTick: true, wakeScript: true, wakeInv: false);
        ScriptTickQuiescentWatcher = null;
        ScriptInventoryBloom = 0;
        TickQuiescentListIndex = -1;
        DynamicLightListIndex = -1;
        StaticSleepTicks = 0;
        CachedLookAngle = double.NaN;
        ThingId = EntityManager.NoTid;
        UnlinkFromWorld();
        Unlink();

        FrameState.SetFrameIndex(this, Constants.NullFrameIndex);

        IntersectSectors.Clear();
        IntersectMidTexLines.Clear();

        m_target = null;
        m_targetId = 0;

        m_tracer = null;
        m_tracerId = 0;

        m_owner = null;
        m_ownerId = 0;
        if (m_master != null && m_master.Id == m_masterId && !m_master.IsDisposed && m_master.ScriptTickQuiescent)
            World?.ZScriptRuntime?.WakeEntityTickQuiescence(m_master, wakeForTick: true, wakeScript: true, wakeInv: false);
        UnlinkFromMasterChildren();
        if (IsSleepingOnMaster)
            WakeForTick();
        m_master = null;
        m_masterId = 0;
        var child = MasterChildHead;
        MasterChildHead = null;
        while (child != null)
        {
            var nextChild = child.MasterChildNext;
            child.MasterChildPrev = null;
            child.MasterChildNext = null;
            child = nextChild;
        }
        ScriptSpriteIndex = -1;
        ScriptFrame = -1;
        if (ScriptInventory != null && ScriptInventory.Count > 0)
        {
            World?.ZScriptRuntime?.DetachAllScriptInventory(this);
            ScriptInventory.Clear();
        }
        ScriptInventoryBloom = 0;
        TickingScriptInventoryCount = 0;
        VisualOnlyScriptInventoryCount = 0;
        DamageScriptInventoryCount = 0;
        HasQuiescentScriptInventory = false;
        if (ScriptInstance != null)
        {
            ScriptInstance.IsDestroyed = true;
            ScriptInstance = null;
        }
        ScriptUserVars?.Clear();
        ScriptUserArrays?.Clear();
        IsSwitchableActive = false;
        ScriptMassOverride = 0;
        ScriptFloatSpeedOverride = null;
        ScriptFrictionOverride = null;
        ScriptDropAmount = 0;
        ScriptDamageOverride = -1;
        ScriptDamageType = null;
        ScriptPainThresholdOverride = -1;
        ScriptRipperLevel = 0;
        ScriptRipMin = 0;
        ScriptRipMax = 0;
        ScriptTeleFogSource = null;
        ScriptTeleFogDest = null;
        ScriptTranslation = null;
        WeaponReloadCounter = 0;
        WeaveIndexXY = 0;
        WeaveIndexZ = 0;
        FloatBobPhase = 0;
        ScriptShadeColor = 0;
        HasStencilColor = false;
        ScriptWeaponAmmoGive1 = null;
        ScriptWeaponAmmoGive2 = null;
        ScriptPickupGood = false;
        ScriptNoDamage = false;
        ScriptNoPain = false;
        ScriptFrightened = false;
        SpecialMissileHitHandled = false;
        SkipNextScriptMissileDamage = false;
        ZDoomFlags = ZDoomEntityFlags.None;
        ScriptSpecies = null;
        ScriptSpawnTime = 0;
        ScriptBounceCount = 0;
        ScriptSpeedOverride = null;
        ScriptSpawnHealthOverride = 0;
        SpotInnerAngle = 0;
        SpotOuterAngle = 0;
        LevelStatsCounted = false;
        AllowOverlapEscape = false;
        HasCrashed = false;
        IsIceCorpse = false;
        DontCorpse = false;
        BossDeath = false;
        NoExplodeFloor = false;
        BounceOnCeilings = false;
        UseBounceState = false;
        CeilingHugger = false;
        FloorHugger = false;
        WasExtremeDeath = false;
        InChase = false;
        LastDeathDamageType = null;
        ActorInventory?.Clear();
        ActorInventoryBloom = 0;
        AttachedLights?.Clear();
        m_remainingBounces = 0;
        m_zdoomBounceActive = false;
        m_bouncedThisHit = false;
        m_lastReflectTick = int.MinValue / 2;
        m_lastReflectDefId = -1;
        m_lastReflectOwnerId = -1;

        m_onEntity = null;
        m_onEntityId = 0;

        m_overEntity = null;
        m_overEntityId = 0;

        m_lowCeilEntityId = 0;
        m_highFloorEntityId = 0;

        if (!WaitSoundDispose)
            FreeToDataCache();

        Velocity = Vec3D.Zero;

        OnGround = false;
        MoveCount = 0;
        FrozenTics = 0;
        MoveLinked = false;
        Respawn = false;
        HadOnEntity = false;
        ClosetFlags = ClosetFlags.None;
        BlockingBlockLineIndex = -1;
        ScriptBlockingLine = null;
        BlockingEntity = null;
        BlockingSectorPlane = null;
        BlockingSector3D = null;
        Sector = Sector.Default;
        SubsectorId = 0;
        SectorId = 0;
        HighestFloorObject = Sector.Default;
        LowestCeilingObject = Sector.Default;
        HighestFloorSector = Sector.Default;
        LowestCeilingSector = Sector.Default;
        SlowTickMultiplier = 1;
        SlowTickMoveMultiplier = 1;
        LastInterpolationTick = -1;
        ChaseFailureSkipCount = 0;
        LastSightBlockerLineIndex = -1;
        LastFailedSightTargetId = -1;
        ClosetChaseSpeed = DefaultClosetChaseSpeed;
        Special = ZDoomLineSpecialType.None;
        WaterSubmersionLevel = SubmersionLevel.None;
        WaterControlSector = null;
        UserProperties = new();
    }

    private void FreeToDataCache()
    {
        if (Index > 0 && World.DataCache.FreeEntity(this))
            Definition = null!;
    }

    private void Unlink()
    {
        if (this == WorldStatic.EntityManager.Head)
        {
            WorldStatic.EntityManager.Head = Next;
            if (WorldStatic.EntityManager.Head != null)
                WorldStatic.EntityManager.Head.Previous = null;
            Next = null;
            Previous = null;
            return;
        }

        if (Next != null)
            Next.Previous = Previous;
        if (Previous != null)
            Previous.Next = Next;

        Next = null;
        Previous = null;
    }

    protected virtual void SetDeath(Entity? source, DamageType damageType, bool gibbed)
    {
        WakeForTick();
        if (Flags.Missile())
        {
            PlayDeathSound();
            Flags.ClearMissile();
            Velocity = Vec3D.Zero;
        }
        else
        {
            WasExtremeDeath = gibbed;
            if (!DontCorpse)
                Flags.SetCorpse();
            Flags.SetDropoff();
            Flags.ClearSkullfly();
            Flags.ClearShootable();
            SyncBlockmapPhysicsState();
            if (!Flags.DontFall())
                Flags.ClearNoGravity();
        }

        WorldStatic.World.HandleEntityDeath(this, source, damageType, gibbed);
    }

    [Conditional("DEBUG")]
    private void RunDebugSanityChecks()
    {
        if (Position.Z < PhysicsManager.LowestPossibleZ)
            Fail($"Entity #{Id} ({Definition.Name}) has fallen too far, did you forget +NOGRAVITY with something like +NOSECTOR/+NOBLOCKMAP?");
    }

    public override string ToString()
    {
        return $"Id:{Id} [{Definition}] [{Position}] Tid:{ThingId}";
    }

    public double GetDistanceSquaredFrom(Entity listenerEntity)
    {
        return Position.DistanceSquared(listenerEntity.Position);
    }

    public virtual void SoundCreated(SoundInfo soundInfo, IAudioSource? audioSource, SoundChannel channel)
    {
        AudioSource = audioSource;
    }

    public virtual bool TryClearSound(string sound, SoundChannel channel, out IAudioSource? clearedSound)
    {
        if (AudioSource != null && AudioSource.AudioDataRef().ChannelId != (int)channel)
        {
            clearedSound = null;
            return false;
        }

        clearedSound = AudioSource;
        AudioSource = null;

        if (IsDisposed && WaitSoundDispose &&
            World != null && !World.IsDisposed && World.SoundManager.FindBySource(this) == null)
        {
            WaitSoundDispose = false;
            FreeToDataCache();
        }

        return clearedSound != null;
    }

    public virtual bool HasSound(string sound, SoundChannel channel)
    {
        return AudioSource != null && AudioSource.AudioDataRef().SoundInfo.Name.EqualsIgnoreCase(sound);
    }

    public virtual void ClearSound(IAudioSource audioSource, SoundChannel channel)
    {
        if (ReferenceEquals(AudioSource, audioSource))
            AudioSource = null;

        if (IsDisposed && WaitSoundDispose && AudioSource == null &&
            World != null && !World.IsDisposed && World.SoundManager.FindBySource(this) == null)
        {
            WaitSoundDispose = false;
            FreeToDataCache();
        }
    }

    public Vec3D? GetSoundPosition(Entity listenerEntity)
    {
        return Position;
    }

    public Vec3D? GetSoundVelocity()
    {
        return Velocity;
    }

    public virtual bool CanMakeSound() => true;

    public float GetSoundRadius() => (float)Radius + 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSpawnHealth() =>
        ScriptSpawnHealthOverride > 0 ? ScriptSpawnHealthOverride : Definition.Properties.Health;

    public int GetSkillScaledSpawnHealth(IWorld? worldOverride = null)
    {
        int baseHealth = Definition.Properties.Health;
        if (baseHealth <= 0)
            return baseHealth;
        if (!Flags.CountKill() && !Flags.IsMonster() && !Definition.Flags.CountKill() && !Definition.Flags.IsMonster())
            return baseHealth;

        var skill = (worldOverride ?? World)?.SkillDefinition;
        if (skill == null)
            return baseHealth;

        double factor = Flags.Friendly() ? skill.FriendlyHealthFactor : skill.MonsterHealthFactor;
        if (Math.Abs(factor - 1.0) <= 1e-6)
            return baseHealth;
        return Math.Max(1, (int)(baseHealth * factor));
    }

    private bool CanRetaliateFrom(Entity source, Entity? damageSource)
    {
        damageSource ??= source;
        if (!damageSource.IsPlayer)
        {
            if (WorldStatic.World.IsNoInfighting)
                return false;

            bool totalInfighting = WorldStatic.World.IsTotalInfighting;
            if (!totalInfighting && ((ZDoomFlags | damageSource.ZDoomFlags) & ZDoomEntityFlags.NoInfighting) != 0)
                return false;

            if (!totalInfighting &&
                !damageSource.Flags.DoHarmSpecies() &&
                CannotHarmSameSpecies() &&
                string.Equals(GetSpeciesName(), damageSource.GetSpeciesName(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return (damageSource.IsPlayer || !Properties.InfightingGroup.NullableEquals(damageSource.Properties.InfightingGroup)) && Threshold <= 0 && !damageSource.IsDead() && damageSource != this;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetThingIdWithoutAddingToList(int thingId)
    {
        ThingId = thingId;
    }
}
