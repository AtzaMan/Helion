using Helion.Geometry.Vectors;
using Helion.Maps;
using Helion.Maps.Components;
using Helion.Maps.Shared;
using Helion.Maps.Specials;
using Helion.Models;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Util;
using Helion.Util.Container;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Composer;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Entities.Spawn;
using Helion.World.Geometry.Sectors;
using Helion.World.Stats;
using NLog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Helion.World.Entities;

public interface IEntityIdLookup
{
    Entity? FindById(int id);
}

public class EntityManager : IDisposable
{
    public record struct EntityModelPair(EntityModel Model, Entity Entity);

    public class WorldModelPopulateResult(List<Player> players, Dictionary<int, EntityModelPair> entities) : IEntityIdLookup
    {
        public List<Player> Players = players;
        public Dictionary<int, EntityModelPair> Entities = entities;
        public Entity? FindById(int id)
        {
            if (Entities.TryGetValue(id, out var value))
                return value.Entity;
            return null;
        }
    }

    public const int NoTid = 0;
    public const int DefaultCorpseQueueLimit = 500;
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public int EntityCount;
    public int ActiveTickCount;
    public Entity? Head;
    private int[] m_entityCountByDefId = [];

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int GetDefinitionEntityCount(int definitionId) =>
        (uint)definitionId < (uint)m_entityCountByDefId.Length ? m_entityCountByDefId[definitionId] : 0;

    private void IncrementDefinitionEntityCount(int definitionId)
    {
        if (definitionId < 0)
            return;
        if (definitionId >= m_entityCountByDefId.Length)
            Array.Resize(ref m_entityCountByDefId, Math.Max(definitionId + 64, m_entityCountByDefId.Length * 2));
        m_entityCountByDefId[definitionId]++;
    }

    private void DecrementDefinitionEntityCount(int definitionId)
    {
        if ((uint)definitionId < (uint)m_entityCountByDefId.Length && m_entityCountByDefId[definitionId] > 0)
            m_entityCountByDefId[definitionId]--;
    }
    private const int TickWheelSize = 256;
    private const int TickWheelMask = TickWheelSize - 1;
    public int TickWheelEntityThreshold { get; set; } = 256;
    private readonly Entity?[] m_tickWheelHeads = new Entity?[TickWheelSize];
    internal Entity? TickWheelNextEntity;
    internal Entity? CurrentTickingWheelEntity;
    private int m_wheelTick;
    public int WheelTick => m_wheelTick;
    public int TickWheelCount { get; private set; }

    private Entity[] m_idleLookNearEntities = new Entity[256];
    private ulong[] m_idleLookNearMasks = new ulong[256];
    private ulong m_idleLookNearUnionMask;
    private Entity[] m_idleLookFarEntities = new Entity[1024];
    private ulong[] m_idleLookFarMasks = new ulong[1024];
    private ulong m_idleLookFarUnionMask;
    private Entity[] m_idleLookRejectEntities = new Entity[1024];
    private int[] m_idleLookRejectSectorIds = new int[1024];
    public int IdleLookNearCount { get; private set; }
    public int IdleLookFarCount { get; private set; }
    public int IdleLookRejectCount { get; private set; }
    public int IdleLookSleepCount => IdleLookNearCount + IdleLookFarCount + IdleLookRejectCount;

    internal Entity? TickNextEntity;
    public Entity? ActiveTickHead;
    internal Entity? ActiveTickNextEntity;
    internal bool IsTickingEntities;
    internal readonly List<(Entity Entity, int Id)> FreshSpawnEntities = new(32);
    public LinkedList<Entity> TeleportSpots = new();
    public SpawnLocations SpawnLocations;
    public IWorld World;    

    public EntityDefinitionComposer DefinitionComposer;
    public List<Player> Players = [];
    public List<Player> RemovedPlayers = [];
    public List<Player> VoodooDolls = [];
    public List<Entity> NonPlayerPawns = [];
    public List<Entity> MusicChangers = [];
    public List<Entity> Spotlights = [];
    public List<Entity> DynamicLights = [];
    public List<Entity> DynamicLightEntities = [];
    private readonly LookupArray<Player?> RealPlayersByNumber = new();
    private readonly Dictionary<int, Entity> ActivatorLookup = new(1024);
    private IEntityIdLookup? m_activeLoadLookup;
    private readonly Dictionary<int, LinkableList<Entity>> TidToEntity = [];
    private readonly Queue<(Entity Entity, int Id, int Seq)> m_corpseQueue = new(DefaultCorpseQueueLimit + 4);
    private readonly Dictionary<int, int> m_corpseQueueSeq = new(DefaultCorpseQueueLimit + 4);
    private int m_nextCorpseSeq;

    public int CorpseQueueCount => m_corpseQueueSeq.Count;

    public EntityManager(IWorld world)
    {
        World = world;
        SpawnLocations = new SpawnLocations(world);
        DefinitionComposer = world.ArchiveCollection.EntityDefinitionComposer;
    }

    private static bool ZHeightSet(double z)
    {
        return z != double.MinValue && z != 0.0;
    }

    private static readonly LinkableList<Entity> EmptyLinkedList = new();

    public LinkableList<Entity> FindByTid(int tid)
    {
        return TidToEntity.TryGetValue(tid, out var entities) ? entities : EmptyLinkedList;
    }

    public bool TidInUse(int tid)
    {
        return tid != NoTid && TidToEntity.TryGetValue(tid, out var entities) && entities.Head != null;
    }

    public Entity? FindByActivatorId(int id)
    {
        ActivatorLookup.TryGetValue(id, out var entity);
        return entity;
    }

    public void SetActivator(Entity entity)
    {
        ActivatorLookup[entity.Id] = entity;
    }

    public void BeginLoadLookup(IEntityIdLookup lookup)
    {
        m_activeLoadLookup = lookup;
    }

    public void EndLoadLookup()
    {
        m_activeLoadLookup = null;
    }

    public Entity? FindById(int id)
    {
        if (m_activeLoadLookup != null)
            return m_activeLoadLookup.FindById(id);

        if (ActivatorLookup.TryGetValue(id, out var activator))
            return activator;

        for (var entity = Head; entity != null; entity = entity.Next)
        {
            if (entity.Id == id)
                return entity;
        }

        return null;
    }

    public void QueueFreshSpawn(Entity entity)
    {
        if (IsTickingEntities && !entity.IsDisposed && !entity.IsPlayer)
            FreshSpawnEntities.Add((entity, entity.Id));
    }

    public void AddToActiveTickList(Entity entity)
    {
        if (entity.IsTickActive || entity.IsDisposed)
            return;

        entity.IsTickActive = true;
        entity.StaticSleepTicks = 0;
        ActiveTickCount++;

        if (ActiveTickHead == null)
        {
            ActiveTickHead = entity;
            return;
        }

        entity.ActiveTickNext = ActiveTickHead;
        ActiveTickHead.ActiveTickPrevious = entity;
        ActiveTickHead = entity;
    }

    public void RemoveFromActiveTickList(Entity entity)
    {
        if (!entity.IsTickActive)
            return;

        if (ReferenceEquals(ActiveTickNextEntity, entity))
            ActiveTickNextEntity = entity.ActiveTickNext;

        if (ReferenceEquals(ActiveTickHead, entity))
        {
            ActiveTickHead = entity.ActiveTickNext;
            if (ActiveTickHead != null)
                ActiveTickHead.ActiveTickPrevious = null;
        }
        else
        {
            if (entity.ActiveTickPrevious != null)
                entity.ActiveTickPrevious.ActiveTickNext = entity.ActiveTickNext;
            if (entity.ActiveTickNext != null)
                entity.ActiveTickNext.ActiveTickPrevious = entity.ActiveTickPrevious;
        }

        entity.ActiveTickNext = null;
        entity.ActiveTickPrevious = null;
        entity.IsTickActive = false;
        ActiveTickCount--;
    }

    public void ScheduleInTickWheel(Entity entity, int delayTicks)
    {
        if (entity.IsDisposed || delayTicks < 2)
            return;

        if (entity.TickWheelSlot >= 0)
            RemoveFromTickWheel(entity);
        if (entity.IsTickActive)
            RemoveFromActiveTickList(entity);

        int wakeTick = m_wheelTick + delayTicks;
        int slot = wakeTick & TickWheelMask;
        entity.ScheduledWakeTick = wakeTick;
        entity.TickWheelSlot = slot;
        entity.TickWheelPrevious = null;
        var head = m_tickWheelHeads[slot];
        entity.TickWheelNext = head;
        if (head != null)
            head.TickWheelPrevious = entity;
        m_tickWheelHeads[slot] = entity;
        TickWheelCount++;
    }

    public void RemoveFromTickWheel(Entity entity)
    {
        int slot = entity.TickWheelSlot;
        if (slot < 0)
            return;

        if (ReferenceEquals(TickWheelNextEntity, entity))
            TickWheelNextEntity = entity.TickWheelNext;

        if (ReferenceEquals(m_tickWheelHeads[slot], entity))
        {
            m_tickWheelHeads[slot] = entity.TickWheelNext;
            if (m_tickWheelHeads[slot] != null)
                m_tickWheelHeads[slot]!.TickWheelPrevious = null;
        }
        else
        {
            if (entity.TickWheelPrevious != null)
                entity.TickWheelPrevious.TickWheelNext = entity.TickWheelNext;
            if (entity.TickWheelNext != null)
                entity.TickWheelNext.TickWheelPrevious = entity.TickWheelPrevious;
        }

        entity.TickWheelNext = null;
        entity.TickWheelPrevious = null;
        entity.TickWheelSlot = -1;
        entity.ScheduledWakeTick = 0;
        TickWheelCount--;
    }

    public void WakeFromTickWheel(Entity entity)
    {
        if (entity.TickWheelSlot < 0)
        {
            AddToActiveTickList(entity);
            return;
        }

        int rem = entity.ScheduledWakeTick - m_wheelTick;
        RemoveFromTickWheel(entity);
        if (entity.FrameState.CurrentTick > 0)
            entity.FrameState.CurrentTick = rem > 0 ? rem : 1;
        AddToActiveTickList(entity);
    }

    internal int AdvanceWheelTick() => ++m_wheelTick;

    internal Entity? GetTickWheelBucketHead(int wheelTick)
    {
        if (TickWheelCount == 0)
            return null;
        return m_tickWheelHeads[wheelTick & TickWheelMask];
    }

    public void AddToIdleLookSleep(Entity entity, bool isFar = false, ulong rayMask = ulong.MaxValue, bool isReject = false)
    {
        if (entity.IsDisposed || entity.IsInIdleLookSleep)
            return;

        if (entity.TickWheelSlot >= 0)
            RemoveFromTickWheel(entity);
        if (entity.IsTickActive)
            RemoveFromActiveTickList(entity);

        if (isReject)
        {
            int idx = IdleLookRejectCount;
            if (idx >= m_idleLookRejectEntities.Length)
            {
                int nextCap = m_idleLookRejectEntities.Length * 2;
                Array.Resize(ref m_idleLookRejectEntities, nextCap);
                Array.Resize(ref m_idleLookRejectSectorIds, nextCap);
            }
            m_idleLookRejectEntities[idx] = entity;
            m_idleLookRejectSectorIds[idx] = entity.Sector.Id;
            entity.IdleLookIndex = idx;
            entity.IdleLookTier = 3;
            IdleLookRejectCount = idx + 1;
        }
        else if (isFar)
        {
            int idx = IdleLookFarCount;
            if (idx >= m_idleLookFarEntities.Length)
            {
                int nextCap = m_idleLookFarEntities.Length * 2;
                Array.Resize(ref m_idleLookFarEntities, nextCap);
                Array.Resize(ref m_idleLookFarMasks, nextCap);
            }
            m_idleLookFarEntities[idx] = entity;
            m_idleLookFarMasks[idx] = rayMask;
            m_idleLookFarUnionMask |= rayMask;
            entity.IdleLookIndex = idx;
            entity.IdleLookTier = 2;
            IdleLookFarCount = idx + 1;
        }
        else
        {
            int idx = IdleLookNearCount;
            if (idx >= m_idleLookNearEntities.Length)
            {
                int nextCap = m_idleLookNearEntities.Length * 2;
                Array.Resize(ref m_idleLookNearEntities, nextCap);
                Array.Resize(ref m_idleLookNearMasks, nextCap);
            }
            m_idleLookNearEntities[idx] = entity;
            m_idleLookNearMasks[idx] = rayMask;
            m_idleLookNearUnionMask |= rayMask;
            entity.IdleLookIndex = idx;
            entity.IdleLookTier = 1;
            IdleLookNearCount = idx + 1;
        }
    }

    public void RemoveFromIdleLookSleep(Entity entity)
    {
        byte tier = entity.IdleLookTier;
        if (tier == 0)
            return;

        int idx = entity.IdleLookIndex;
        if (tier == 3)
        {
            int last = IdleLookRejectCount - 1;
            if ((uint)idx <= (uint)last && ReferenceEquals(m_idleLookRejectEntities[idx], entity))
            {
                if (idx != last)
                {
                    var moved = m_idleLookRejectEntities[last];
                    m_idleLookRejectEntities[idx] = moved;
                    m_idleLookRejectSectorIds[idx] = m_idleLookRejectSectorIds[last];
                    moved.IdleLookIndex = idx;
                }
                m_idleLookRejectEntities[last] = null!;
                IdleLookRejectCount = last;
            }
        }
        else if (tier == 2)
        {
            int last = IdleLookFarCount - 1;
            if ((uint)idx <= (uint)last && ReferenceEquals(m_idleLookFarEntities[idx], entity))
            {
                if (idx != last)
                {
                    var moved = m_idleLookFarEntities[last];
                    m_idleLookFarEntities[idx] = moved;
                    m_idleLookFarMasks[idx] = m_idleLookFarMasks[last];
                    moved.IdleLookIndex = idx;
                }
                m_idleLookFarEntities[last] = null!;
                IdleLookFarCount = last;
                if (last == 0)
                    m_idleLookFarUnionMask = 0;
            }
        }
        else
        {
            int last = IdleLookNearCount - 1;
            if ((uint)idx <= (uint)last && ReferenceEquals(m_idleLookNearEntities[idx], entity))
            {
                if (idx != last)
                {
                    var moved = m_idleLookNearEntities[last];
                    m_idleLookNearEntities[idx] = moved;
                    m_idleLookNearMasks[idx] = m_idleLookNearMasks[last];
                    moved.IdleLookIndex = idx;
                }
                m_idleLookNearEntities[last] = null!;
                IdleLookNearCount = last;
                if (last == 0)
                    m_idleLookNearUnionMask = 0;
            }
        }

        entity.IdleLookIndex = -1;
        entity.IdleLookTier = 0;
        if (entity.MasterChildHead != null)
            entity.WakeSleepingMasterChildren();
    }

    public void WakeFromIdleLookSleep(Entity entity)
    {
        if (!entity.IsInIdleLookSleep)
        {
            AddToActiveTickList(entity);
            return;
        }

        RemoveFromIdleLookSleep(entity);
        entity.FrameState.CurrentTick = 1;
        AddToActiveTickList(entity);
    }

    public void WakeAllIdleLookSleep()
    {
        WakeIdleLookPoolImmediate(m_idleLookNearEntities, IdleLookNearCount);
        IdleLookNearCount = 0;
        m_idleLookNearUnionMask = 0;
        WakeIdleLookPoolImmediate(m_idleLookFarEntities, IdleLookFarCount);
        IdleLookFarCount = 0;
        m_idleLookFarUnionMask = 0;
        WakeIdleLookPoolImmediate(m_idleLookRejectEntities, IdleLookRejectCount);
        IdleLookRejectCount = 0;
    }

    private void WakeIdleLookPoolImmediate(Entity[] entities, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var entity = entities[i];
            entities[i] = null!;
            entity.IdleLookIndex = -1;
            entity.IdleLookTier = 0;
            if (!entity.IsDisposed)
            {
                entity.FrameState.CurrentTick = 1;
                AddToActiveTickList(entity);
            }
        }
    }

    public void WakeNearIdleLookSleep()
    {
        int count = IdleLookNearCount;
        if (count == 0)
            return;
        IdleLookNearCount = 0;
        m_idleLookNearUnionMask = 0;
        WakeIdleLookPoolImmediate(m_idleLookNearEntities, count);
    }

    public void WakeAllIdleLookSleepStaggered(bool allowWheel, int gametick, in Vec3D playerPos, double nearDistSq)
    {
        WakeNearIdleLookSleep();
        WakeFarIdleLookSleepStaggered(allowWheel, gametick, playerPos, nearDistSq);
        WakeRejectIdleLookSleepStaggered(allowWheel, gametick, playerPos, nearDistSq);
    }

    public void WakeRejectIdleLookSleepStaggered(bool allowWheel, int gametick, in Vec3D playerPos, double nearDistSq)
    {
        int count = IdleLookRejectCount;
        if (count == 0)
            return;
        IdleLookRejectCount = 0;
        WakeIdleLookPoolStaggered(m_idleLookRejectEntities, count, allowWheel, gametick, playerPos, nearDistSq);
    }

    public void WakeFarIdleLookSleepStaggered(bool allowWheel, int gametick, in Vec3D playerPos, double nearDistSq)
    {
        int count = IdleLookFarCount;
        if (count == 0)
            return;
        IdleLookFarCount = 0;
        m_idleLookFarUnionMask = 0;
        WakeIdleLookPoolStaggered(m_idleLookFarEntities, count, allowWheel, gametick, playerPos, nearDistSq);
    }

    private void WakeIdleLookPoolStaggered(Entity[] entities, int count, bool allowWheel, int gametick, in Vec3D playerPos, double nearDistSq)
    {
        if (!allowWheel || count < 64)
        {
            WakeIdleLookPoolImmediate(entities, count);
            return;
        }

        double ultraFarDistSq = nearDistSq * 4.0;
        uint midStagger = 0;
        uint farStagger = 0;
        for (int i = 0; i < count; i++)
        {
            var entity = entities[i];
            entities[i] = null!;
            entity.IdleLookIndex = -1;
            entity.IdleLookTier = 0;
            if (!entity.IsDisposed)
            {
                double dx = entity.Position.X - playerPos.X;
                double dy = entity.Position.Y - playerPos.Y;
                double distSq = dx * dx + dy * dy;
                if (entity.LastRenderGametick >= gametick - 2 || distSq <= nearDistSq)
                {
                    entity.FrameState.CurrentTick = 1;
                    AddToActiveTickList(entity);
                }
                else if (distSq <= ultraFarDistSq)
                {
                    int delay = 4 + (int)(midStagger++ % 31u);
                    entity.FrameState.CurrentTick = delay;
                    ScheduleInTickWheel(entity, delay);
                }
                else
                {
                    int delay = 16 + (int)(farStagger++ % 63u);
                    entity.FrameState.CurrentTick = delay;
                    ScheduleInTickWheel(entity, delay);
                }
            }
        }
    }

    /// <summary>
    /// Scans the contiguous SOA sector-id array of REJECT-occluded idle monsters when the player
    /// enters a different sector, waking ONLY monsters whose sector is no longer rejected.
    /// </summary>
    public void WakeRejectIdleLookSleepForSector(
        byte[] rejectTable, int sectorCount, int playerSectorId,
        bool allowWheel, int gametick, in Vec3D playerPos, double nearDistSq)
    {
        int count = IdleLookRejectCount;
        if (count == 0)
            return;

        if (rejectTable.Length == 0 || sectorCount <= 0)
        {
            WakeRejectIdleLookSleepStaggered(allowWheel, gametick, playerPos, nearDistSq);
            return;
        }

        var sectorIds = m_idleLookRejectSectorIds;
        var entities = m_idleLookRejectEntities;
        int rejectLen = rejectTable.Length;
        int wokenFar = 0;
        uint farStagger = 0;

        for (int i = count - 1; i >= 0; i--)
        {
            int pnum = sectorIds[i] * sectorCount + playerSectorId;
            int bytenum = pnum >> 3;
            if ((uint)bytenum < (uint)rejectLen && (rejectTable[bytenum] & (1 << (pnum & 7))) != 0)
                continue;

            var entity = entities[i];
            RemoveFromIdleLookSleep(entity);
            if (entity.IsDisposed)
                continue;

            if (!allowWheel || wokenFar < 16 || entity.LastRenderGametick >= gametick - 2)
            {
                entity.FrameState.CurrentTick = 1;
                AddToActiveTickList(entity);
            }
            else
            {
                double dx = entity.Position.X - playerPos.X;
                double dy = entity.Position.Y - playerPos.Y;
                if (dx * dx + dy * dy <= nearDistSq)
                {
                    entity.FrameState.CurrentTick = 1;
                    AddToActiveTickList(entity);
                }
                else
                {
                    int delay = 2 + (int)(farStagger++ & 15u);
                    entity.FrameState.CurrentTick = delay;
                    ScheduleInTickWheel(entity, delay);
                }
            }
            wokenFar++;
        }
    }

    /// <summary>
    /// Linearly scans the contiguous SOA ray-mask arrays (never touching Entity heap objects
    /// unless a sight ray actually intersects a moved spatial tile).
    /// </summary>
    public void WakeIdleLookSleepByGeometryMask(ulong changedMask, bool allowWheel = false)
    {
        if (changedMask == 0)
            return;

        if (IdleLookNearCount > 0 && (m_idleLookNearUnionMask & changedMask) != 0)
        {
            var masks = m_idleLookNearMasks;
            var entities = m_idleLookNearEntities;
            for (int i = IdleLookNearCount - 1; i >= 0; i--)
            {
                if ((masks[i] & changedMask) != 0)
                    WakeFromIdleLookSleep(entities[i]);
            }
        }

        if (IdleLookFarCount > 0 && (m_idleLookFarUnionMask & changedMask) != 0)
        {
            var masks = m_idleLookFarMasks;
            var entities = m_idleLookFarEntities;
            int wokenFar = 0;
            uint farStagger = 0;
            for (int i = IdleLookFarCount - 1; i >= 0; i--)
            {
                if ((masks[i] & changedMask) != 0)
                {
                    var entity = entities[i];
                    if (allowWheel && wokenFar >= 16)
                    {
                        RemoveFromIdleLookSleep(entity);
                        if (!entity.IsDisposed)
                        {
                            int delay = 2 + (int)(farStagger++ & 7u);
                            entity.FrameState.CurrentTick = delay;
                            ScheduleInTickWheel(entity, delay);
                        }
                    }
                    else
                    {
                        WakeFromIdleLookSleep(entity);
                    }
                    wokenFar++;
                }
            }
        }
    }

    public Entity? Create(ReadOnlySpan<char> className, in Vec3D pos, bool initSpawn = false, Action<Entity>? beforeInit = null, bool skipNoDelay = false, bool skipReplacement = false)
    {
        var def = skipReplacement
            ? (DefinitionComposer.GetByExactName(className.ToString()) ?? DefinitionComposer.GetByName(className))
            : DefinitionComposer.GetByName(className);
        return def != null ? Create(def, pos, 0.0, 0.0, 0, default, initSpawn: initSpawn, beforeInit: beforeInit, skipNoDelay: skipNoDelay, skipReplacement: skipReplacement) : null;
    }

    public Entity Create(EntityDefinition definition, Vec3D position, double zHeight, double angle, int tid, in SpecialArgs args, bool initSpawn = false, int editorId = -1, Action<Entity>? beforeInit = null, bool skipNoDelay = false, bool skipReplacement = false)
    {
        var originalDefinition = definition;
        if (!skipReplacement)
        {
            if (World.SkillDefinition.ReplaceActors.Count > 0 &&
                World.SkillDefinition.ReplaceActors.TryGetValue(definition.Name, out string? skillRepName))
            {
                var skillRepDef = DefinitionComposer.GetByName(skillRepName);
                if (skillRepDef != null)
                    definition = skillRepDef;
            }

            if (World.ZScriptRuntime?.Events.HasCheckReplacementHandlers == true)
            {
                string? replacementName = World.ZScriptRuntime.Events.CheckReplacement(definition.Name);
                if (!string.IsNullOrEmpty(replacementName))
                {
                    var repDef = DefinitionComposer.GetByName(replacementName);
                    if (repDef != null)
                        definition = repDef;
                }
            }
        }

        if (definition.IsRandomSpawner && !definition.HasScriptRandomSpawnerLogic)
            definition = ResolveRandomSpawnerDefinition(definition) ?? definition;

        if (!ReferenceEquals(definition, originalDefinition))
        {
            if (originalDefinition.IsBossBrain)
                definition.IsBossBrain = true;
            if (originalDefinition.IsExplosiveBarrel)
                definition.IsExplosiveBarrel = true;
        }

        EntityCount++;
        var sector = World.ToSubsector(position.X, position.Y).Sector;

        position.Z = GetPositionZ(sector, in position, zHeight);
        var entity = 
            definition.Type == EntityType.AmbientSound ? 
            CreateAmbientSound(World.DataCache.EntityId++, tid, definition, position, angle, sector, World, editorId, args) :
            World.DataCache.GetEntity(tid, definition, position, angle, sector, World, args);

        if (entity.Definition.Properties.FastSpeed > 0 && World.IsFastMonsters)
            entity.Properties.MonsterMovementSpeed = entity.Definition.Properties.FastSpeed;

        // This only needs to happen on map population
        if (initSpawn && !ZHeightSet(zHeight))
        {
            entity.Position.Z = entity.Sector.ToFloorZ(position);
            entity.PrevPosition = entity.Position;
        }

        FinishCreatingEntity(entity, zHeight, false, true, initSpawn, beforeInit, skipNoDelay);
        return entity;
    }

    private EntityDefinition? ResolveRandomSpawnerDefinition(EntityDefinition spawnerDef)
    {
        EntityDefinition current = spawnerDef;
        for (int depth = 0; depth < 8 && current.IsRandomSpawner; depth++)
        {
            var drops = current.Properties.DropItems;
            if (drops == null || drops.Count == 0)
                return null;

            int totalWeight = 0;
            for (int i = 0; i < drops.Count; i++)
                totalWeight += Math.Max(1, drops[i].Amount);

            int roll = totalWeight > 1 ? World.Random.NextByte() % totalWeight : 0;
            var chosen = drops[0];
            int acc = 0;
            for (int i = 0; i < drops.Count; i++)
            {
                acc += Math.Max(1, drops[i].Amount);
                if (roll < acc)
                {
                    chosen = drops[i];
                    break;
                }
            }

            if (chosen.Probability < 255 && World.Random.NextByte() >= chosen.Probability)
                return null;

            var resolved = DefinitionComposer.GetByName(chosen.ClassName);
            if (ReferenceEquals(resolved, current))
                resolved = DefinitionComposer.GetByExactName(chosen.ClassName);
            if (resolved == null || ReferenceEquals(resolved, current))
                return null;

            current = resolved;
        }
        return current;
    }

    private AmbientSound CreateAmbientSound(int id, int thingId, EntityDefinition definition, Vec3D position, double angle, Sector sector, IWorld world, int editorId, SpecialArgs args)
    {
        var index = args.Arg0;
        if (editorId < (int)EditorId.AmbientSoundEnd)
            index = editorId - (int)EditorId.AmbientSoundStart + 1;
        
        args.Arg0 = index;
        var entity = new AmbientSound();
        entity.Set(-1, id, thingId, definition, position, angle, sector, world, args);

        World.ArchiveCollection.SoundInfo.TryGetAmbientSound(index, out entity.AmbientSoundInfo);
        return entity;
    }

    private void RemoveEntityFromThingLookup(Entity entity)
    {
        if (entity.ThingIdNode == null)
            return;

        entity.ThingIdNode.Unlink();
        entity.ThingIdNode = null;

        int lookupTid = entity.ThingId;
        if (TidToEntity.TryGetValue(lookupTid, out var entities) && entities.Head == null)
            TidToEntity.Remove(lookupTid);
    }

    public void Destroy(Entity entity) => DestroyInternal(entity, notifyScriptDestroy: true);

    private void DestroyInternal(Entity entity, bool notifyScriptDestroy)
    {
        if (entity.IsDisposed)
            return;

        if (ReferenceEquals(TickNextEntity, entity))
            TickNextEntity = entity.Next;

        RemoveFromActiveTickList(entity);
        if (entity.TickWheelSlot >= 0)
            RemoveFromTickWheel(entity);
        if (entity.IsInIdleLookSleep)
            RemoveFromIdleLookSleep(entity);
        if (entity.MasterChildHead != null)
            entity.WakeSleepingMasterChildren();

        if (entity.LevelStatsCounted && !World.IsDisposed)
        {
            if (entity.Flags.CountItem() && World.LevelStats.TotalItems > 0)
                World.LevelStats.TotalItems--;
            if (entity.Flags.CountKill() && !entity.Flags.Friendly() && !entity.IsDead() && World.LevelStats.TotalMonsters > 0)
                World.LevelStats.TotalMonsters--;
        }

        EntityCount--;
        if (entity.Definition != null)
            DecrementDefinitionEntityCount(entity.Definition.Id);

        if (entity.Definition.IsPlayerPawn && !entity.IsPlayer)
            NonPlayerPawns.Remove(entity);

        if (m_corpseQueueSeq.Count > 0)
            m_corpseQueueSeq.Remove(entity.Id);

        RemoveEntityFromThingLookup(entity);

        if (entity.Flags.IsTeleportSpot())
            TeleportSpots.Remove(entity);

        if (entity.Definition.IsSpotlight)
            Spotlights.Remove(entity);

        if (entity.Definition.IsDynamicLight)
            DynamicLights.Remove(entity);

        UnregisterDynamicLightEntity(entity);

        if (entity.PlayerObj != null)
        {
            // Player overrides Equals() with field-value comparison for save/load tests, so List<Player>.Remove()
            // would mistakenly remove a distinct live Player (e.g. removing the real player when a voodoo doll is destroyed).
            RemovePlayerByReference(Players, entity.PlayerObj);
            RemovePlayerByReference(VoodooDolls, entity.PlayerObj);
        }

        if (ActivatorLookup.Count > 0)
            ActivatorLookup.Remove(entity.Id);

        if (notifyScriptDestroy)
            World.ZScriptRuntime?.OnEntityDestroyed(entity);
        entity.Dispose();
    }

    private static void RemovePlayerByReference(List<Player> list, Player target)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i], target))
                list.RemoveAt(i);
        }
    }

    public void Destroy(LinkableList<Entity> entities)
    {
        //for (var node = entities.Head; node != null; node = node.Next)
        //    Destroy(node.Value, false);

        var node = entities.Head;
        LinkableNode<Entity>? next = node?.Next;

        while (node != null)
        {
            Destroy(node.Value);
            node = next;
            next = node?.Next;
        }
    }

    public Player RespawnPlayer(int playerIndex, Entity spawnSpot) =>
        CreatePlayer(playerIndex, spawnSpot, CreatePlayerOptions.Respawn);

    private EntityDefinition? ResolvePlayerDefinition()
    {
        var selectedClass = World.Config.Game.SelectedPlayerClass;
        if (!string.IsNullOrEmpty(selectedClass))
        {
            var selectedDef = DefinitionComposer.GetByName(selectedClass);
            if (selectedDef != null)
                return selectedDef;
        }

        var mapInfoClasses = World.GameInfo.PlayerClasses;
        for (int i = 0; i < mapInfoClasses.Count; i++)
        {
            var def = DefinitionComposer.GetByName(mapInfoClasses[i]);
            if (def != null)
                return def;
        }

        var keyConfClasses = World.ArchiveCollection.Definitions.KeyConf.PlayerClasses;
        for (int i = 0; i < keyConfClasses.Count; i++)
        {
            var def = DefinitionComposer.GetByName(keyConfClasses[i]);
            if (def != null)
                return def;
        }

        return DefinitionComposer.GetByName(Constants.PlayerClass);
    }

    public Player CreatePlayer(int playerIndex, Entity spawnSpot, CreatePlayerOptions options = CreatePlayerOptions.None)
    {
        Player player;
        EntityDefinition? playerDefinition = ResolvePlayerDefinition();
        if (playerDefinition == null)
        {
            Log.Error("Missing player definition class {0}, cannot create player {1}", Constants.PlayerClass, playerIndex);
            throw new HelionException("Missing the default player class, should never happen");
        }
                
        var addedPlayer = Players.Count <= playerIndex;
        if (!addedPlayer && (options & CreatePlayerOptions.Respawn) != 0)
            RemovedPlayers.Add(Players[playerIndex]);

        var isVoodooDoll = (options & CreatePlayerOptions.VooDooDoll) != 0;
        player = CreatePlayerEntity(playerIndex, playerDefinition, spawnSpot.Position, 0.0, spawnSpot.AngleRadians,
            isVoodooDoll, addedPlayer);

        return player;
    }

    /// <summary>
    /// Promotes a ZScript-spawned actor (e.g. Project Brutality's PB_VoodooDoll created via
    /// <c>let v = Spawn("PB_VoodooDoll", pos); v.player = player;</c>) into a true Player voodoo doll
    /// so it triggers player-only walkover lines, forwards pickups/damage to the real player, and serializes cleanly.
    /// </summary>
    public Player? PromoteToVoodooDoll(Entity source, int playerNumber)
    {
        if (source.IsDisposed || source.PlayerObj != null)
            return source.PlayerObj;

        var sector = World.ToSubsector(source.Position.X, source.Position.Y).Sector;
        var voodoo = World.DataCache.GetPlayer(0, source.Definition, source.Position, source.AngleRadians, sector, World, playerNumber);
        voodoo.IsVooDooDoll = true;
        voodoo.Velocity = source.Velocity;
        voodoo.PitchRadians = source.PitchRadians;
        voodoo.RollRadians = source.RollRadians;
        voodoo.Scale = source.Scale;
        voodoo.Alpha = source.Alpha;
        voodoo.Health = source.Health;
        voodoo.Flags = source.Flags;
        voodoo.ZDoomFlags = source.ZDoomFlags;
        voodoo.RenderStyle = source.RenderStyle;
        voodoo.ScriptTranslation = source.ScriptTranslation;
        voodoo.ScriptSpriteIndex = source.ScriptSpriteIndex;
        voodoo.ScriptFrame = source.ScriptFrame;
        voodoo.SpawnPoint = source.SpawnPoint;

        var armor = DefinitionComposer.GetByName(Inventory.ArmorClassName);
        if (armor != null)
            voodoo.Inventory.Add(armor, 0);

        VoodooDolls.Add(voodoo);
        AddEntityToList(voodoo);
        World.Link(voodoo);
        FinalizeEntity(voodoo, checkOnGround: true, zHeight: 0, initSpawn: false);
        voodoo.FrameState.SetFrameIndexNoAction(voodoo, source.FrameState.FrameIndex);
        PostProcessEntity(voodoo);

        int tid = source.ThingId;
        if (tid != NoTid)
            SetThingId(voodoo, tid);

        if (source.ScriptInstance != null)
        {
            voodoo.ScriptInstance = source.ScriptInstance;
            voodoo.ScriptInstance.NativeHost = voodoo;
            source.ScriptInstance = null;
        }

        source.LevelStatsCounted = false;
        DestroyInternal(source, notifyScriptDestroy: false);
        return voodoo;
    }

    public CameraPlayer CreateCameraPlayer(Entity spawnSpot)
    {
        EntityDefinition? playerDefinition = ResolvePlayerDefinition();
        if (playerDefinition == null)
        {
            Log.Error("Missing player definition class {0}, cannot create player", Constants.PlayerClass);
            throw new HelionException("Missing the default player class, should never happen");
        }

        Vec3D position = spawnSpot.Position;
        Sector sector = World.ToSubsector(position.X, position.Y).Sector;
        CameraPlayer player = new(0, playerDefinition, position, spawnSpot.AngleRadians, sector, World);
        return player;
    }

    private void AddRealPlayer(Player player)
    {
        RealPlayersByNumber.Set(player.PlayerNumber, player);
        Players.Add(player);
    }

    public void PopulateFrom(IMap map, LevelStats levelStats)
    {
        List<Entity> relinkEntities = [];
        var things = map.GetThings();
        World.DataCache.SetEntitiesForMapLoad(things.Count);

        foreach (IThing mapThing in things)
        {
            if (!ShouldSpawn(mapThing))
                continue;

            // Boom ports appear to ignore 14100
            if (mapThing.EditorNumber == (int)EditorId.MusicChangerStart)
                continue;

            var isMusicChanger = EditorIds.IsMusicChanger(mapThing.EditorNumber);
            var isAmbientSound = EditorIds.IsAmbientSound(mapThing.EditorNumber);
            EntityDefinition? definition;

            if (isMusicChanger)
                definition = DefinitionComposer.GetByName(Constants.MusicChanger);
            else if (isAmbientSound)
                definition = DefinitionComposer.GetByName(Constants.AmbientSound);
            else
                definition = DefinitionComposer.GetByID(mapThing.EditorNumber);

            if (definition == null)
            {
                 Log.Warn("Cannot find entity by editor number {0} at {1}", mapThing.EditorNumber, mapThing.Position.XY);
                continue;
            }

            if (definition.IsType("RandomSpawner") && !definition.HasScriptRandomSpawnerLogic)
            {
                definition = ResolveRandomSpawnerDefinition(definition);
                if (definition == null)
                    continue;
            }

            if (!definition.SpawnState.HasValue && !definition.HasScriptRandomSpawnerLogic)
                continue;

            if ((World.Config.Game.NoMonsters || World.Config.Game.NoMonstersLevel) && definition.Flags.CountKill())
                continue;

            var angleRadians = MathHelper.ToRadians(mapThing.Angle);
            var position = mapThing.Position;
            // position.Z is the potential zHeight variable, not the actual z position. We need to pass it to Create to ensure the zHeight is set
            var entity = Create(definition, position, position.Z, angleRadians, mapThing.ThingId, mapThing.Args, initSpawn: true, editorId: mapThing.EditorNumber);
            entity.Special = mapThing.Special;
            entity.Gravity = mapThing.Gravity;

            entity.UserProperties = mapThing.GetUserProperties();

            if (mapThing.Alpha.HasValue)
                entity.Alpha = mapThing.Alpha.Value;

            if (mapThing.Flags.Ambush)
                entity.Flags.SetAmbush(mapThing.Flags.Ambush);
            if (mapThing.Flags.Friendly)
            {
                entity.Flags.SetFriendly(mapThing.Flags.Friendly);
                if (!mapThing.Health.HasValue && (entity.Flags.CountKill() || entity.Flags.IsMonster() || entity.Definition.Flags.CountKill() || entity.Definition.Flags.IsMonster()))
                {
                    int scaledFriendlyHp = entity.GetSkillScaledSpawnHealth();
                    entity.Health = scaledFriendlyHp;
                    entity.ScriptSpawnHealthOverride = scaledFriendlyHp != entity.Definition.Properties.Health ? scaledFriendlyHp : 0;
                }
            }
            if (mapThing.Flags.Invisible)
                entity.Flags.SetInvisible(mapThing.Flags.Invisible);
            if (mapThing.Flags.CountKill)
                entity.Flags.SetCountKill(mapThing.Flags.CountKill);
            if (mapThing.Flags.CountItem)
                entity.Flags.SetCountItem(mapThing.Flags.CountItem);
            if (mapThing.Flags.Dormant)
                entity.Flags.SetDormant(mapThing.Flags.Dormant);
            if (mapThing.Health.HasValue)
            {
                entity.Health = mapThing.Health.Value;
                if (mapThing.Health.Value > 0)
                    entity.ScriptSpawnHealthOverride = mapThing.Health.Value;
            }

            if (entity.Flags.CountKill() && !entity.Flags.Friendly())
                levelStats.TotalMonsters++;
            if (entity.Flags.CountItem())
                levelStats.TotalItems++;
            entity.LevelStatsCounted = true;

            if (mapThing.Flags.CountSecret)
            {
                entity.Flags.SetCountSecret(mapThing.Flags.CountSecret);
                levelStats.TotalSecrets++;
            }

            if (entity.FrameState.Frame.Ticks > 0)
                entity.FrameState.SetTics((World.Random.NextByte() % entity.FrameState.Frame.Ticks) + 1);

            if (!entity.Flags.ActLikeBridge() && ZHeightSet(position.Z))
                relinkEntities.Add(entity);

            if (isMusicChanger)
                SetThingId(entity, mapThing.EditorNumber - (int)EditorId.MusicChangerStart);
        }

        //Relink entities with a z-height only, this way they can properly stack with other things in the map now that everything exists
        for (int i = 0; i < relinkEntities.Count; i++)
        {
            var relink = relinkEntities[i];
            relink.UnlinkFromWorld();
            World.Link(relink);
            relink.PrevPosition = relinkEntities[i].Position;
        }
    }

    public WorldModelPopulateResult PopulateFrom(WorldModel worldModel)
    {
        var maxEntityId = 0;
        World.DataCache.SetEntitiesForMapLoad(worldModel.Entities.Count + worldModel.Players.Count);
        List<Player> players = new(worldModel.Players.Count);
        Dictionary<int, EntityModelPair> entities = new(worldModel.Entities.Count + worldModel.Players.Count);

        // Entities are serialized backwards because of the linked list implementation
        for (int i = worldModel.Entities.Count - 1; i >= 0; i--)
        {
            var entityModel = worldModel.Entities[i];
            if (entityModel.Id > maxEntityId)
                maxEntityId = entityModel.Id;
            var definition = DefinitionComposer.GetByExactName(entityModel.Name);
            if (definition == null)
            {
                Log.Error($"Failed to find entity definition for:{entityModel.Name}");
                continue;
            }

            Entity entity;
            if (definition.Type == EntityType.AmbientSound)
            {
                entity = CreateAmbientSound(entityModel.Id, entityModel.ThingId, definition, default, 0, Sector.Default, World, (int)EditorId.AmbientSoundEnd, entityModel.Args);
                entity.Set(-1, entityModel, definition, World);

            }
            else
            {
                int index = World.DataCache.EntityLength++;
                entity = World.DataCache.Entities[index];
                entity.Set(index, entityModel, definition, World);
            }

            AddEntityToList(entity);
            entities.Add(entityModel.Id, new(entityModel, entity));
        }

        for (int i = 0; i < worldModel.Players.Count; i++)
        {
            var playerModel = worldModel.Players[i];
            if (playerModel.Id > maxEntityId)
                maxEntityId = playerModel.Id;
            bool isVoodooDoll = players.Any(x => x.PlayerNumber == playerModel.Number);
            Player? player = CreatePlayerFromModel(playerModel, entities, isVoodooDoll);
            if (player == null)
            {
                Log.Error($"Failed to create player {playerModel.Name}.");
                continue;
            }
            players.Add(player);
            player.SpawnPoint.X = playerModel.SpawnPointX;
            player.SpawnPoint.Y = playerModel.SpawnPointY;
            player.SpawnPoint.Z = playerModel.SpawnPointZ;
        }

        Dictionary<int, bool>? legacyUsesMasterCache = worldModel.HasMasterPointers ? null : [];
        for (int i = 0; i < worldModel.Entities.Count; i++)
        {
            var entityModel = worldModel.Entities[i];
            if (!entities.TryGetValue(entityModel.Id, out var entity))
                continue;

            if (entityModel.Owner.HasValue)
            {
                if (entities.TryGetValue(entityModel.Owner.Value, out var entityOwner))
                    entity.Entity.SetOwner(entityOwner.Entity);
            }

            if (entityModel.Target.HasValue)
            {
                if (entities.TryGetValue(entityModel.Target.Value, out var entityTarget))
                    entity.Entity.SetTarget(entityTarget.Entity);
            }

            if (entityModel.Master.HasValue)
            {
                if (entities.TryGetValue(entityModel.Master.Value, out var entityMaster))
                    entity.Entity.SetMaster(entityMaster.Entity);
            }
            else if (legacyUsesMasterCache != null && entityModel.Owner.HasValue &&
                     entities.TryGetValue(entityModel.Owner.Value, out var legacyOwner))
            {
                int defId = entity.Entity.Definition.Id;
                if (!legacyUsesMasterCache.TryGetValue(defId, out bool usesMaster))
                {
                    usesMaster = DefinitionUsesMasterPointer(entity.Entity.Definition);
                    legacyUsesMasterCache[defId] = usesMaster;
                }
                if (usesMaster)
                    entity.Entity.SetMaster(legacyOwner.Entity);
            }

            if (entityModel.Tracer.HasValue)
            {
                if (entities.TryGetValue(entityModel.Tracer.Value, out var tracerTarget))
                    entity.Entity.SetTracer(tracerTarget.Entity);
            }

            entity.Entity.SpawnPoint.X = entity.Model.SpawnPointX;
            entity.Entity.SpawnPoint.Y = entity.Model.SpawnPointY;
            entity.Entity.SpawnPoint.Z = entity.Model.SpawnPointZ;
        }

        EntityCount = worldModel.Entities.Count;
        World.DataCache.EntityId = maxEntityId + 1;
        return new WorldModelPopulateResult(players, entities);
    }

    private bool DefinitionUsesMasterPointer(EntityDefinition definition)
    {
        if (definition.States.Labels.Count == 0)
            return false;

        var frames = World.ArchiveCollection.EntityFrameTable.Frames;
        int frameCount = frames.Count;
        HashSet<int>? visited = null;
        foreach (int startIdx in definition.States.Labels.Values)
        {
            int idx = startIdx;
            int steps = 0;
            while (idx >= 0 && idx < frameCount && steps < 256)
            {
                if (visited != null && !visited.Add(idx))
                    break;

                var frame = frames[idx];
                if (frame.IsNullFrame)
                    break;

                if (EntityActionFunctions.IsMasterPointerAction(frame.ActionFunction))
                    return true;

                var argValues = frame.Args.Values;
                for (int a = 0; a < argValues.Count; a++)
                {
                    if (argValues[a] is string s && s.Contains("AAPTR_MASTER", StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                if (frame.BranchType is ActorStateBranch.Stop or ActorStateBranch.Fail or ActorStateBranch.Wait)
                    break;

                int next = frame.NextFrameIndex;
                if (next == idx)
                    break;

                visited ??= [idx];
                idx = next;
                steps++;
            }
        }

        return false;
    }

    private void AddEntityToList(Entity entity)
    {
        if (Head == null)
        {
            Head = entity;
        }
        else
        {
            entity.Next = Head;
            Head.Previous = entity;
            Head = entity;
        }

        if (entity.Definition != null)
            IncrementDefinitionEntityCount(entity.Definition.Id);
        AddToActiveTickList(entity);
    }

    public void FinalizeFromWorldLoad(WorldModelPopulateResult result)
    {
        for (var entity = Head; entity != null; entity = entity.Next)
        {
            World.Link(entity);
            bool? setOnGround = null;

            if (result.Entities.TryGetValue(entity.Id, out var pair))
            {
                entity.HighestFloorSector = GetValidSector(World, entity.Sector, pair.Model.HighSec);
                entity.LowestCeilingSector = GetValidSector(World, entity.Sector, pair.Model.LowSec);
                entity.HighestFloorZ = entity.HighestFloorSector.ToFloorZ(entity.Position);
                entity.LowestCeilingZ = entity.LowestCeilingSector.ToCeilingZ(entity.Position);

                entity.HighestFloorObject = GetBoundingObject(result, entity.HighestFloorSector, pair.Model.HighEntity, out var highFloorEntity);
                entity.LowestCeilingObject = GetBoundingObject(result, entity.LowestCeilingSector, pair.Model.LowEntity, out var lowCeilEntity);
                if (highFloorEntity != null)
                    entity.SetHighestFloorEntity(highFloorEntity);
                if (lowCeilEntity != null)
                    entity.SetLowestCeilingEntity(lowCeilEntity);

                entity.Position = new Vec3D(pair.Model.Box.CenterX, pair.Model.Box.CenterY, pair.Model.Box.CenterZ);
                setOnGround = pair.Model.OnGround;

                EnsureIntersectSectorLinked(entity, entity.HighestFloorSector);
                EnsureIntersectSectorLinked(entity, entity.LowestCeilingSector);
            }

            PostProcessEntity(entity);
            FinalizeEntity(entity, false, initSpawn: false);
            entity.LevelStatsCounted = true;
            if (setOnGround != null)
                entity.OnGround = setOnGround.Value;

            if (entity.Definition.Type == EntityType.MusicChanger)
                MusicChangers.Add(entity);
        }

        // The linked list is backwards so the starts have to be reversed
        SpawnLocations.ReversePlayerStarts();
    }

    private static void EnsureIntersectSectorLinked(Entity entity, Sector sector)
    {
        if (entity.Id < 0)
            return;

        for (int i = entity.IntersectSectors.Length - 1; i >= 0; i--)
        {
            if (entity.IntersectSectors[i].Sector == sector)
                return;
        }

        entity.IntersectSectors.Add(new IntersectSectorNode(sector, sector.Link(entity)));
    }

    public Player? GetRealPlayer(int playerNumber)
    {
        RealPlayersByNumber.TryGetValue(playerNumber, out var player);
        return player;
    }

    public int GetRealPlayerCount()
    {
        int count = 0;
        foreach (var player in Players)
        {
            var check = GetRealPlayer(player.PlayerNumber);
            if (check != null)
                count++;
        }
        return count;
    }

    private IFloorCeilingAnchor GetBoundingObject(WorldModelPopulateResult result, Sector sector, int? entityId, out Entity? entity)
    {
        entity = null;
        if (!entityId.HasValue)
            return sector;

        if ((entityId & EntityModel.Sector3DEntityFlag) != 0)
        {
            int sectorId = entityId.Value & ~EntityModel.Sector3DEntityFlag;
            if (World.SpecialManager.Sectors3D.TryGetValue(sectorId, out var sector3D))
            {
                entity = sector3D.GetSectorEntity3D();
                return entity;
            }

            return sector;
        }

        if ((entityId & EntityModel.MidTexEntityFlag) != 0)
        {
            int lineId = entityId.Value & ~EntityModel.MidTexEntityFlag;
            if (!World.IsLineIdValid(lineId))
                return sector;

            var line = World.Lines[lineId];
            if (!line.Flags.Blocking.MidTex3D)
                return sector;

            entity = World.Lines[lineId].GetMidTexEntity(World);
            return entity;
        }

        if (!result.Entities.TryGetValue(entityId.Value, out var pair))
            return sector;

        entity = pair.Entity;
        return pair.Entity;
    }

    private static Sector GetValidSector(IWorld world, Sector sector, int? id)
    {
        if (!id.HasValue || !world.IsSectorIdValid(id.Value))
            return sector;

        return world.Sectors[id.Value];
    }

    private Player? CreatePlayerFromModel(PlayerModel playerModel, Dictionary<int, EntityModelPair> entities, bool isVoodooDoll)
    {
        var playerDefinition = DefinitionComposer.GetByExactName(playerModel.Name);
        if (playerDefinition != null)
        {
            var player = new Player();
            int index = World.DataCache.EntityLength++;
            World.DataCache.Entities[index] = player;
            player.Set(index, playerModel, entities, playerDefinition, World);
            player.IsVooDooDoll = isVoodooDoll;

            AddEntityToList(player);
            entities.Add(player.Id, new(playerModel, player));

            if (isVoodooDoll)
            {
                VoodooDolls.Add(player);
                return player;
            }

            string basePlayerClassName = !string.IsNullOrEmpty(playerModel.UnmorphedPlayerClass)
                ? playerModel.UnmorphedPlayerClass
                : playerDefinition.Name;
            if (!basePlayerClassName.Equals(Constants.PlayerClass, StringComparison.OrdinalIgnoreCase))
                World.Config.Game.SelectedPlayerClass = basePlayerClassName;

            AddRealPlayer(player);
            return player;
        }

        return null;
    }

    private bool ShouldSpawn(IThing mapThing)
    {
        // Ignore difficulty on spawns...
        if ((mapThing.EditorNumber > 0 && mapThing.EditorNumber < 5) || mapThing.EditorNumber == 1)
            return true;

        if (!World.ShouldSpawn(mapThing))
            return false;

        return (SkillLevel)World.SkillDefinition.SpawnFilter switch
        {
            SkillLevel.VeryEasy => mapThing.Flags.Skill1,
            SkillLevel.Easy => mapThing.Flags.Skill2,
            SkillLevel.Medium => mapThing.Flags.Skill3,
            SkillLevel.Hard => mapThing.Flags.Skill4,
            SkillLevel.Nightmare => mapThing.Flags.Skill5,
            _ => false,
        };
    }

    private static double GetPositionZ(Sector sector, in Vec3D position, double zHeight)
    {
        if (ZHeightSet(zHeight))
            return zHeight + sector.ToFloorZ(position);

        return position.Z;
    }

    private static void FinalizeEntity(Entity entity, bool checkOnGround, double zHeight = 0, bool initSpawn = true)
    {
        if (initSpawn)
        {
            if (entity.Flags.SpawnCeiling() || entity.CeilingHugger)
            {
                // Need to always use Doom's old height here.
                double height = entity.GetClampHeight();
                double offset = ZHeightSet(zHeight) ? -zHeight : 0;
                entity.Position.Z = entity.Sector.ToCeilingZ(entity.Position) - height + offset;
            }
            else if (entity.FloorHugger)
            {
                entity.Position.Z = entity.Sector.ToFloorZ(entity.Position);
            }
        }

        if (checkOnGround)
            entity.CheckOnGround();
        entity.ResetInterpolation();
    }

    private void FinishCreatingEntity(Entity entity, double zHeight, bool clamp, bool checkOnGround, bool initSpawn, Action<Entity>? beforeInit = null, bool skipNoDelay = false)
    {
        AddEntityToList(entity);

        if (clamp)
            World.LinkClamped(entity);
        else
            World.Link(entity);

        FinalizeEntity(entity, checkOnGround, zHeight, initSpawn);
                
        entity.SpawnPoint = entity.Position;

        if (WorldStatic.MirrorCorpse && !entity.Flags.DontMirrorCorpse() &&
            (entity.Definition.Type == EntityType.BulletPuff || entity.Definition.Type == EntityType.Blood || entity.Flags.Corpse())
            && (World.SecondaryRandom.NextByte() & 1) != 0)
        {
            entity.Flags.FlipMirror();
        }

        // Match GZDoom spawn lifecycle:
        // 1. Place actor on SpawnState without executing actions yet.
        // 2. Apply caller pre-initialization (Target/Master/Tracer/Owner/Angle/Velocity/Friendly/etc. from SpawnBlood/A_SpawnItemEx).
        // 3. Apply skill MonsterHealth / FriendlyHealth scaling so PostBeginPlay and SpawnHealth() observe final scaled HP.
        // 4. Run PostProcessEntity and ZScript BeginPlay/PostBeginPlay/WorldThingSpawned.
        // 5. Execute ZDoom's NoDelay Spawn action only after pointers and BeginPlay/PostBeginPlay have run.
        int spawnIdx = entity.Definition.SpawnState ?? -1;
        bool hasNoDelay = !skipNoDelay && spawnIdx >= 0 && spawnIdx < WorldStatic.Frames.Count && WorldStatic.Frames[spawnIdx].Properties.NoDelay;
        if (spawnIdx >= 0)
            entity.FrameState.SetFrameIndexNoAction(entity, spawnIdx);

        beforeInit?.Invoke(entity);
        if (entity.IsDisposed)
            return;

        if (entity.Health == entity.Definition.Properties.Health &&
            (entity.Flags.CountKill() || entity.Flags.IsMonster() || entity.Definition.Flags.CountKill() || entity.Definition.Flags.IsMonster()))
        {
            int scaledHealth = entity.GetSkillScaledSpawnHealth();
            entity.Health = scaledHealth;
            entity.ScriptSpawnHealthOverride = scaledHealth != entity.Definition.Properties.Health ? scaledHealth : 0;
        }

        if (entity.Definition.Type == EntityType.MusicChanger)
            MusicChangers.Add(entity);

        if (!initSpawn)
        {
            if (entity.Flags.CountKill() && !entity.Flags.Friendly())
                World.LevelStats.TotalMonsters++;
            if (entity.Flags.CountItem())
                World.LevelStats.TotalItems++;
            entity.LevelStatsCounted = true;
        }

        PostProcessEntity(entity);
        World.ZScriptRuntime?.OnEntityCreated(entity);
        if (entity.IsDisposed)
            return;

        if (hasNoDelay && entity.FrameState.FrameIndex == spawnIdx)
            entity.FrameState.SetFrameIndex(entity, spawnIdx);
    }

    public int GetCorpseQueueLimit()
    {
        if (World.ZScriptRuntime != null &&
            World.ZScriptRuntime.TryGetCVar("sv_corpsequeuesize", out var cv))
        {
            return cv.IntValue;
        }

        if (World.Config.TryGetSavedCVarValue("sv_corpsequeuesize", out string savedVal) &&
            int.TryParse(savedVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return DefaultCorpseQueueLimit;
    }

    public void QueueCorpse(Entity entity)
    {
        if (entity.IsPlayer || entity.IsDisposed)
            return;

        int limit = GetCorpseQueueLimit();
        if (limit <= 0)
            return;

        int id = entity.Id;
        if (!m_corpseQueueSeq.ContainsKey(id))
        {
            int seq = ++m_nextCorpseSeq;
            m_corpseQueueSeq[id] = seq;
            m_corpseQueue.Enqueue((entity, id, seq));
        }

        TrimCorpseQueue(keepEntity: entity);
    }

    public void TrimCorpseQueue(Entity? keepEntity = null)
    {
        int limit = GetCorpseQueueLimit();
        if (limit <= 0)
            return;

        PruneCorpseQueueHead();

        while (m_corpseQueueSeq.Count > limit && m_corpseQueue.Count > 0)
        {
            var oldest = m_corpseQueue.Dequeue();
            if (!m_corpseQueueSeq.TryGetValue(oldest.Id, out int currentSeq) || currentSeq != oldest.Seq)
                continue;

            m_corpseQueueSeq.Remove(oldest.Id);
            if (!oldest.Entity.IsDisposed &&
                oldest.Entity.Id == oldest.Id &&
                !ReferenceEquals(oldest.Entity, keepEntity) &&
                (!oldest.Entity.Flags.CountKill() || oldest.Entity.IsDead()) &&
                !oldest.Entity.IsPlayer)
            {
                Destroy(oldest.Entity);
            }
        }
    }

    private void PruneCorpseQueueHead()
    {
        while (m_corpseQueue.Count > 0)
        {
            var peek = m_corpseQueue.Peek();
            if (!m_corpseQueueSeq.TryGetValue(peek.Id, out int curSeq) || curSeq != peek.Seq)
            {
                m_corpseQueue.Dequeue();
                continue;
            }
            if (peek.Entity.IsDisposed || peek.Entity.Id != peek.Id)
            {
                m_corpseQueue.Dequeue();
                m_corpseQueueSeq.Remove(peek.Id);
                continue;
            }
            break;
        }
    }

    public void PopulateCorpseQueueIds(List<int> target)
    {
        target.Clear();
        PruneCorpseQueueHead();
        if (m_corpseQueueSeq.Count == 0)
            return;

        target.EnsureCapacity(m_corpseQueueSeq.Count);
        foreach (var entry in m_corpseQueue)
        {
            if (m_corpseQueueSeq.TryGetValue(entry.Id, out int curSeq) &&
                curSeq == entry.Seq &&
                !entry.Entity.IsDisposed &&
                entry.Entity.Id == entry.Id)
            {
                target.Add(entry.Id);
            }
        }
    }

    public void RestoreCorpseQueue(IList<int>? savedCorpseQueueIds, WorldModelPopulateResult result)
    {
        m_corpseQueue.Clear();
        m_corpseQueueSeq.Clear();
        m_nextCorpseSeq = 0;

        if (savedCorpseQueueIds != null)
        {
            for (int i = 0; i < savedCorpseQueueIds.Count; i++)
            {
                int id = savedCorpseQueueIds[i];
                if (m_corpseQueueSeq.ContainsKey(id))
                    continue;
                if (!result.Entities.TryGetValue(id, out var pair))
                    continue;

                var entity = pair.Entity;
                if (entity.IsDisposed || entity.IsPlayer)
                    continue;

                int seq = ++m_nextCorpseSeq;
                m_corpseQueueSeq[id] = seq;
                m_corpseQueue.Enqueue((entity, id, seq));
            }

            TrimCorpseQueue();
            return;
        }

        // Legacy savegame without persisted CorpseQueueIds: adopt existing resting A_QueueCorpse
        // gore/corpse entities in ID order (oldest first) so accumulated pre-fix orphans trim cleanly.
        List<Entity>? orphans = null;
        for (var entity = Head; entity != null; entity = entity.Next)
        {
            if (!IsAdoptableOrphanedQueuedCorpse(entity))
                continue;

            orphans ??= new List<Entity>(256);
            orphans.Add(entity);
        }

        if (orphans == null || orphans.Count == 0)
            return;

        orphans.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        for (int i = 0; i < orphans.Count; i++)
        {
            var entity = orphans[i];
            int seq = ++m_nextCorpseSeq;
            m_corpseQueueSeq[entity.Id] = seq;
            m_corpseQueue.Enqueue((entity, entity.Id, seq));
        }

        TrimCorpseQueue();
    }

    private static bool IsAdoptableOrphanedQueuedCorpse(Entity entity)
    {
        if (entity.IsDisposed || entity.IsPlayer || entity.ThingId != NoTid)
            return false;

        var def = entity.Definition;
        if (!def.HasQueueCorpseState || def.IsInventory || entity.Flags.Special())
            return false;

        if (entity.Flags.CountKill() || entity.Flags.IsMonster() || def.IsMapPlaceable)
            return entity.IsDead();

        // Skip active mid-air projectiles that haven't reached their resting/death state yet.
        if (entity.Flags.Missile() && entity.FrameState.Frame.Ticks >= 0)
            return false;

        return true;
    }

    public bool ShouldSweepPermanentCasings()
    {
        if (!TryGetModCVarInt("bd_infinitecasings", out int infiniteCasings))
            return false;

        if (infiniteCasings == 0)
            return true;

        if (TryGetModCVarInt("zdoombrutaljanitor", out int serverJanitor) && serverJanitor != 0)
            return true;

        if (TryGetModCVarInt("bd_lowgraphicsmode", out int clientJanitor) && clientJanitor != 0)
            return true;

        return false;
    }

    public int SweepPermanentCasingsIfDisabled()
    {
        if (!ShouldSweepPermanentCasings())
            return 0;

        List<Entity>? toDestroy = null;
        for (var entity = Head; entity != null; entity = entity.Next)
        {
            if (!IsSweepablePermanentCasing(entity))
                continue;

            toDestroy ??= new List<Entity>(64);
            toDestroy.Add(entity);
        }

        if (toDestroy == null || toDestroy.Count == 0)
            return 0;

        for (int i = 0; i < toDestroy.Count; i++)
        {
            var entity = toDestroy[i];
            if (!entity.IsDisposed)
                Destroy(entity);
        }

        return toDestroy.Count;
    }

    private bool TryGetModCVarInt(string name, out int value)
    {
        value = 0;
        if (!World.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(name, out var entry))
            return false;

        string raw = WorldBase.ResolveCVarInfoValue(World, entry);
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            value = parsed;
            return true;
        }

        if (bool.TryParse(raw, out bool b))
        {
            value = b ? 1 : 0;
            return true;
        }

        return true;
    }

    private static bool IsSweepablePermanentCasing(Entity entity)
    {
        if (entity.IsDisposed || entity.IsPlayer || entity.ThingId != NoTid)
            return false;

        var def = entity.Definition;
        if (def.IsInventory || def.IsMapPlaceable || entity.Flags.Special() || entity.Flags.CountKill() || entity.Flags.IsMonster())
            return false;

        // Skip airborne/bouncing casings that haven't settled into their Death/resting state yet.
        if (entity.Flags.Missile() && entity.FrameState.Frame.Ticks >= 0)
            return false;

        if (def.HasCasingCleanupState)
        {
            // Newly landed casings spawned while cleanup is active already hold LowGraphicsMode
            // and will self-destruct on their normal ~200-tic timer; only sweep pre-existing
            // permanent casings that settled without LowGraphicsMode.
            return entity.GetActorInventoryCount("LowGraphicsMode") == 0;
        }

        // Brutal Doom v21's EmptyRocketChamber and EmptyCell omit BDCheckJanitor/BDCheckJanitor2
        // and loop in Death indefinitely even when bd_infinitecasings is disabled.
        return def.Name.Equals("EmptyRocketChamber", StringComparison.OrdinalIgnoreCase) ||
               def.Name.Equals("EmptyCell", StringComparison.OrdinalIgnoreCase);
    }

    public void DeQueueCorpse(Entity entity)
    {
        if (m_corpseQueueSeq.Count == 0)
            return;

        m_corpseQueueSeq.Remove(entity.Id);
    }

    private void PostProcessEntity(Entity entity)
    {
        SpawnLocations.AddPossibleSpawnLocation(entity);

        if (entity.Definition.IsPlayerPawn && !entity.IsPlayer)
            NonPlayerPawns.Add(entity);

        if (entity.PlayerObj != null && !entity.PlayerObj.IsVooDooDoll && entity.PlayerObj.PlayerState != PlayerState.Ignore &&
            entity.ThingId == NoTid && entity.ThingIdNode == null)
            AddToThingLookup(entity, 0);

        if (entity.Flags.IsTeleportSpot())
            TeleportSpots.AddLast(entity);
        if (entity.Definition.IsSpotlight && !Spotlights.Contains(entity))
            Spotlights.Add(entity);

        if (entity.Definition.IsDynamicLight && !DynamicLights.Contains(entity))
            DynamicLights.Add(entity);

        if ((entity.Definition.IsDynamicLight && !entity.Definition.IsSpotlight) ||
            DefinitionHasGldefsLight(entity.Definition))
        {
            RegisterDynamicLightEntity(entity);
        }
    }

    public void RegisterDynamicLightEntity(Entity entity)
    {
        if (entity.IsDisposed || entity.DynamicLightListIndex >= 0)
            return;
        entity.DynamicLightListIndex = DynamicLightEntities.Count;
        DynamicLightEntities.Add(entity);
    }

    public void UnregisterDynamicLightEntity(Entity entity)
    {
        int idx = entity.DynamicLightListIndex;
        if (idx < 0)
            return;
        int last = DynamicLightEntities.Count - 1;
        if ((uint)idx <= (uint)last && ReferenceEquals(DynamicLightEntities[idx], entity))
        {
            if (idx != last)
            {
                var moved = DynamicLightEntities[last];
                DynamicLightEntities[idx] = moved;
                moved.DynamicLightListIndex = idx;
            }
            DynamicLightEntities.RemoveAt(last);
        }
        entity.DynamicLightListIndex = -1;
    }

    private bool DefinitionHasGldefsLight(EntityDefinition def)
    {
        if (def.HasGldefsLightCache >= 0)
            return def.HasGldefsLightCache != 0;

        var gldefs = World.ArchiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasDynamicLights)
        {
            def.HasGldefsLightCache = 0;
            return false;
        }

        if (gldefs.ObjectLights.ContainsKey(def.Name))
        {
            def.HasGldefsLightCache = 1;
            return true;
        }

        foreach (string parent in def.ParentClassNames)
        {
            if (gldefs.ObjectLights.ContainsKey(parent))
            {
                def.HasGldefsLightCache = 1;
                return true;
            }
        }

        // Check if any state belonging to this actor definition references Light("...")
        var frames = WorldStatic.Frames;
        if (def.States.Labels.Count > 0)
        {
            foreach (int startIdx in def.States.Labels.Values)
            {
                int idx = startIdx;
                for (int steps = 0; steps < 64 && (uint)idx < (uint)frames.Count; steps++)
                {
                    var fr = frames[idx];
                    if (!string.IsNullOrEmpty(fr.Properties.Light))
                    {
                        def.HasGldefsLightCache = 1;
                        return true;
                    }
                    if (fr.NextFrameIndex == idx || fr.NextFrameIndex == Constants.NullFrameIndex)
                        break;
                    idx = fr.NextFrameIndex;
                }
            }
        }

        def.HasGldefsLightCache = 0;
        return false;
    }

    private void AddToThingLookup(Entity entity, int thingId)
    {
        if (TidToEntity.TryGetValue(thingId, out var entities))
        {
            entity.ThingIdNode = entities.Add(entity);
        }
        else
        {
            var list = new LinkableList<Entity>();
            entity.ThingIdNode = list.Add(entity);
            TidToEntity.Add(thingId, list);
        }
    }

    public void SetThingId(Entity entity, int thingId)
    {
        if (entity.ThingId == thingId)
            return;

        RemoveEntityFromThingLookup(entity);

        entity.SetThingIdWithoutAddingToList(thingId);

        if (entity.ThingId != NoTid || (entity.PlayerObj != null && !entity.PlayerObj.IsVooDooDoll && entity.PlayerObj.PlayerState != PlayerState.Ignore))
            AddToThingLookup(entity, entity.ThingId);
    }

    public void ClearThingId(Entity entity)
    {
        RemoveEntityFromThingLookup(entity);
        entity.SetThingIdWithoutAddingToList(NoTid);
    }

    private Player CreatePlayerEntity(int playerNumber, EntityDefinition definition, Vec3D position, double zHeight, double angle,
        bool isVoodooDoll = false, bool addToPlayers = false)
    {
        Sector sector = World.ToSubsector(position.X, position.Y).Sector;
        position.Z = GetPositionZ(sector, position, zHeight);
        var player = World.DataCache.GetPlayer(0, definition, position, angle, sector, World, playerNumber);
        player.IsVooDooDoll = isVoodooDoll;

        var armor = DefinitionComposer.GetByName(Inventory.ArmorClassName);
        if (armor != null)
            player.Inventory.Add(armor, 0);

        if (isVoodooDoll)
        {
            VoodooDolls.Add(player);
        }
        else if (addToPlayers)
        {
            AddRealPlayer(player);
        }
        else if (playerNumber >= 0 && playerNumber < Players.Count)
        {
            Players[playerNumber] = player;
            RealPlayersByNumber.Set(player.PlayerNumber, player);
        }

        FinishCreatingEntity(player, zHeight, false, true, true);
        return player;
    }

    public void Dispose()
    {
        ClearEntities();
        GC.SuppressFinalize(this);
    }

    public void UpdateTo(IWorld world)
    {
        World = world;
        DefinitionComposer = world.ArchiveCollection.EntityDefinitionComposer;
        ClearEntities();
        SpawnLocations.UpdateTo(world);
        TidToEntity.Clear();
        Players.Clear();
        RemovedPlayers.Clear();
        VoodooDolls.Clear();
        NonPlayerPawns.Clear();
        MusicChangers.Clear();
        Spotlights.Clear();
        DynamicLights.Clear();
        for (int i = 0; i < DynamicLightEntities.Count; i++)
            DynamicLightEntities[i].DynamicLightListIndex = -1;
        DynamicLightEntities.Clear();
        RealPlayersByNumber.SetAll(null);
        ActivatorLookup.Clear();
        m_activeLoadLookup = null;
        TeleportSpots.Clear();
    }

    private void ClearEntities()
    {
        m_corpseQueue.Clear();
        m_corpseQueueSeq.Clear();
        m_nextCorpseSeq = 0;
        NonPlayerPawns.Clear();
        TickNextEntity = null;
        ActiveTickHead = null;
        ActiveTickNextEntity = null;
        ActiveTickCount = 0;
        Array.Clear(m_entityCountByDefId);
        IsTickingEntities = false;
        FreshSpawnEntities.Clear();
        Array.Clear(m_tickWheelHeads);
        TickWheelNextEntity = null;
        CurrentTickingWheelEntity = null;
        TickWheelCount = 0;
        m_wheelTick = 0;
        if (IdleLookNearCount > 0)
            Array.Clear(m_idleLookNearEntities, 0, IdleLookNearCount);
        if (IdleLookFarCount > 0)
            Array.Clear(m_idleLookFarEntities, 0, IdleLookFarCount);
        if (IdleLookRejectCount > 0)
            Array.Clear(m_idleLookRejectEntities, 0, IdleLookRejectCount);
        IdleLookNearCount = 0;
        IdleLookFarCount = 0;
        IdleLookRejectCount = 0;
        m_idleLookNearUnionMask = 0;
        m_idleLookFarUnionMask = 0;
        var entity = Head;
        Entity? nextEntity;
        while (entity != null)
        {
            nextEntity = entity.Next;
            entity.Dispose();
            entity = nextEntity;
        }
    }
}
