using Helion.ACS;
using Helion.Audio;
using Helion.Dehacked;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Maps;
using Helion.Maps.Components;
using Helion.Maps.Shared;
using Helion.Maps.Specials;
using Helion.Maps.Specials.Compatibility;
using Helion.Maps.Specials.Vanilla;
using Helion.Maps.Specials.ZDoom;
using Helion.Models;
using Helion.Render.OpenGL.Renderers.Legacy.World;
using Helion.Render.OpenGL.Renderers.Legacy.World.Primitives;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.Compatibility;
using Helion.Resources.Definitions.Locks;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.MusInfo;
using Helion.Resources.Definitions.SoundInfo;
using Helion.Resources.IWad;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Container;
using Helion.Util.Extensions;
using Helion.Util.Loggers;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.Util.Timing;
using Helion.World.Blockmap;
using Helion.World.Bsp;
using Helion.World.Cheats;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry;
using Helion.World.Geometry.Islands;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Geometry.Sides;
using Helion.World.Geometry.Walls;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Physics;
using Helion.World.Physics.Blockmap;
using Helion.World.Sound;
using Helion.World.Special;
using Helion.World.Special.Specials;
using Helion.World.Static;
using Helion.World.Stats;
using Helion.World.Util;
using Helion.ZScript.Runtime;
using Helion.ZScript.Serialization;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Helion.Dehacked.DehackedDefinition;
using static Helion.Util.Assertion.Assert;

namespace Helion.World;

public abstract partial class WorldBase : IWorld
{
    // Min/max tangent of 80 degrees
    private const double MaxPitch = 5.67128;
    private const double MinPitch = -5.67128;

    private static BlockMap? LastBlockMap;
    private static BlockMap? LastRenderBlockMap;
    private static uint[]? LastBspBlockmapNodeIndices;
    private static Dimension LastBspBlockmapDimensions;
    private static Vec2D LastBspBlockmapOrigin;

    private static WorldSoundManager? LastWorldSoundManager;
    private static EntityManager? LastEntityManager;
    private static PhysicsManager? LastPhysicManager;
    private static SpecialManager? LastSpecialManager;
    private static DynamicArray<StructLine> LastStructLines = new();

    public event EventHandler<LevelChangeEvent>? LevelExit;
    public event EventHandler? LevelExiting;
    public event EventHandler? WorldPaused;
    public event EventHandler? WorldResumed;
    public event EventHandler? ClearConsole;
    public event EventHandler? OnResetInterpolation;
    public event EventHandler<SectorPlane>? SectorMoveStart;
    public event EventHandler<SectorPlane>? SectorMoveComplete;
    public event EventHandler<SectorPlane>? SectorMove;
    public event EventHandler<SectorPlane>? SectorPlaneTransformed;
    public event EventHandler<SideTextureEvent>? SideTextureChanged;
    public event EventHandler<PlaneTextureEvent>? PlaneTextureChanged;
    public event EventHandler<Sector>? SectorLightChanged;
    public event EventHandler<Sector>? SectorColorMapChanged;
    public event EventHandler<SectorFogEvent>? SectorFogColorChanged;
    public event EventHandler<PlayerMessageEvent>? PlayerMessage;
    public event EventHandler<MusicChangeEvent>? OnMusicChanged;
    public event EventHandler? OnTick;
    public event EventHandler? OnDestroying;

    private static int StaticId;
    public abstract WorldType WorldType { get; }
    public int Id { get; } = StaticId++;

    public readonly long CreationTimeNanos;
    public string MapName { get; protected set; }
    public int SectorMoveVersion { get; private set; }
    public BlockMap Blockmap { get; private set; }
    public WorldState WorldState { get; protected set; } = WorldState.Normal;
    public int Gametick { get; private set; }
    public int GameTicker { get; private set; }
    public int LastRenderGametick { get; set; } = -1;
    public double EffectiveSmoothRotationDistanceSquared { get; private set; } = double.PositiveInfinity;
    public double SmoothedTickMs { get; private set; }
    private double m_visualBudgetScale = 1.0;
    public int LevelTime { get; private set; }
    public double Gravity { get; private set; } = 1.0;
    public bool Paused { get; protected set; }
    public bool DrawPause { get; protected set; }
    public bool PlayingDemo { get; set; }
    public bool DemoEnded { get; set; }
    public bool SameAsPreviousMap { get; set; }
    public IRandom Random => m_random;
    public IRandom SecondaryRandom { get; private set; }
    public List<Line> Lines { get; private set; }
    public List<Side> Sides { get; private set; }
    public List<Sector> Sectors { get; private set; }
    public DynamicArray<StructLine> StructLines => LastStructLines;
    public List<HighlightArea> HighlightAreas { get; } = [];
    public CompactBspTree BspTree { get; private set; }
    public EntityManager EntityManager { get; }
    public WorldSoundManager SoundManager { get; }
    public BlockmapTraverser BlockmapTraverser => PhysicsManager.BlockmapTraverser;
    public BlockMap RenderBlockmap { get; private set; }
    public SpecialManager SpecialManager { get; private set; }
    public IConfig Config { get; private set; }
    public MapInfoDef MapInfo { get; set; }
    public LevelStats LevelStats { get; } = new();
    public bool IsTotalInfighting =>
        !MapInfo.HasOption(MapOptions.NoInfighting) && (MapInfo.HasOption(MapOptions.TotalInfighting) || SkillDefinition.TotalInfighting);

    public bool IsNoInfighting =>
        !MapInfo.HasOption(MapOptions.TotalInfighting) && (MapInfo.HasOption(MapOptions.NoInfighting) || SkillDefinition.NoInfighting);

    public SkillDef SkillDefinition { get; private set; }
    public SkillLevel SkillLevel { get; private set; }
    public ArchiveCollection ArchiveCollection { get; protected set; }
    public GlobalData GlobalData { get; }
    public CheatManager CheatManager { get; } = new();
    public DataCache DataCache => ArchiveCollection.DataCache;
    public abstract Player Player { get; protected set; }
    public List<IMonsterCounterSpecial> BossDeathSpecials => m_bossDeathSpecials;
    public bool IsFastMonsters { get; private set; }
    public virtual bool IsFreeCamMode => false;
    public bool DrawHud { get; protected set; } = true;
    public bool AnyLayerObscuring { get; set; }
    public bool IsDisposed { get; private set; }
    public abstract ListenerParams GetListener();
    public int CurrentBossTarget { get; set; }
    public MarkSpecials MarkSpecials { get; } = new();
    public Helion.World.Decals.WorldDecalManager Decals { get; } = new();

    public GameInfoDef GameInfo => ArchiveCollection.Definitions.MapInfoDefinition.GameDefinition;
    public TextureManager TextureManager => ArchiveCollection.TextureManager;

    public MapGeometry Geometry { get; }
    public PhysicsManager PhysicsManager { get; private set; }
    public CompatibilityMapDefinition? CompatibilityMapDefinition { get; private set; }
    public MapType MapType { get; private set; }

    public WorldExecutor AcsExecutor { get; private set; }
    public ZScriptWorldRuntime? ZScriptRuntime { get; private set; }
    public Helion.World.Impl.SinglePlayer.PlaytestBot? PlaytestBot { get; set; }
    public Helion.World.Particles.WorldParticleManager Particles { get; } = new();
    public byte[]? Behavior => m_map.Behavior;
    public Entity TestClampEntity { get; private set; }
    public double? ScriptAirControl { get; set; }
    public double? ScriptAirFriction { get; set; }

    public void SetMusicVolume(float volume)
    {
        AudioSystem.Music.VolumeMultiplier = Math.Clamp(volume, 0f, 1f);
    }

    public void ChangeSky(string sky1, string sky2)
    {
        if (string.IsNullOrWhiteSpace(sky1))
            return;
        var tex = TextureManager.GetTexture(sky1, ResourceNamespace.Textures);
        if (tex.Index <= 0)
            return;
        for (int i = 0; i < Sectors.Count; i++)
        {
            var s = Sectors[i];
            if (TextureManager.IsSkyTexture(s.Ceiling.TextureHandle))
                s.CeilingSkyTextureHandle = tex.Index;
            if (TextureManager.IsSkyTexture(s.Floor.TextureHandle))
                s.FloorSkyTextureHandle = tex.Index;
        }
    }

    public bool HasDehacked;

    protected readonly IAudioSystem AudioSystem;

    protected readonly Profiler Profiler;
    private readonly IRandom m_saveRandom;
    private IRandom m_random;
    private int m_exitTicks;
    private int m_easyBossBrain;
    private int m_soundCount;
    private int m_lastBumpActivateGametick;
    private ExitLevelArgs m_exitLevelArgs;
    private Entity[] m_bossBrainTargets = [];
    private readonly List<IMonsterCounterSpecial> m_bossDeathSpecials = [];
    private readonly byte[] m_lineOfSightReject = [];
    private readonly Func<DamageFuncParams, int> m_defaultDamageAction;
    private readonly EntityDefinition? m_teleportFogDef;
    private readonly Dictionary<int, MusInfoDef> m_sectorToMusicChange = [];
    private readonly DynamicArray<Entity> m_fallCheckEntities = new(32);
    private readonly Dictionary<int, Player> m_itemPickupIndexToPlayers = [];
    private Entity? m_preparedPickupItem;
    private readonly Entity m_checkRadiusEntity;
    private readonly Dictionary<int, LineHealthGroup> m_lineHealthGroups = [];
    private readonly IMap m_map;
    private readonly SpawnMulti m_spawnMulti;
    private readonly DynamicArray<SlopeSpan> m_visibleSpans = new(16);
    private readonly SectorDamageSpecial?[] m_sectorDamageSpecials;
    private readonly bool m_averageScrollCarry;
    private readonly bool m_sectorReturnStop;
    private readonly bool m_crusherCompat;
    private readonly bool m_reuse;
    private MusInfoDef? m_lastMusicChange;
    private int m_changeMusicTicks;
    private string m_activeMusic = string.Empty;
    private bool m_explosionTraverseLines;
    private Sector? m_lastSector3D;
    private HashSet<string>? m_transientRespawnLockTokens;

    const int HighlightSize = 112;
    private readonly List<object> m_findObjects = [];
    private readonly Dictionary<int, ScrollAccumulator> m_entityScrollAccumulators = [];
    private readonly DynamicArray<Entity> m_scrollAccumulatorEntities = new(128);

    private readonly struct DamageMobjReentryContext(int targetId, DamageType damageType, Thrust thrust, DamageEntityOptions options, bool active)
    {
        public readonly int TargetId = targetId;
        public readonly DamageType DamageType = damageType;
        public readonly Thrust Thrust = thrust;
        public readonly DamageEntityOptions Options = options;
        public readonly bool Active = active;
    }

    private RadiusExplosionData m_radiusExplosion;
    private DamageMobjReentryContext m_damageMobjReentry;
    private readonly List<Entity> m_explosionTargets = [];
    private readonly List<int> m_explosionLines = [];
    private readonly Action<Entity> m_radiusExplosionEntityAction;
    private readonly Action<int> m_radiusExplosionLineAction;

    private HealChaseData m_healChaseData;
    private readonly Action<Entity> m_healChaseAction;

    private NewTracerTargetData m_newTracerTargetData;
    private readonly Func<Entity, GridIterationStatus> m_setNewTracerTargetAction;

    private LineOfSightEnemyData m_lineOfSightEnemyData;
    private readonly Func<Entity, GridIterationStatus> m_lineOfSightEnemyAction;

    private SightTraverseData m_sightTraverse;
    private readonly BlockmapTraverseAction m_testSightBlockAction;

    protected WorldBase(GlobalData globalData, IConfig config, ArchiveCollection archiveCollection,
        IAudioSystem audioSystem, Profiler profiler, MapGeometry geometry, MapInfoDef mapInfoDef,
        SkillDef skillDef, IMap map, WorldModel? worldModel = null, IRandom? random = null, bool sameAsPreviousMap = false, bool reuse = true)
    {
        Lines = geometry.Lines;
        Sides = geometry.Sides;
        Sectors = geometry.Sectors;
        SameAsPreviousMap = sameAsPreviousMap;
        m_random = random ?? new DoomRandom();
        m_saveRandom = m_random;
        SecondaryRandom = m_random.Clone();
        m_map = map;
        m_sectorDamageSpecials = new SectorDamageSpecial[Sectors.Count];

        CreationTimeNanos = Ticker.NanoTime();
        GlobalData = globalData;
        ArchiveCollection = archiveCollection;
        AudioSystem = audioSystem;
        Config = config;
        MapInfo = mapInfoDef;
        SkillDefinition = skillDef;
        SkillLevel = ArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkillLevel(skillDef);
        MapName = map.Name;
        Profiler = profiler;
        Geometry = geometry;
        CompatibilityMapDefinition = map.CompatibilityDefinition;
        MapType = map.MapType;
        m_averageScrollCarry = map.UseAverageScrollCarry();
        m_sectorReturnStop = map.SectorReturnStop();
        m_crusherCompat = map.CrusherCompat();
        m_reuse = reuse;
        BspTree = Geometry.CompactBspTree;

        if (map.Reject != null && map.Reject.Length > 0)
        {
            int rejectSize = (Sectors.Count * Sectors.Count + 7) / 8;
            if (map.Reject.Length != rejectSize)
                HelionLog.Warn($"Expected reject size to be {rejectSize} but read {map.Reject.Length} bytes");
            m_lineOfSightReject = map.Reject;
        }

        Blockmap = CreateBlockMap();
        RenderBlockmap = CreateRenderBlockMap();

        SoundManager = CreateSoundManager(reuse);
        EntityManager = CreateEntityManager(reuse);
        PhysicsManager = CreatePhysicsManager(reuse);
        SpecialManager = CreateSpecialManager(reuse);

        IsFastMonsters = skillDef.IsFastMonsters(config);
        m_spawnMulti = skillDef.SpawnMulti;
        if (m_spawnMulti == SpawnMulti.SinglePlayerAndCoop && CompatibilityMapDefinition != null && CompatibilityMapDefinition.Parent.SetSpawnMultiToCoopOnly)
            m_spawnMulti = SpawnMulti.CoopOnly;

        m_defaultDamageAction = DefaultDamage;
        m_radiusExplosionEntityAction = m_explosionTargets.Add;
        m_radiusExplosionLineAction = m_explosionLines.Add;
        m_healChaseAction = HandleHealChase;
        m_setNewTracerTargetAction = HandleSetNewTracerTarget;
        m_lineOfSightEnemyAction = HandleLineOfSightEnemy;
        m_testSightBlockAction = TestSightBlock;

        m_teleportFogDef = EntityManager.DefinitionComposer.GetByName("TeleportFog");

        HasDehacked = ArchiveCollection.Definitions.DehackedDefinition != null;

        SetWorldStatic();
        BuildLines(); // MidTex3D lines creating entities makes it dependent on WorldStatic
        RegisterConfigChanges();

        m_checkRadiusEntity = new Entity();
        m_checkRadiusEntity.Set(0, 0, 0, new EntityDefinition(0, "CHECK_RADIUS", null, []), default, 0, Sector.CreateDefault(), this, default);

        TestClampEntity = new();
        TestClampEntity.Set(0, 0, 0, new EntityDefinition(0, "TEST_CLAMP", null, []), default, 0, Sectors[0], this, default);

        TestClampEntity.Flags.SetNoBlockmap();
        TestClampEntity.Flags.SetNoSector();
        TestClampEntity.Flags.ClearSolid();

        AcsExecutor = GlobalData.GetOrCreateAcsExecutor(this, worldModel != null && !sameAsPreviousMap);
        LoadAcsHubMap(map, 0);

        if (worldModel != null)
        {
            GlobalData.PersistentZScriptState = null;
            LoadSavedServerCVars(worldModel);
        }

        if (ArchiveCollection.Definitions.ZScriptProgram != null)
        {
            ReadOnlyMemory<byte> persistentState = worldModel == null && GlobalData.PersistentZScriptState is { Length: > 0 } ps
                ? ps
                : ReadOnlyMemory<byte>.Empty;
            ZScriptRuntime = new ZScriptWorldRuntime(this, ArchiveCollection.Definitions.ZScriptProgram, persistentState);
        }

        if (worldModel != null)
        {
            WorldState = worldModel.WorldState;
            Gametick = worldModel.Gametick;
            LevelTime = worldModel.LevelTime;
            m_soundCount = worldModel.SoundCount;
            Gravity = worldModel.Gravity;
            Random.Clone(worldModel.RandomIndex);
            CurrentBossTarget = worldModel.CurrentBossTarget;
            GlobalData.VisitedMaps = GetVisitedMaps(worldModel.VisitedMaps);
            GlobalData.TotalTime = worldModel.TotalTime;
            LevelStats.TotalMonsters = worldModel.TotalMonsters;
            LevelStats.TotalItems = worldModel.TotalItems;
            LevelStats.TotalSecrets = worldModel.TotalSecrets;
            LevelStats.KillCount = worldModel.KillCount;
            LevelStats.ItemCount = worldModel.ItemCount;
            LevelStats.SecretCount = worldModel.SecretCount;

            if (worldModel.AcsState.Length > 0)
            {
                LoadAcsState(0, (uint)MapInfo.LevelNumber, worldModel.AcsState);
                if (m_acsStateLoaded)
                {
                    AcsExecutor.NotifyAcsStateRestored();
                    if (worldModel.AcsState.Length > 1024 * 1024)
                        worldModel.AcsState = ReadOnlyMemory<byte>.Empty;
                }
            }

            if (worldModel.AcsHudState.Length > 0)
                AcsExecutor.LoadExtraState(worldModel.AcsHudState);
        }

        if (!SameAsPreviousMap)
            SpecialManager.InitSectors3D();

        InitializeSpatialGeometryGrid();
    }

    private static readonly ulong[] SpatialRowBroadcast = BuildSpatialRowBroadcast();

    private static ulong[] BuildSpatialRowBroadcast()
    {
        var table = new ulong[64];
        for (int r0 = 0; r0 < 8; r0++)
        {
            for (int r1 = r0; r1 < 8; r1++)
            {
                ulong mask = 0;
                for (int r = r0; r <= r1; r++)
                    mask |= 1UL << (r * 8);
                table[(r0 << 3) | r1] = mask;
            }
        }
        return table;
    }

    private readonly int[] m_spatialTileVersion = new int[64];
    private int m_spatialGeomVersion = 1;
    private ulong m_spatialMovedMask;
    private double m_spatialMinX;
    private double m_spatialMinY;
    private double m_spatialInvTileW;
    private double m_spatialInvTileH;

    private void InitializeSpatialGeometryGrid()
    {
        Array.Clear(m_spatialTileVersion);
        m_spatialGeomVersion = 1;
        m_spatialMovedMask = 0;
        m_spatialMinX = Blockmap.Bounds.Min.X;
        m_spatialMinY = Blockmap.Bounds.Min.Y;
        double spanX = Math.Max(1.0, Blockmap.Bounds.Max.X - m_spatialMinX);
        double spanY = Math.Max(1.0, Blockmap.Bounds.Max.Y - m_spatialMinY);
        m_spatialInvTileW = 8.0 / spanX;
        m_spatialInvTileH = 8.0 / spanY;

        for (int i = 0; i < Sectors.Count; i++)
        {
            var sector = Sectors[i];
            sector.SpatialWorld = this;
            sector.SpatialTileMask = sector.Lines.Length > 0
                ? ComputeSpatialTileMask(sector.GetBoundingBox())
                : ulong.MaxValue;
        }

        for (int i = 0; i < Sectors.Count; i++)
        {
            var sector = Sectors[i];
            if (sector.TaggedSectors3D.Length > 0)
            {
                ulong mask = sector.SpatialTileMask;
                for (int j = 0; j < sector.TaggedSectors3D.Length; j++)
                    mask |= sector.TaggedSectors3D[j].ParentSector.SpatialTileMask;
                sector.SpatialTileMask = mask;
            }
            if (sector.TransferHeights != null)
                sector.TransferHeights.ControlSector.SpatialTileMask |= sector.SpatialTileMask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong ComputeSpatialTileMask(in Box2D box) =>
        ComputeSpatialTileMask(box.Min.X, box.Min.Y, box.Max.X, box.Max.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong ComputeSpatialTileMask(double minX, double minY, double maxX, double maxY)
    {
        int tx0 = Math.Clamp((int)((minX - m_spatialMinX) * m_spatialInvTileW), 0, 7);
        int tx1 = Math.Clamp((int)((maxX - m_spatialMinX) * m_spatialInvTileW), 0, 7);
        int ty0 = Math.Clamp((int)((minY - m_spatialMinY) * m_spatialInvTileH), 0, 7);
        int ty1 = Math.Clamp((int)((maxY - m_spatialMinY) * m_spatialInvTileH), 0, 7);
        ulong rowBits = ((2UL << (tx1 - tx0)) - 1UL) << tx0;
        return rowBits * SpatialRowBroadcast[(ty0 << 3) | ty1];
    }

    /// <summary>
    /// Computes the exact conservative supercover bitmask of 8x8 spatial tiles intersected by
    /// the 2D line segment (x0, y0) -> (x1, y1), avoiding AABB false positives on diagonal rays.
    /// </summary>
    internal ulong ComputeSpatialRayTileMask(double x0, double y0, double x1, double y1)
    {
        double gx0 = (x0 - m_spatialMinX) * m_spatialInvTileW;
        double gy0 = (y0 - m_spatialMinY) * m_spatialInvTileH;
        double gx1 = (x1 - m_spatialMinX) * m_spatialInvTileW;
        double gy1 = (y1 - m_spatialMinY) * m_spatialInvTileH;

        int tx0 = Math.Clamp((int)Math.Floor(gx0), 0, 7);
        int ty0 = Math.Clamp((int)Math.Floor(gy0), 0, 7);
        int tx1 = Math.Clamp((int)Math.Floor(gx1), 0, 7);
        int ty1 = Math.Clamp((int)Math.Floor(gy1), 0, 7);

        if (tx0 == tx1 && ty0 == ty1)
            return 1UL << ((ty0 << 3) | tx0);

        if (tx0 == tx1 || ty0 == ty1)
        {
            int minTx = Math.Min(tx0, tx1);
            int maxTx = Math.Max(tx0, tx1);
            int minTy = Math.Min(ty0, ty1);
            int maxTy = Math.Max(ty0, ty1);
            ulong rowBits = ((2UL << (maxTx - minTx)) - 1UL) << minTx;
            return rowBits * SpatialRowBroadcast[(minTy << 3) | maxTy];
        }

        ulong mask = (1UL << ((ty0 << 3) | tx0)) | (1UL << ((ty1 << 3) | tx1));
        double dx = gx1 - gx0;
        double dy = gy1 - gy0;

        int minX = Math.Min(tx0, tx1);
        int maxX = Math.Max(tx0, tx1);
        double invDx = 1.0 / dx;
        for (int bx = minX + 1; bx <= maxX; bx++)
        {
            double yAt = gy0 + (bx - gx0) * invDx * dy;
            int cyLo = Math.Clamp((int)Math.Floor(yAt - 1e-9), 0, 7);
            int cyHi = Math.Clamp((int)Math.Floor(yAt + 1e-9), 0, 7);
            ulong pair = 3UL << (bx - 1);
            mask |= pair << (cyLo << 3);
            if (cyHi != cyLo)
                mask |= pair << (cyHi << 3);
        }

        int minY = Math.Min(ty0, ty1);
        int maxY = Math.Max(ty0, ty1);
        double invDy = 1.0 / dy;
        for (int by = minY + 1; by <= maxY; by++)
        {
            double xAt = gx0 + (by - gy0) * invDy * dx;
            int cxLo = Math.Clamp((int)Math.Floor(xAt - 1e-9), 0, 7);
            int cxHi = Math.Clamp((int)Math.Floor(xAt + 1e-9), 0, 7);
            int rowLo = (by - 1) << 3;
            int rowHi = by << 3;
            mask |= (1UL << (rowLo | cxLo)) | (1UL << (rowHi | cxLo));
            if (cxHi != cxLo)
                mask |= (1UL << (rowLo | cxHi)) | (1UL << (rowHi | cxHi));
        }

        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void NotifySpatialGeometryChanged(ulong tileMask)
    {
        int ver = ++m_spatialGeomVersion;
        if (ver <= 0)
        {
            Array.Clear(m_spatialTileVersion);
            m_spatialMovedMask = 0;
            ver = m_spatialGeomVersion = 1;
        }
        m_spatialMovedMask |= tileMask;
        ulong bits = tileMask;
        while (bits != 0)
        {
            int idx = System.Numerics.BitOperations.TrailingZeroCount(bits);
            m_spatialTileVersion[idx] = ver;
            bits &= bits - 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSpatialSightCacheValid(ulong rayMask, int cachedVersion)
    {
        if (cachedVersion == m_spatialGeomVersion)
            return true;
        ulong overlap = rayMask & m_spatialMovedMask;
        while (overlap != 0)
        {
            int idx = System.Numerics.BitOperations.TrailingZeroCount(overlap);
            if (m_spatialTileVersion[idx] > cachedVersion)
                return false;
            overlap &= overlap - 1;
        }
        return true;
    }

    private void LoadAcsState(uint hubId, uint mapId, ReadOnlyMemory<byte> acsState)
    {
        if (acsState.Length > 256 * 1024 &&
            AcsStateCompactor.TryStripLeakedPrintBuffers(acsState.Span, out byte[] compacted, out long strippedBytes))
        {
            m_acsStateLoaded = AcsExecutor.LoadStateFromBuffer(hubId, mapId, compacted);
            if (m_acsStateLoaded)
            {
                HelionLog.Info($"Compacted leaked ACS print buffers on save load ({acsState.Length:N0} -> {compacted.Length:N0} bytes, stripped {strippedBytes:N0} bytes).");
                return;
            }
        }

        m_acsStateLoaded = AcsExecutor.LoadStateFromBuffer(hubId, mapId, acsState);
        if (!m_acsStateLoaded)
            HelionLog.Error("Failed load ACS state.");
    }

    protected void ReconcileLoadedLevelStats()
    {
        int livingCountKill = 0;
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.Flags.CountKill() && !entity.Flags.Friendly() && !entity.IsDead())
                livingCountKill++;
        }

        // TotalMonsters can legitimately be <= KillCount + livingCountKill (e.g., Arch-vile
        // resurrections or Nightmare respawns), but can never exceed the sum of already-recorded
        // kills plus remaining living CountKill monsters. Reconciling here heals older saves that
        // leaked TotalMonsters before spawn/flag counter synchronization was fixed.
        int maxReachableMonsters = LevelStats.KillCount + livingCountKill;
        if (LevelStats.TotalMonsters > maxReachableMonsters)
            LevelStats.TotalMonsters = maxReachableMonsters;
    }

    private bool m_hasAcsModules;
    private bool m_acsStateLoaded;
    private bool m_inAcsExec;
    private bool m_pendingUnloadingAcs;

    private void LoadAcsHubMap(IMap map, uint hubId)
    {
        m_hasAcsModules = false;
        AcsExecutor.ResetHudContexts();
        var modules = new List<string>();

        foreach (string libName in ArchiveCollection.Definitions.LoadAcs.Modules)
        {
            if (WorldExecutor.FindAcsLibraryEntry(ArchiveCollection, libName) != null)
                modules.Add($"ACS:{libName}");
        }

        if (map.HasBehavior)
            modules.Add($"BEHAVIOR:{MapInfo.MapName}");

        if (modules.Count > 0)
            modules.Add(WorldExecutor.SyntheticStringsModuleName);

        string[] moduleNames = [.. modules];
        try
        {
            AcsExecutor.LoadHubMap(hubId, (uint)MapInfo.LevelNumber, moduleNames);
            m_hasAcsModules = moduleNames.Length > 0;
        }
        catch (Exception ex)
        {
            if (map.HasBehavior)
            {
                HelionLog.Warn($"LOADACS failed ({ex.Message}); retrying map BEHAVIOR only.");
                AcsExecutor.LoadHubMap(hubId, (uint)MapInfo.LevelNumber, [$"BEHAVIOR:{MapInfo.MapName}"]);
                m_hasAcsModules = true;
            }
            else
            {
                HelionLog.Warn($"Failed to load LOADACS modules ({GetModuleNames(moduleNames)}): {ex.Message}");
            }
        }
    }

    private static string GetModuleNames(string[] moduleNames)
    {
        if (moduleNames.Length == 0)
            return "[Empty]";
        return string.Join(", ", moduleNames);
    }

    private SpecialManager CreateSpecialManager(bool reuse)
    {
        if (!reuse)
            return new(this, m_random);

        if (LastSpecialManager != null)
        {
            LastSpecialManager.UpdateTo(this, m_random);
            return LastSpecialManager;
        }

        LastSpecialManager = new(this, m_random);
        return LastSpecialManager;
    }

    private PhysicsManager CreatePhysicsManager(bool reuse)
    {
        if (!reuse)
            return new(this, BspTree, Blockmap, Random, MapType == MapType.Doom);

        if (LastPhysicManager != null)
        {
            LastPhysicManager.UpdateTo(this, BspTree, Blockmap, Random, MapType == MapType.Doom);
            return LastPhysicManager;
        }

        LastPhysicManager = new(this, BspTree, Blockmap, Random, MapType == MapType.Doom);
        return LastPhysicManager;
    }

    private EntityManager CreateEntityManager(bool reuse)
    {
        if (!reuse)
            return new(this);

        if (LastEntityManager != null)
        {
            LastEntityManager.UpdateTo(this);
            return LastEntityManager;
        }
        LastEntityManager = new(this);
        return LastEntityManager;
    }

    private WorldSoundManager CreateSoundManager(bool reuse)
    {
        if (!reuse)
            return new WorldSoundManager(this, AudioSystem);

        if (LastWorldSoundManager != null && LastWorldSoundManager.HasAudioSystem(AudioSystem))
        {
            LastWorldSoundManager.UpdateTo(this);
            return LastWorldSoundManager;
        }

        LastWorldSoundManager?.Dispose();
        LastWorldSoundManager = new WorldSoundManager(this, AudioSystem);
        return LastWorldSoundManager;
    }

    private BlockMap CreateBlockMap()
    {
        if (SameAsPreviousMap && LastBlockMap != null)
        {
            m_bspBlockmapDimensions = LastBspBlockmapDimensions;
            m_bspBlockmapOrigin = LastBspBlockmapOrigin;
            m_bspBlockmapNodeIndices = LastBspBlockmapNodeIndices!;
            LastBlockMap.Clear();
            return LastBlockMap;
        }

        LastBlockMap = new BlockMap(Lines, 128);
        CreateBspBlockMap(LastBlockMap);

        return LastBlockMap;
    }

    private BlockMap CreateRenderBlockMap()
    {
        if (SameAsPreviousMap && LastRenderBlockMap != null)
        {
            LastRenderBlockMap.Clear();
            return LastRenderBlockMap;
        }

        LastRenderBlockMap = new BlockMap(Blockmap.Bounds, 512);
        return LastRenderBlockMap;
    }

    private void BuildLines()
    {
        if (SameAsPreviousMap)
        {
            for (int i = 0; i < Lines.Count; i++)
            {
                var line = Lines[i];
                ref StructLine structLine = ref StructLines.Data[i];
                structLine.Flags &= ~StructLineFlags.SeenForAutomap;
                structLine.Update(line);
                m_explosionTraverseLines = m_explosionTraverseLines || line.ObjectHealth != ObjectHealth.Default;

                if (line.BlockFlagsReset)
                    SetLineBlockFlags(line, line.InitialLineBlockFlags);
            }
            return;
        }

        LastStructLines.ClearReferences();
        LastStructLines.EnsureCapacityExact(Lines.Count);
        LastStructLines.SetLength(Lines.Count);
        var arrayData = LastStructLines.Data;
        var lineCounts = new LineCounts[Sectors.Count];

        for (int i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            arrayData[i] = new StructLine(line);
            var objectHealth = line.ObjectHealth != ObjectHealth.Default;
            m_explosionTraverseLines = m_explosionTraverseLines || objectHealth;

            if (objectHealth && line.ObjectHealth.HealthGroup != 0)
            {
                if (!m_lineHealthGroups.TryGetValue(line.ObjectHealth.HealthGroup, out var group))
                {
                    group = new();
                    m_lineHealthGroups[line.ObjectHealth.HealthGroup] = group;
                }

                group.Lines.Add(line);
            }

            var midtex = line.Flags.Blocking.MidTex3D;
            ref var counts = ref lineCounts[line.Front.Sector.Id];
            counts.LineCount++;
            if (midtex)
                counts.MidTexCount++;

            if (line.Back != null)
            {
                counts = ref lineCounts[line.Back.Sector.Id];
                counts.LineCount++;
                if (midtex)
                    counts.MidTexCount++;
            }

            // Allocate entity ahead of time
            if (midtex)
                line.GetMidTexEntity(this);
        }

        for (int i = 0; i < Sectors.Count; i++)
        {
            var sector = Sectors[i];
            var counts = lineCounts[i];
            lineCounts[i] = default;

            if (counts.LineCount == 0)
                continue;

            sector.Lines = new Line[counts.LineCount];
            sector.LineIds = new int[counts.LineCount];

            if (counts.MidTexCount > 0)
                sector.MidTex3DLines = new Line[counts.MidTexCount];
        }

        for (int i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            var frontSector = line.Front.Sector;
            var midtex = line.Flags.Blocking.MidTex3D;
            ref var counts = ref lineCounts[frontSector.Id];
            frontSector.Lines[counts.LineCount] = line;
            frontSector.LineIds[counts.LineCount++] = i;

            if (midtex)
                frontSector.MidTex3DLines[counts.MidTexCount++] = line;

            if (line.Back != null)
            {
                var backSector = line.Back.Sector;
                counts = ref lineCounts[backSector.Id];
                backSector.Lines[counts.LineCount] = line;
                backSector.LineIds[counts.LineCount++] = i;

                if (midtex)
                    backSector.MidTex3DLines[counts.MidTexCount++] = line;
            }
        }
    }

    private void SetupMusicChangers()
    {
        foreach (var entity in EntityManager.MusicChangers)
        {
            if (!GetMusInfoFromEntity(entity, out var musInfo))
                continue;

            m_sectorToMusicChange[entity.Sector.Id] = musInfo;
        }
    }

    private bool GetMusInfoFromEntity(Entity entity, [NotNullWhen(true)] out MusInfoDef? musInfo)
    {
        musInfo = null;
        int musicNumber = entity.ThingId;
        if (musicNumber < 0)
            return false;

        // Number 0 is the map's default music.
        if (musicNumber == 0)
        {
            musInfo = new MusInfoDef(0, MapInfo.Music);
            return true;
        }

        var map = ArchiveCollection.Definitions.MusInfoDefinition.Items.FirstOrDefault(x => x.MapName.EqualsIgnoreCase(MapInfo.MapName));
        if (map == null)
            return false;

        musInfo = map.Music.FirstOrDefault(x => x.Number == musicNumber);
        return musInfo != null;
    }

    private void RegisterConfigChanges()
    {
        Config.SlowTick.Enabled.OnChanged += SlowTickEnabled_OnChanged;
        Config.SlowTick.ChaseFailureSkipCount.OnChanged += SlowTickChaseFailureSkipCount_OnChanged;
        Config.SlowTick.Distance.OnChanged += SlowTickDistance_OnChanged;
        Config.SlowTick.ChaseMultiplier.OnChanged += SlowTickChaseMultiplier_OnChanged;
        Config.SlowTick.LookMultiplier.OnChanged += SlowTickLookMultiplier_OnChanged;
        Config.SlowTick.TracerMultiplier.OnChanged += SlowTickTracerMultiplier_OnChanged;

        Config.Compatibility.MissileClip.OnChanged += MissileClip_OnChanged;
        Config.Compatibility.AllowItemDropoff.OnChanged += AllowItemDropoff_OnChanged;
        Config.Compatibility.InfinitelyTallThings.OnChanged += InfinitelyTallThings_OnChanged;
        Config.Compatibility.NoTossDrops.OnChanged += NoTossDrops_OnChanged;
        Config.Compatibility.VanillaMovementPhysics.OnChanged += VanillaMovementPhysics_OnChanged;
        Config.Compatibility.Mbf21.OnChanged += Mbf21_OnChanged;
        Config.Compatibility.Doom2ProjectileWalkTriggers.OnChanged += Doom2ProjectileWalkTriggers_OnChanged;
        Config.Compatibility.OriginalExplosion.OnChanged += OriginalExplosion_OnChanged;
        Config.Compatibility.FinalDoomTeleport.OnChanged += FinalDoomTeleport_OnChanged;
        Config.Compatibility.VanillaSectorSound.OnChanged += VanillaSectorSound_OnChanged;
        Config.Compatibility.MbfTelefrag.OnChanged += MbfTelefrag_OnChanged;
        Config.Compatibility.MbfPlayerMovement.OnChanged += MbfPlayerMovement_OnChanged;
        Config.Compatibility.PuffXDeathOnNoBlood.OnChanged += PuffXDeathOnNoBlood_OnChanged;

        Config.Game.FastMonsters.OnChanged += FastMonsters_OnChanged;
        Config.Game.DamageApplyMultiplier.OnChanged += DamageApplyMultiplier_OnChanged;
        Config.Game.DamageReceiveMultiplier.OnChanged += DamageReceiveMultiplier_OnChanged;
        Config.Game.MirrorCorpse.OnChanged += MirrorCorpse_OnChanged;
        Config.Render.AutoColoredBlood.OnChanged += AutoColoredBlood_OnChanged;
        Config.Render.FuzzBlood.OnChanged += FuzzBlood_OnChanged;
    }

    private void UnRegisterConfigChanges()
    {
        Config.SlowTick.Enabled.OnChanged -= SlowTickEnabled_OnChanged;
        Config.SlowTick.ChaseFailureSkipCount.OnChanged -= SlowTickChaseFailureSkipCount_OnChanged;
        Config.SlowTick.Distance.OnChanged -= SlowTickDistance_OnChanged;
        Config.SlowTick.ChaseMultiplier.OnChanged -= SlowTickChaseMultiplier_OnChanged;
        Config.SlowTick.LookMultiplier.OnChanged -= SlowTickLookMultiplier_OnChanged;
        Config.SlowTick.TracerMultiplier.OnChanged -= SlowTickTracerMultiplier_OnChanged;

        Config.Compatibility.MissileClip.OnChanged -= MissileClip_OnChanged;
        Config.Compatibility.AllowItemDropoff.OnChanged -= AllowItemDropoff_OnChanged;
        Config.Compatibility.InfinitelyTallThings.OnChanged -= InfinitelyTallThings_OnChanged;
        Config.Compatibility.NoTossDrops.OnChanged -= NoTossDrops_OnChanged;
        Config.Compatibility.VanillaMovementPhysics.OnChanged -= VanillaMovementPhysics_OnChanged;
        Config.Compatibility.Mbf21.OnChanged -= Mbf21_OnChanged;
        Config.Compatibility.Doom2ProjectileWalkTriggers.OnChanged -= Doom2ProjectileWalkTriggers_OnChanged;
        Config.Compatibility.OriginalExplosion.OnChanged -= OriginalExplosion_OnChanged;
        Config.Compatibility.FinalDoomTeleport.OnChanged -= FinalDoomTeleport_OnChanged;
        Config.Compatibility.VanillaSectorSound.OnChanged -= VanillaSectorSound_OnChanged;
        Config.Compatibility.MbfTelefrag.OnChanged -= MbfTelefrag_OnChanged;
        Config.Compatibility.MbfPlayerMovement.OnChanged -= MbfPlayerMovement_OnChanged;
        Config.Compatibility.PuffXDeathOnNoBlood.OnChanged -= PuffXDeathOnNoBlood_OnChanged;

        Config.Game.FastMonsters.OnChanged -= FastMonsters_OnChanged;
        Config.Game.DamageApplyMultiplier.OnChanged -= DamageApplyMultiplier_OnChanged;
        Config.Game.DamageReceiveMultiplier.OnChanged -= DamageReceiveMultiplier_OnChanged;
        Config.Game.MirrorCorpse.OnChanged -= MirrorCorpse_OnChanged;
        
        Config.Render.AutoColoredBlood.OnChanged -= AutoColoredBlood_OnChanged;
        Config.Render.FuzzBlood.OnChanged -= FuzzBlood_OnChanged;
    }

    private void SetWorldStatic()
    {
        Entity.ClosetChaseCount = 0;
        Entity.ClosetLookCount = 0;
        Entity.ChaseLoop = 0;
        Entity.ChaseFailureCount = 0;

        WorldStatic.World = this;
        WorldStatic.DataCache = DataCache;
        WorldStatic.EntityManager = EntityManager;
        WorldStatic.SoundManager = SoundManager;
        WorldStatic.EntityManager = EntityManager;
        WorldStatic.Frames = ArchiveCollection.Definitions.EntityFrameTable.Frames;
        WorldStatic.Random = Random;
        WorldStatic.SlowTickEnabled = Config.SlowTick.Enabled.Value;
        WorldStatic.SlowTickChaseFailureSkipCount = (short)Config.SlowTick.ChaseFailureSkipCount.Value;
        WorldStatic.SlowTickDistance = (short)Config.SlowTick.Distance.Value;
        WorldStatic.SlowTickChaseMultiplier = (short)Config.SlowTick.ChaseMultiplier.Value;
        WorldStatic.SlowTickLookMultiplier = (short)Config.SlowTick.LookMultiplier.Value;
        WorldStatic.SlowTickTracerMultiplier = (short)Config.SlowTick.TracerMultiplier.Value;
        WorldStatic.IsFastMonsters = IsFastMonsters;
        WorldStatic.IsSlowMonsters = SkillDefinition.SlowMonsters;
        WorldStatic.InfinitelyTallThings = Config.Compatibility.InfinitelyTallThings.Value.ToBool();
        WorldStatic.MissileClip = Config.Compatibility.MissileClip.Value.ToBool();
        WorldStatic.AllowItemDropoff = Config.Compatibility.AllowItemDropoff.Value.ToBool();
        WorldStatic.NoTossDrops = Config.Compatibility.NoTossDrops.Value.ToBool();
        WorldStatic.VanillaMovementPhysics = Config.Compatibility.VanillaMovementPhysics.Value.ToBool();
        WorldStatic.Dehacked = ArchiveCollection.Definitions.DehackedDefinition != null;
        WorldStatic.Mbf21 = Config.Compatibility.Mbf21.Value.ToBool();
        WorldStatic.MbfTelefrag = Config.Compatibility.MbfTelefrag.Value.ToBool();
        WorldStatic.MbfPlayerMovement = Config.Compatibility.MbfPlayerMovement.Value.ToBool();
        WorldStatic.PuffXDeathOnNoBlood = Config.Compatibility.PuffXDeathOnNoBlood.Value.ToBool();
        WorldStatic.Doom2ProjectileWalkTriggers = Config.Compatibility.Doom2ProjectileWalkTriggers.Value.ToBool();
        WorldStatic.OriginalExplosion = Config.Compatibility.OriginalExplosion.Value.ToBool();
        WorldStatic.FinalDoomTeleport = Config.Compatibility.FinalDoomTeleport.Value.ToBool();
        WorldStatic.VanillaSectorSound = Config.Compatibility.VanillaSectorSound.Value.ToBool();
        WorldStatic.RespawnTicks = SkillDefinition.RespawnTime.Seconds * (int)Constants.TicksPerSecond;
        WorldStatic.ClosetLookFrameIndex = ArchiveCollection.EntityFrameTable.ClosetLookFrameIndex;
        WorldStatic.ClosetChaseFrameIndex = ArchiveCollection.EntityFrameTable.ClosetChaseFrameIndex;
        WorldStatic.Udmf = MapType == MapType.UDMF;
        WorldStatic.DamageApplyMultiplier = (float)Config.Game.DamageApplyMultiplier.Value;
        WorldStatic.DamageReceiveMultiplier = (float)Config.Game.DamageReceiveMultiplier.Value;

        WorldStatic.DoomImpBall = EntityManager.DefinitionComposer.GetByNameOrDefault("DoomImpBall");
        WorldStatic.ArachnotronPlasma = EntityManager.DefinitionComposer.GetByNameOrDefault("ArachnotronPlasma");
        WorldStatic.Rocket = EntityManager.DefinitionComposer.GetByNameOrDefault("Rocket");
        WorldStatic.FatShot = EntityManager.DefinitionComposer.GetByNameOrDefault("FatShot");
        WorldStatic.CacodemonBall = EntityManager.DefinitionComposer.GetByNameOrDefault("CacodemonBall");
        WorldStatic.RevenantTracer = EntityManager.DefinitionComposer.GetByNameOrDefault("RevenantTracer");
        WorldStatic.RevenantTracerSmoke = EntityManager.DefinitionComposer.GetByNameOrDefault("RevenantTracerSmoke");
        WorldStatic.BaronBall = EntityManager.DefinitionComposer.GetByNameOrDefault("BaronBall");
        WorldStatic.SpawnShot = EntityManager.DefinitionComposer.GetByNameOrDefault("SpawnShot");
        WorldStatic.BFGBall = EntityManager.DefinitionComposer.GetByNameOrDefault("BFGBall");
        WorldStatic.BFGExtra = EntityManager.DefinitionComposer.GetByNameOrDefault("BFGExtra");
        WorldStatic.PlasmaBall = EntityManager.DefinitionComposer.GetByNameOrDefault("PlasmaBall");
        WorldStatic.BulletPuff = EntityManager.DefinitionComposer.GetByNameOrDefault("BulletPuff");
        WorldStatic.ArchvileFire = EntityManager.DefinitionComposer.GetByNameOrDefault("ArchvileFire");
        WorldStatic.LostSoul = EntityManager.DefinitionComposer.GetByNameOrDefault("LostSoul");
        WorldStatic.BossRocket = EntityManager.DefinitionComposer.GetByNameOrDefault("BossRocket");
        WorldStatic.RealGibs = EntityManager.DefinitionComposer.GetByNameOrDefault("RealGibs");

        WorldStatic.WeaponBfg = EntityManager.DefinitionComposer.GetByNameOrDefault(BFG900Class);
        WorldStatic.SectorFriction = false;
        WorldStatic.BloodColor = ArchiveCollection.Dehacked != null && ArchiveCollection.Dehacked.HasBloodColor;
        WorldStatic.MirrorCorpse = Config.Game.MirrorCorpse;
        WorldStatic.AutoColoredBlood = Config.Render.AutoColoredBlood;
        WorldStatic.FuzzBlood = Config.Render.FuzzBlood;

        if (!SameAsPreviousMap)
            WorldStatic.Sector3D = false;

        if (WorldStatic.CheckedLines.Length < Lines.Count)
            WorldStatic.CheckedLines = new int[Lines.Count];

        var soulSphere = EntityManager.DefinitionComposer.GetByName("SoulSphere");
        if (soulSphere != null)
            WorldStatic.MaxSoulsphere = soulSphere.Properties.Inventory.MaxAmount;
    }

    private void MbfTelefrag_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.MbfTelefrag = enabled.ToBool();
    private void MbfPlayerMovement_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.MbfPlayerMovement = enabled.ToBool();
    private void PuffXDeathOnNoBlood_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.PuffXDeathOnNoBlood = enabled.ToBool();
    private void VanillaSectorSound_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.VanillaSectorSound = enabled.ToBool();
    private void FinalDoomTeleport_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.FinalDoomTeleport = enabled.ToBool();
    private void OriginalExplosion_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.OriginalExplosion = enabled.ToBool();
    private void Doom2ProjectileWalkTriggers_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.Doom2ProjectileWalkTriggers = enabled.ToBool();
    private void Mbf21_OnChanged(object? sender, CompatSetting enabled) =>
       WorldStatic.Mbf21 = enabled.ToBool();
    private void VanillaMovementPhysics_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.VanillaMovementPhysics = enabled.ToBool();
    private void NoTossDrops_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.NoTossDrops = enabled.ToBool();
    private void InfinitelyTallThings_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.InfinitelyTallThings = !WorldStatic.Sector3D && enabled.ToBool();
    private void AllowItemDropoff_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.AllowItemDropoff = enabled.ToBool();
    private void MissileClip_OnChanged(object? sender, CompatSetting enabled) =>
        WorldStatic.MissileClip = enabled.ToBool();
    private void SlowTickEnabled_OnChanged(object? sender, bool enabled)
    {
        WorldStatic.SlowTickEnabled = enabled;
        if (!enabled)
            ResetAllSlowTickState();
    }

    private void SlowTickDistance_OnChanged(object? sender, int distance)
    {
        WorldStatic.SlowTickDistance = distance;
        if (distance <= 0)
            ResetAllSlowTickState();
    }

    private void SlowTickChaseFailureSkipCount_OnChanged(object? sender, int value)
    {
        WorldStatic.SlowTickChaseFailureSkipCount = (short)value;
        if (value <= 0)
        {
            for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
                entity.ChaseFailureSkipCount = 0;
        }
    }

    private void SlowTickChaseMultiplier_OnChanged(object? sender, int value)
    {
        WorldStatic.SlowTickChaseMultiplier = (short)value;
        if (value <= 1)
            ResetAllSlowTickState();
    }

    private void ResetAllSlowTickState()
    {
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.IsDisposed)
                continue;

            bool wasSlowTicked = entity.SlowTickMultiplier > 1 || entity.SlowTickMoveMultiplier > 1;
            entity.SlowTickMultiplier = 1;
            entity.SlowTickMoveMultiplier = 1;
            entity.ChaseFailureSkipCount = 0;

            if (wasSlowTicked)
            {
                int normalTicks = entity.FrameState.Frame.Ticks;
                if (normalTicks > 0 && entity.FrameState.CurrentTick > normalTicks)
                    entity.FrameState.CurrentTick = normalTicks;

                if (entity.TickWheelSlot >= 0)
                {
                    EntityManager.RemoveFromTickWheel(entity);
                    EntityManager.AddToActiveTickList(entity);
                }
            }
        }
    }
    private void SlowTickLookMultiplier_OnChanged(object? sender, int value) =>
        WorldStatic.SlowTickLookMultiplier = (short)value;
    private void SlowTickTracerMultiplier_OnChanged(object? sender, int value) =>
        WorldStatic.SlowTickTracerMultiplier = (short)value;
    private void DamageReceiveMultiplier_OnChanged(object? sender, double value) =>
        WorldStatic.DamageReceiveMultiplier = (float)value;
    private void DamageApplyMultiplier_OnChanged(object? sender, double value) =>
        WorldStatic.DamageApplyMultiplier = (float)value;
    private void MirrorCorpse_OnChanged(object? sender, bool enabled) => 
        WorldStatic.MirrorCorpse = enabled;
    private void FastMonsters_OnChanged(object? sender, bool enabled)
    {
        IsFastMonsters = SkillDefinition.IsFastMonsters(Config);
        WorldStatic.IsFastMonsters = IsFastMonsters;
    }
    private void FuzzBlood_OnChanged(object? sender, bool enabled) =>
        WorldStatic.FuzzBlood = enabled;
    private void AutoColoredBlood_OnChanged(object? sender, bool enabled) =>
        WorldStatic.AutoColoredBlood = enabled;

    private List<MapInfoDef> GetVisitedMaps(IList<string> visitedMaps)
    {
        List<MapInfoDef> maps = [];
        foreach (string mapName in visitedMaps)
        {
            var mapInfoDef = ArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMap(mapName).MapInfo;
            if (mapInfoDef != null)
                maps.Add(mapInfoDef);
        }

        return maps;
    }

    ~WorldBase()
    {
        FailedToDispose(this);
        PerformDispose();
    }

    public void SetRandom(IRandom random)
    {
        WorldStatic.Random = random;
        m_random = random;
    }

    public void SetSecondaryRandom(IRandom random)
    {
        SecondaryRandom = random;
    }

    public virtual void Start(WorldModel? worldModel)
    {
        if (WorldStatic.Sector3D)
            WorldStatic.InfinitelyTallThings = false;

        AddMapSpecial();
        InitBossBrainTargets();
        SetupMusicChangers();
        SetSectorData();

        if (!SameAsPreviousMap || worldModel == null)
        {
            SpecialManager.StartInitSpecials(LevelStats, worldModel != null);

            if (m_map is IMapSpecials mapSpecials)
                mapSpecials.Initialize(this);
        }

        bool isHubReturn = false;
        if (worldModel == null || (worldModel.AcsState.Length > 0 && !m_acsStateLoaded))
        {
            if (worldModel == null)
            {
                var clusterDef = MapInfo.ClusterDef ??
                    ArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetCluster(MapInfo.Cluster);
                bool isHubCluster = clusterDef?.IsHub == true;
                isHubReturn = isHubCluster && !SameAsPreviousMap &&
                    GlobalData.VisitedMaps.Any(m => m.MapName.Equals(MapInfo.MapName, StringComparison.OrdinalIgnoreCase));
            }

            if (isHubReturn)
            {
                StartScript(HelionACS.ScriptType.Reopen, [], null, null, false);
                StartScript(HelionACS.ScriptType.Return, [], Player, null, false);
            }
            else
            {
                StartScript(HelionACS.ScriptType.Open, [], null, null, false);
                StartScript(HelionACS.ScriptType.Enter, [], Player, null, false);
            }
        }
        else
        {
            RecoverOrphanedFlashlightAcsState();
        }

        if (Player != null)
            ZScriptRuntime?.AttachExistingPlayerWeapons(Player);
        if (worldModel == null && !isHubReturn && GlobalData.VisitedMaps.Count == 0)
            ZScriptRuntime?.Events.OnNewGame();
        ZScriptRuntime?.OnStatusBarNewGame();
        ZScriptRuntime?.Events.OnWorldLoaded(worldModel != null, isHubReturn);
        if (worldModel == null && Player != null)
        {
            ZScriptRuntime?.Events.OnPlayerSpawned(Player.PlayerNumber);
            ZScriptRuntime?.Events.OnPlayerEntered(Player.PlayerNumber, isHubReturn);
        }

        SetEntityLightSectors();

        StaticDataApplier.DetermineStaticData(this);
        SpecialManager.SectorMoveComplete += SpecialManager_SectorMoveComplete;
    }

    public virtual void Finalize(bool fromWorldModel)
    {
        // OPEN/ENTER ACS scripts execute on the first Tick() after TickEntities() so initial 0-tic actor
        // Spawn states (e.g. A_ChangeFlag("COUNTITEM", TRUE) or spawner transitions) settle first, matching GZDoom.
        ZScriptRuntime?.PrewarmHotJitFunctions();
    }

    private void StartScript(HelionACS.ScriptType type, uint[] args, Entity? activator, Line? line, bool frontSide)
    {
        if (m_hasAcsModules)
            AcsExecutor.ScriptStartType(type, args, WorldExecutor.CreateThreadInfoData(activator, line, frontSide));
    }

    private void StartScriptForced(HelionACS.ScriptType type, uint[] args, Entity? activator, Line? line, bool frontSide)
    {
        if (m_hasAcsModules)
            AcsExecutor.ScriptStartTypeForced(type, args, WorldExecutor.CreateThreadInfoData(activator, line, frontSide));
    }

    private void SetEntityLightSectors()
    {
        if (!WorldStatic.Sector3D)
            return;

        // 3D sector heights are set after entities are spawned so the correct light sector needs to be recalculated here.
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
            PhysicsManager.SetLightSector3D(entity);   
    }

    private void SetSectorData()
    {
        for (int i = 0; i < Sectors.Count; i++)
        {
            var sector = Sectors[i];
            if (!string.IsNullOrEmpty(sector.SkyFloor) &&
                GetSectorSkyTextureHandle(sector.Floor.TextureHandle, sector.SkyFloor, out var skyTextureHandle))
            {
                sector.FloorSkyTextureHandle = skyTextureHandle;
            }
            else if (GetSectorSkyTextureHandle(sector.Floor.TextureHandle, out skyTextureHandle))
            {
                sector.FloorSkyTextureHandle = skyTextureHandle;
            }

            if (!string.IsNullOrEmpty(sector.SkyCeiling) &&
                GetSectorSkyTextureHandle(sector.Ceiling.TextureHandle, sector.SkyCeiling, out skyTextureHandle))
            {
                sector.CeilingSkyTextureHandle = skyTextureHandle;
            }
            else if (GetSectorSkyTextureHandle(sector.Ceiling.TextureHandle, out skyTextureHandle))
            {
                sector.CeilingSkyTextureHandle = skyTextureHandle;
            }

            if (WorldStatic.Sector3D)
                Sector3D.SetHeights3D(sector, SameAsPreviousMap ? SetHeightsMode.MapReload : SetHeightsMode.Init);
        }
    }

    private bool GetSectorSkyTextureHandle(int textureHandle, out int skyTextureHandle)
    {
        skyTextureHandle = 0;
        return TextureManager.IsSkyTexture(textureHandle) && !TextureManager.IsDefaultSkyTexture(textureHandle) &&
                TextureManager.GetSkyTextureFromFlat(textureHandle, out skyTextureHandle);
    }

    private bool GetSectorSkyTextureHandle(int textureHandle, string textureName, out int skyTextureHandle)
    {
        skyTextureHandle = 0;
        if (!TextureManager.IsSkyTexture(textureHandle))
            return false;
        
        var texture = TextureManager.GetTexture(textureName, ResourceNamespace.Textures);
        if (texture == null)
            return false;

        skyTextureHandle = texture.Index;
        return true;
    }

    private void SpecialManager_SectorMoveComplete(object? sender, SectorPlane sectorPlane)
    {
        sectorPlane.Sector.MoveEventGameTick = Gametick;
        SectorMoveComplete?.Invoke(this, sectorPlane);

        if (sectorPlane.Sector.FloorLinks != null)
            SetSectorLinkMoveComplete(sectorPlane.Sector.FloorLinks);
        if (sectorPlane.Sector.CeilingLinks != null)
            SetSectorLinkMoveComplete(sectorPlane.Sector.CeilingLinks);
    }

    private void SetSectorLinkMoveComplete(DynamicArray<SectorLink> links)
    {
        for (int i = 0; i < links.Length; i++)
        {
            ref var link = ref links.Data[i];
            link.Sector.MoveEventGameTick = Gametick;
            if (link.Sector.IsControlLinkMoving())
                continue;

            if ((link.Flags & SectorLinkFlags.Floor) != 0)
                SectorMoveComplete?.Invoke(this, link.Sector.Floor);
            if ((link.Flags & SectorLinkFlags.Ceiling) != 0)
                SectorMoveComplete?.Invoke(this, link.Sector.Ceiling);
        }
    }

    public Player? GetLineOfSightPlayer(Entity entity, bool allAround)
    {
        for (int i = 0; i < EntityManager.Players.Count; i++)
        {
            Player player = EntityManager.Players[i];
            if (player.IsDead())
                continue;

            if (!entity.Flags.Friendly() && (player.Flags.NoTarget() || (player.ScriptCheatsMask & 8) != 0))
                continue;

            if (!allAround && !InFieldOfViewOrInMeleeDistance(entity, player))
                continue;

            if (CheckLineOfSight(entity, player))
                return player;
        }

        return null;
    }

    public Player? GetFirstAlivePlayer()
    {
        for (int i = 0; i < EntityManager.Players.Count; i++)
        {
            Player player = EntityManager.Players[i];
            if (!player.IsDead())
                return player;
        }

        return null;
    }

    public Entity? GetLineOfSightEnemy(Entity entity, bool allAround)
    {
        m_lineOfSightEnemyData.Entity = entity;
        m_lineOfSightEnemyData.AllAround = allAround;
        m_lineOfSightEnemyData.SightEntity = null;
        Box2D box = new(entity.Position.X, entity.Position.Y, 1280);
        BlockmapTraverser.EntityTraverse(box, m_lineOfSightEnemyAction);
        return m_lineOfSightEnemyData.SightEntity;
    }

    private GridIterationStatus HandleLineOfSightEnemy(Entity checkEntity)
    {
        if (m_lineOfSightEnemyData.Entity == checkEntity || checkEntity.IsDead() || !checkEntity.Flags.CountKill() ||
            m_lineOfSightEnemyData.Entity.Flags.Friendly() == checkEntity.Flags.Friendly() || checkEntity.IsPlayer)
            return GridIterationStatus.Continue;

        if (!m_lineOfSightEnemyData.AllAround && !InFieldOfViewOrInMeleeDistance(m_lineOfSightEnemyData.Entity, checkEntity))
            return GridIterationStatus.Continue;

        if (CheckLineOfSight(m_lineOfSightEnemyData.Entity, checkEntity))
        {
            m_lineOfSightEnemyData.SightEntity = checkEntity;
            return GridIterationStatus.Stop;
        }

        return GridIterationStatus.Continue;
    }

    public void NoiseAlert(Entity target, Entity source)
    {
        m_soundCount++;
        RecursiveSound(new(target), source.Sector, 0);
    }

    private void RecursiveSound(WeakEntity target, Sector sector, int block)
    {
        if (sector.SoundValidationCount == m_soundCount && sector.SoundBlock <= block + 1)
            return;

        sector.SoundValidationCount = m_soundCount;
        sector.SoundBlock = block + 1;
        sector.SoundTarget = target;

        if (EntityManager.IdleLookSleepCount > 0)
        {
            for (var node = sector.Entities.Head; node != null; node = node.Next)
            {
                var ent = node.Value;
                if (ent.IsInIdleLookSleep)
                    EntityManager.WakeFromIdleLookSleep(ent);
            }
        }

        int length = sector.LineIds.Length;
        var lineArray = LastStructLines.Data;
        for (int i = 0; i < length; i++)
        {
            ref var line = ref lineArray[sector.LineIds[i]];
            var frontSector = line.FrontSector;
            var backSector = line.BackSector;

            if (backSector == null)
                continue;

            double minCeilingZ = frontSector.Ceiling.Z < backSector.Ceiling.Z ? frontSector.Ceiling.Z : backSector.Ceiling.Z;
            double maxFloorZ = frontSector.Floor.Z < backSector.Floor.Z ? backSector.Floor.Z : frontSector.Floor.Z;
            if (minCeilingZ - maxFloorZ <= 0)
                continue;

            Sector other = frontSector == sector ? backSector : frontSector;
            if (line.BlockSound())
            {
                // Has to cross two block sound lines to stop. This is how it was designed.
                if (block == 0)
                    RecursiveSound(target, other, 1);
            }
            else
            {
                RecursiveSound(target, other, block);
            }
        }
    }

    public void Link(Entity entity)
    {
        Precondition(entity.IntersectSectors.Length == 0 && entity.BlockRange.StartX == Constants.ClearBlock, "Forgot to unlink entity before linking");
        PhysicsManager.LinkToWorld(entity, null, false);
    }

    public void LinkClamped(Entity entity)
    {
        Precondition(entity.IntersectSectors.Length == 0 && entity.BlockRange.StartX == Constants.ClearBlock, "Forgot to unlink entity before linking");
        PhysicsManager.LinkToWorld(entity, null, true);
    }

    public virtual void Tick()
    {
        if (Paused)
        {
            TickPlayerStatusBars();
            GameTicker++;
            return;
        }

        Profiler.World.Total.Start();
        long tickStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        UpdateVisualInterpolationBudget();
        OnTick?.Invoke(this, EventArgs.Empty);

        if (WorldState == WorldState.Exit)
        {
            SoundManager.Tick();
            m_exitTicks--;

            if (m_exitTicks <= 0)
            {
                LevelChangeEvent changeEvent = new(m_exitLevelArgs);
                LevelExit?.Invoke(this, changeEvent);
                if (changeEvent.Cancel)
                    WorldState = WorldState.Normal;
                else
                    WorldState = WorldState.Exited;

                m_random = m_saveRandom;
                HandleExitFlags();
            }
        }
        else if (WorldState == WorldState.Normal)
        {
            Precondition(GlobalData.GetCurrentAcsExecutor() == AcsExecutor, "Trying to tick world with disposed WorldExecutor");
            Particles.Tick(ZScriptRuntime?.GlobalFreeze == true);
            ZScriptRuntime?.TickWorldPre();
            TickPlayers();
            TickEntities();
            ZScriptRuntime?.TickWorldPost();
            m_inAcsExec = true;
            try
            {
                AcsExecutor.Exec();
            }
            finally
            {
                m_inAcsExec = false;
            }
            if (m_pendingUnloadingAcs)
            {
                m_pendingUnloadingAcs = false;
                StartScript(HelionACS.ScriptType.Unloading, [], Player, null, false);
                AcsExecutor.Exec();
            }
            AcsExecutor.Hud.Tick();
            SpecialManager.Tick();
            TickScrollers();

            if (WorldState != WorldState.Exit)
            {
                if (m_changeMusicTicks > 0)
                {
                    m_changeMusicTicks--;
                    if (m_changeMusicTicks == 0 && m_lastMusicChange != null)
                        PlayLevelMusic(m_lastMusicChange.Name);
                }

                ArchiveCollection.TextureManager.Tick();
                SoundManager.Tick();

                LevelTime++;
                GlobalData.TotalTime++;
            }
        }

        Gametick++;
        GameTicker++;
        ZScriptRuntime?.TickUi();

        double tickMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tickStartTimestamp) * (1000.0 / System.Diagnostics.Stopwatch.Frequency);
        SmoothedTickMs = SmoothedTickMs <= 0.0 ? tickMs : (SmoothedTickMs * 0.85 + tickMs * 0.15);

        Profiler.World.Total.Stop();
    }

    private void UpdateVisualInterpolationBudget()
    {
        double zoomScale = 1.0;
        var player = Player;
        if (player != null)
        {
            if (player.ScriptZoomFactor > 1.0)
                zoomScale = Math.Min(4.0, player.ScriptZoomFactor);
            if (player.ScriptFov > 0 && player.ScriptFov < Config.Render.FieldOfView.Value)
            {
                double fovZoom = Config.Render.FieldOfView.Value / Math.Max(10.0, player.ScriptFov);
                zoomScale = Math.Min(4.0, Math.Max(zoomScale, fovZoom));
            }
        }

        // Dynamic budget governor: keep playsim comfortably inside the 35 Hz (28.57 ms) tick budget
        // by smoothly tightening visual-only interpolation/smooth-rotation distance during mega-horde spikes.
        if (SmoothedTickMs > 16.0)
            m_visualBudgetScale = Math.Max(0.40, m_visualBudgetScale * 0.92);
        else if (SmoothedTickMs > 12.0)
            m_visualBudgetScale = Math.Max(0.55, m_visualBudgetScale * 0.97);
        else if (SmoothedTickMs < 10.0)
            m_visualBudgetScale = Math.Min(1.0, m_visualBudgetScale + 0.02);

        if (WorldStatic.SlowTickEnabled && WorldStatic.SlowTickDistance > 0)
        {
            double dist = Math.Max(512.0, WorldStatic.SlowTickDistance * m_visualBudgetScale) * zoomScale;
            EffectiveSmoothRotationDistanceSquared = dist * dist;
        }
        else if (SmoothedTickMs > 20.0)
        {
            double dist = Math.Max(640.0, 1600.0 * m_visualBudgetScale) * zoomScale;
            EffectiveSmoothRotationDistanceSquared = dist * dist;
        }
        else
        {
            EffectiveSmoothRotationDistanceSquared = double.PositiveInfinity;
        }
    }

    private void TickScrollers()
    {
        for (int i = 0; i < m_scrollAccumulatorEntities.Length; i++)
        {
            var entity = m_scrollAccumulatorEntities.Data[i];
            ref var accumulator = ref CollectionsMarshal.GetValueRefOrAddDefault(m_entityScrollAccumulators, entity.Index, out var exists);
            if (!exists)
                continue;

            if (accumulator.Count.X != 0)
                entity.Velocity.X += accumulator.Speed.X / accumulator.Count.X;

            if (accumulator.Count.Y != 0)
                entity.Velocity.Y += accumulator.Speed.Y / accumulator.Count.Y;

            entity.WakeForTick();
            accumulator = ScrollAccumulator.Zero;
        }

        m_entityScrollAccumulators.Clear();
        m_scrollAccumulatorEntities.Clear();
    }

    private void CreateAmbientSound(Entity entity, AmbientSoundInfo info)
    {
        var attenuation = info.Type == AmbientSoundType.Point ? Attenuation.Default : Attenuation.None;
        SoundManager.CreateSoundOn(entity, info.LogicalSound, new(entity, info.Mode == AmbientSoundMode.Continuous, attenuation, info.Volume, 
            attenuationFactor: info.Attenuation));
    }

    public virtual bool PlayLevelMusic(string name, MusicFlags flags = MusicFlags.Loop, Entity? activator = null)
    {
        m_activeMusic = name;
        return true;
    }

    protected void InvokeMusicChange(Entry entry, MusicFlags flags) => OnMusicChanged?.Invoke(this, new(entry, flags));

    private void HandleExitFlags()
    {
        if ((m_exitLevelArgs.Flags & LevelChangeFlags.KillAllPlayers) != 0)
            KillAllPlayers();

        if ((m_exitLevelArgs.Flags & LevelChangeFlags.ResetInventory) != 0)
        {
            Player.Inventory.Clear();
            Player.SetDefaultInventory();
        }

        if ((m_exitLevelArgs.Flags & LevelChangeFlags.ResetInventory) != 0)
            Player.Health = Player.Properties.Health;

        if (m_exitLevelArgs.SkillLevel.HasValue)
            Config.Game.Skill.Set(m_exitLevelArgs.SkillLevel.Value, writeToConfig: false);

        m_exitLevelArgs.Flags = LevelChangeFlags.None;
    }

    private void TickPlayerStatusBars()
    {
        foreach (Player player in EntityManager.Players)
            player.StatusBar.Tick();
    }

    private Vec3D m_lastIdleLookPlayerPos;
    private Vec3D m_lastIdleLookFarPlayerPos;
    private int m_lastIdleLookFarWakeTick = int.MinValue;
    private int m_lastIdleLookPlayerSectorId = -1;
    private double m_lastIdleLookPlayerHeight;
    private bool m_lastIdleLookPlayerDead;
    private bool m_lastIdleLookPlayerNoTarget;
    private int m_lastIdleLookGeometryVersion = -1;

    private void TickEntities()
    {
        Profiler.World.TickEntity.Start();
        bool globalFreeze = ZScriptRuntime?.GlobalFreeze == true || Player?.Inventory.IsPowerupActive(PowerupType.TimeFreezer) == true;
        bool useActiveTickList = !PlayingDemo;

        try
        {
            if (useActiveTickList)
            {
                EntityManager.IsTickingEntities = true;
                bool allowTickWheel = !globalFreeze && EntityManager.EntityCount >= EntityManager.TickWheelEntityThreshold;
                bool allowIdleLookSleep = false;
                double idleLookNearDistSq = 0.0;
                int currentWheelTick = !globalFreeze ? EntityManager.AdvanceWheelTick() : EntityManager.WheelTick;

                if (!globalFreeze)
                {
                    if (EntityManager.Players.Count == 1 && Player != null && !Player.IsDead())
                    {
                        double slowDist = Math.Max(1024.0, WorldStatic.SlowTickDistance);
                        idleLookNearDistSq = slowDist * slowDist;
                        bool playerNoTarget = Player.Flags.NoTarget() || (Player.ScriptCheatsMask & 8) != 0;
                        bool playerRejectStateChanged =
                            m_lastIdleLookPlayerDead ||
                            m_lastIdleLookPlayerNoTarget != playerNoTarget;
                        bool playerStateChanged =
                            playerRejectStateChanged ||
                            m_lastIdleLookPlayerHeight != Player.Height;
                        bool playerPosChanged = m_lastIdleLookPlayerPos != Player.Position;
                        int playerSectorId = Player.Sector.Id;
                        bool playerSectorChanged = m_lastIdleLookPlayerSectorId != playerSectorId;

                        if (EntityManager.IdleLookSleepCount > 0)
                        {
                            // Note: RecursiveSound() already wakes every IdleLookSleep entity in sectors
                            // reached by sound, so global m_soundCount changes do not need to wake distant
                            // sound-blocked arenas.
                            if (playerStateChanged)
                            {
                                EntityManager.WakeNearIdleLookSleep();
                                EntityManager.WakeFarIdleLookSleepStaggered(allowTickWheel, Gametick, Player.Position, idleLookNearDistSq);
                                if (playerRejectStateChanged)
                                    EntityManager.WakeRejectIdleLookSleepStaggered(allowTickWheel, Gametick, Player.Position, idleLookNearDistSq);
                                else if (playerSectorChanged && EntityManager.IdleLookRejectCount > 0)
                                    EntityManager.WakeRejectIdleLookSleepForSector(m_lineOfSightReject, Sectors.Count, playerSectorId, allowTickWheel, Gametick, Player.Position, idleLookNearDistSq);
                                m_lastIdleLookFarPlayerPos = Player.Position;
                                m_lastIdleLookFarWakeTick = Gametick;
                            }
                            else
                            {
                                if (playerSectorChanged && EntityManager.IdleLookRejectCount > 0)
                                    EntityManager.WakeRejectIdleLookSleepForSector(m_lineOfSightReject, Sectors.Count, playerSectorId, allowTickWheel, Gametick, Player.Position, idleLookNearDistSq);

                                if (playerPosChanged)
                                {
                                    // Always wake nearby idle monsters immediately on any player movement.
                                    EntityManager.WakeNearIdleLookSleep();

                                    // Re-check distant non-REJECT off-screen monsters only after meaningful player travel
                                    // (>= 128 map units and >= 18 tics since last far wake).
                                    if (EntityManager.IdleLookFarCount > 0 && (Gametick - m_lastIdleLookFarWakeTick) >= 18)
                                    {
                                        double fdx = Player.Position.X - m_lastIdleLookFarPlayerPos.X;
                                        double fdy = Player.Position.Y - m_lastIdleLookFarPlayerPos.Y;
                                        double fdz = Player.Position.Z - m_lastIdleLookFarPlayerPos.Z;
                                        if (fdx * fdx + fdy * fdy + fdz * fdz >= 128.0 * 128.0)
                                        {
                                            EntityManager.WakeFarIdleLookSleepStaggered(allowTickWheel, Gametick, Player.Position, idleLookNearDistSq);
                                            m_lastIdleLookFarPlayerPos = Player.Position;
                                            m_lastIdleLookFarWakeTick = Gametick;
                                        }
                                    }
                                }
                            }

                            if (m_lastIdleLookGeometryVersion != m_spatialGeomVersion &&
                                (EntityManager.IdleLookNearCount > 0 || EntityManager.IdleLookFarCount > 0))
                            {
                                WakeIdleLookSleepAffectedByGeometry(m_lastIdleLookGeometryVersion, allowTickWheel);
                            }
                        }
                        else if (m_lastIdleLookFarWakeTick == int.MinValue)
                        {
                            m_lastIdleLookFarPlayerPos = Player.Position;
                            m_lastIdleLookFarWakeTick = Gametick;
                        }

                        m_lastIdleLookPlayerPos = Player.Position;
                        m_lastIdleLookPlayerSectorId = playerSectorId;
                        m_lastIdleLookPlayerHeight = Player.Height;
                        m_lastIdleLookPlayerDead = false;
                        m_lastIdleLookPlayerNoTarget = playerNoTarget;
                        m_lastIdleLookGeometryVersion = m_spatialGeomVersion;
                        allowIdleLookSleep = allowTickWheel;
                    }
                    else
                    {
                        if (EntityManager.IdleLookSleepCount > 0)
                        {
                            if (allowTickWheel && Player != null)
                            {
                                double slowDist = Math.Max(1024.0, WorldStatic.SlowTickDistance);
                                EntityManager.WakeAllIdleLookSleepStaggered(true, Gametick, Player.Position, slowDist * slowDist);
                            }
                            else
                            {
                                EntityManager.WakeAllIdleLookSleep();
                            }
                        }
                        m_lastIdleLookPlayerDead = true;
                    }
                }

                // 1. Tick currently active entities
                var entity = EntityManager.ActiveTickHead;
                while (entity != null)
                {
                    EntityManager.ActiveTickNextEntity = entity.ActiveTickNext;
                    if (!TickEntityStep(entity, globalFreeze))
                        goto DoneTickEntities;

                    if (!globalFreeze && !entity.IsDisposed)
                    {
                        if (entity.Velocity.X == 0 && entity.Velocity.Y == 0 && entity.Velocity.Z == 0)
                        {
                            int curTick = entity.FrameState.CurrentTick;
                            if (curTick == -1 || IsStaticSelfLoopFrame(entity))
                            {
                                if (CanSleepForTick(entity))
                                {
                                    if (entity.StaticSleepTicks >= 2)
                                        EntityManager.RemoveFromActiveTickList(entity);
                                    else
                                        entity.StaticSleepTicks++;
                                }
                                else if (allowTickWheel && curTick == -1 && TryGetDeadMonsterCorpseThrottleDelay(entity, out int corpseDelay))
                                {
                                    EntityManager.ScheduleInTickWheel(entity, corpseDelay);
                                }
                                else
                                {
                                    entity.StaticSleepTicks = 0;
                                }
                            }
                            else if (allowIdleLookSleep && curTick >= 1 && CanParkInIdleLookSleep(entity))
                            {
                                ParkInIdleLookSleep(entity, idleLookNearDistSq);
                            }
                            else if (CanSleepOnMaster(entity))
                            {
                                if (entity.StaticSleepTicks >= 2)
                                {
                                    entity.IsSleepingOnMaster = true;
                                    EntityManager.RemoveFromActiveTickList(entity);
                                }
                                else
                                {
                                    entity.StaticSleepTicks++;
                                }
                            }
                            else if (allowTickWheel && (curTick > 1 || IsOffscreenPureVisualCycle(entity)) && CanScheduleInTickWheel(entity))
                            {
                                EntityManager.ScheduleInTickWheel(entity, GetTickWheelDelay(entity, curTick));
                            }
                            else
                            {
                                entity.StaticSleepTicks = 0;
                            }
                        }
                        else
                        {
                            entity.StaticSleepTicks = 0;
                        }
                    }

                    entity = EntityManager.ActiveTickNextEntity;
                }

                // 2. Single-pass L1-hot timing wheel bucket drain (never touches ActiveTickHead when re-parking!)
                if (!globalFreeze)
                {
                    var wheelEnt = EntityManager.GetTickWheelBucketHead(currentWheelTick);
                    while (wheelEnt != null)
                    {
                        EntityManager.TickWheelNextEntity = wheelEnt.TickWheelNext;
                        if (wheelEnt.ScheduledWakeTick <= currentWheelTick)
                        {
                            EntityManager.RemoveFromTickWheel(wheelEnt);
                            if (!wheelEnt.IsDisposed)
                            {
                                if (wheelEnt.FrameState.CurrentTick > 0)
                                    wheelEnt.FrameState.CurrentTick = 1;
                                EntityManager.CurrentTickingWheelEntity = wheelEnt;
                                bool keepGoing = TickEntityStep(wheelEnt, globalFreeze: false);
                                EntityManager.CurrentTickingWheelEntity = null;

                                if (!wheelEnt.IsDisposed)
                                {
                                    int curTick = wheelEnt.FrameState.CurrentTick;
                                    if (allowIdleLookSleep && curTick >= 1 && CanParkInIdleLookSleep(wheelEnt))
                                        ParkInIdleLookSleep(wheelEnt, idleLookNearDistSq);
                                    else if (allowTickWheel && (curTick > 1 || IsOffscreenPureVisualCycle(wheelEnt)) && CanScheduleInTickWheel(wheelEnt))
                                        EntityManager.ScheduleInTickWheel(wheelEnt, GetTickWheelDelay(wheelEnt, curTick));
                                    else if (allowTickWheel && curTick == -1 && TryGetDeadMonsterCorpseThrottleDelay(wheelEnt, out int corpseDelay))
                                        EntityManager.ScheduleInTickWheel(wheelEnt, corpseDelay);
                                    else if (!((curTick == -1 || IsStaticSelfLoopFrame(wheelEnt)) && CanSleepForTick(wheelEnt) && wheelEnt.StaticSleepTicks >= 2))
                                        EntityManager.AddToActiveTickList(wheelEnt);
                                }

                                if (!keepGoing)
                                    goto DoneTickEntities;
                            }
                        }

                        wheelEnt = EntityManager.TickWheelNextEntity;
                    }
                }

                // 3. Tick entities newly spawned during Phase 1/2 on their spawn tick (matches vanilla Doom
                //    P_AddThinker tail-append and GZDoom FreshThinkers, preventing +1-tic lifetime drift on
                //    periodic flare/effect spawners such as Brutal Doom lamps and items).
                int freshIndex = 0;
                int freshWave = 0;
                const int MaxFreshWaves = 8;
                while (freshIndex < EntityManager.FreshSpawnEntities.Count && freshWave < MaxFreshWaves)
                {
                    int waveEnd = EntityManager.FreshSpawnEntities.Count;
                    freshWave++;
                    for (; freshIndex < waveEnd; freshIndex++)
                    {
                        var (fresh, expectedId) = EntityManager.FreshSpawnEntities[freshIndex];
                        if (fresh.IsDisposed || fresh.Id != expectedId || fresh.IsPlayer)
                            continue;

                        if (!TickEntityStep(fresh, globalFreeze))
                            goto DoneTickEntities;

                        if (!globalFreeze && !fresh.IsDisposed)
                        {
                            if (fresh.Velocity.X == 0 && fresh.Velocity.Y == 0 && fresh.Velocity.Z == 0)
                            {
                                int curTick = fresh.FrameState.CurrentTick;
                                if (curTick == -1 || IsStaticSelfLoopFrame(fresh))
                                {
                                    if (CanSleepForTick(fresh))
                                    {
                                        if (fresh.StaticSleepTicks >= 2)
                                            EntityManager.RemoveFromActiveTickList(fresh);
                                        else
                                            fresh.StaticSleepTicks++;
                                    }
                                    else if (allowTickWheel && curTick == -1 && TryGetDeadMonsterCorpseThrottleDelay(fresh, out int corpseDelay))
                                    {
                                        EntityManager.ScheduleInTickWheel(fresh, corpseDelay);
                                    }
                                    else
                                    {
                                        fresh.StaticSleepTicks = 0;
                                    }
                                }
                                else if (allowIdleLookSleep && curTick >= 1 && CanParkInIdleLookSleep(fresh))
                                {
                                    ParkInIdleLookSleep(fresh, idleLookNearDistSq);
                                }
                                else if (CanSleepOnMaster(fresh))
                                {
                                    if (fresh.StaticSleepTicks >= 2)
                                    {
                                        fresh.IsSleepingOnMaster = true;
                                        EntityManager.RemoveFromActiveTickList(fresh);
                                    }
                                    else
                                    {
                                        fresh.StaticSleepTicks++;
                                    }
                                }
                                else if (allowTickWheel && (curTick > 1 || IsOffscreenPureVisualCycle(fresh)) && CanScheduleInTickWheel(fresh))
                                {
                                    EntityManager.ScheduleInTickWheel(fresh, GetTickWheelDelay(fresh, curTick));
                                }
                                else
                                {
                                    fresh.StaticSleepTicks = 0;
                                }
                            }
                            else
                            {
                                fresh.StaticSleepTicks = 0;
                            }
                        }
                    }
                }
            }
            else
            {
                var entity = EntityManager.Head;
                while (entity != null)
                {
                    EntityManager.TickNextEntity = entity.Next;
                    if (!TickEntityStep(entity, globalFreeze))
                        break;

                    entity = EntityManager.TickNextEntity;
                }
            }
        DoneTickEntities:;
        }
        finally
        {
            EntityManager.IsTickingEntities = false;
            EntityManager.FreshSpawnEntities.Clear();
            EntityManager.TickNextEntity = null;
            EntityManager.ActiveTickNextEntity = null;
            EntityManager.TickWheelNextEntity = null;
            EntityManager.CurrentTickingWheelEntity = null;
        }

        // Check entities that are subject to falling and may have been on top of another entity that is no longer valid.
        // This often happens with cacodemon clusters where a dead one is on top of many and needs to fall.
        PhysicsManager.EntityFallCheck(m_fallCheckEntities);
        m_fallCheckEntities.Clear();
        Profiler.World.TickEntity.Stop();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TickEntityStep(Entity entity, bool globalFreeze)
    {
        entity.PrevPosition = entity.Position;

        if (globalFreeze && !entity.IsPlayer && (entity.ZDoomFlags & ZDoomEntityFlags.NoTimeFreeze) == 0)
        {
            entity.PrevAngleRadians = entity.AngleRadians;
            entity.PrevPitchRadians = entity.PitchRadians;
            entity.PrevRollRadians = entity.RollRadians;
            entity.LastInterpolationTick = Gametick;
            return true;
        }

        // Entities can be disposed after Tick() (rocket explosion, blood spatter etc.)
        if (!entity.IsDisposed)
        {
            bool trackQuiescent = entity.HasQuiescentScriptInventory || entity.HasTickQuiescentInventory || entity.ScriptTickQuiescent;
            int preHealth = 0, preMoveDir = 0, preFrozenTics = 0, preFlags1 = 0, preFlags2 = 0, preFlags3 = 0;
            ZDoomEntityFlags preZDoomFlags = default;
            Entity? preTarget = null;
            EntityFrame? preFrame = null;
            if (trackQuiescent)
            {
                preHealth = entity.Health;
                preMoveDir = entity.MoveDirInt;
                preFrozenTics = entity.FrozenTics;
                preFlags1 = entity.Flags.Flags1;
                preFlags2 = entity.Flags.Flags2;
                preFlags3 = entity.Flags.Flags3;
                preZDoomFlags = entity.ZDoomFlags;
                preTarget = entity.Target();
                preFrame = entity.FrameState.Frame;
            }

            bool deferPhysicsToScriptTick = !entity.IsPlayer && entity.Definition.HasScriptTickOverride && (!entity.ScriptTickQuiescent || entity.ScriptTickSkipsSuperTick);
            if (!deferPhysicsToScriptTick && !entity.TrySkipStationaryPhysics())
                PhysicsManager.Move(entity);

            if (entity.Respawn)
                HandleRespawn(entity);

            if (entity.IsPlayer || entity.Flags.Shootable() || entity.Flags.IsMonster())
                m_sectorDamageSpecials[entity.SectorId]?.Tick(entity, DamageTickOptions.CheckOnFloor);

            if (WorldStatic.Sector3D && entity.Sector.HasDamageSector3D &&
                (entity.IsPlayer || entity.Flags.Shootable() || entity.Flags.IsMonster()))
                CheckDamageSector3D(entity);

            if (!WorldStatic.InfinitelyTallThings &&
                (entity.HadOnEntity || entity.OnEntity() != null) &&
                !entity.Flags.NoGravity() && !entity.Flags.NoBlockmap() &&
                entity.Velocity.Z == 0 && entity.Position.Z > entity.HighestFloorSector.Floor.Z)
            {
                m_fallCheckEntities.Add(entity);
            }

            if (!entity.IsDisposed)
                entity.Tick();

            if (trackQuiescent && !entity.IsDisposed &&
                (entity.HasQuiescentScriptInventory || entity.HasTickQuiescentInventory || entity.ScriptTickQuiescent))
            {
                bool nonFrameChanged =
                    entity.Health != preHealth ||
                    !ReferenceEquals(entity.Target(), preTarget) ||
                    entity.FrozenTics != preFrozenTics ||
                    entity.Flags.Flags1 != preFlags1 ||
                    entity.Flags.Flags2 != preFlags2 ||
                    entity.Flags.Flags3 != preFlags3 ||
                    entity.ZDoomFlags != preZDoomFlags;
                bool frameJumped =
                    preFrame != null && !ReferenceEquals(entity.FrameState.Frame, preFrame) &&
                    entity.FrameState.Frame.MasterFrameIndex != preFrame.NextFrameIndex;

                if (nonFrameChanged)
                {
                    if (entity.HasQuiescentScriptInventory)
                        ZScriptRuntime?.WakeEntityScriptInventory(entity);
                    if (entity.ScriptTickQuiescent || entity.HasTickQuiescentInventory || entity.VisualOnlyScriptInventoryCount > 0)
                        ZScriptRuntime?.WakeEntityTickQuiescence(entity, wakeForTick: false);
                }
                else if (frameJumped)
                {
                    if (entity.HasQuiescentScriptInventory)
                        ZScriptRuntime?.WakeEntityScriptInventory(entity);
                    bool wakeScript = entity.ScriptTickQuiescent && entity.ScriptTickReadsCurState;
                    bool wakeInv = (entity.HasTickQuiescentInventory || entity.VisualOnlyScriptInventoryCount > 0) && entity.InvTickReadsCurState;
                    if (wakeScript || wakeInv)
                        ZScriptRuntime?.WakeEntityTickQuiescence(entity, wakeForTick: false, wakeScript: wakeScript, wakeInv: wakeInv);
                }
                else if (entity.AngleRadians != entity.PrevAngleRadians ||
                         entity.PitchRadians != entity.PrevPitchRadians ||
                         entity.RollRadians != entity.PrevRollRadians ||
                         entity.Position != entity.PrevPosition ||
                         entity.MoveDirInt != preMoveDir)
                {
                    bool skipDistantIdleVisualWake =
                        WorldStatic.SlowTickEnabled &&
                        WorldStatic.SlowTickDistance > 0 &&
                        entity.Target() == null &&
                        !entity.IsDead() &&
                        (entity.LastRenderGametick != Gametick ||
                         entity.RenderDistanceSquared > (double)WorldStatic.SlowTickDistance * WorldStatic.SlowTickDistance);

                    if (!skipDistantIdleVisualWake && entity.HasQuiescentScriptInventory)
                        ZScriptRuntime?.WakeEntityScriptInventory(entity);
                    if (entity.Position != entity.PrevPosition ||
                        entity.AngleRadians != entity.PrevAngleRadians ||
                        entity.PitchRadians != entity.PrevPitchRadians ||
                        entity.RollRadians != entity.PrevRollRadians)
                    {
                        bool wakeScript = entity.ScriptTickQuiescent && entity.ScriptTickReadsPosition;
                        bool wakeInv = entity.HasTickQuiescentInventory && entity.InvTickReadsPosition;
                        if (wakeScript || wakeInv)
                            ZScriptRuntime?.WakeEntityTickQuiescence(entity, wakeForTick: false, wakeScript: wakeScript, wakeInv: wakeInv);
                    }
                }
            }
        }

        return WorldState != WorldState.Exit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanParkBase(Entity entity)
    {
        bool skipsSuperTick = entity.ScriptTickQuiescent && entity.ScriptTickSkipsSuperTick;
        bool hasBlockingScriptInv = entity.TickingScriptInventoryCount > 0 &&
            !(entity.VisualOnlyScriptInventoryCount == entity.TickingScriptInventoryCount &&
              !entity.Flags.IsMonster() &&
              !entity.Flags.Missile() &&
              LastRenderGametick > 0 &&
              entity.LastRenderGametick < LastRenderGametick - 2);
        if (entity.IsPlayer ||
            hasBlockingScriptInv ||
            (entity.Definition.HasScriptTickOverride && !entity.ScriptTickQuiescent) ||
            entity is AmbientSound ||
            entity.Velocity.X != 0 || entity.Velocity.Y != 0 || entity.Velocity.Z != 0 ||
            (!skipsSuperTick &&
                ((!entity.OnGround && !entity.Flags.NoGravity()) ||
                 entity.ShouldApplyGravity() ||
                 entity.OnEntity() != null ||
                 entity.HadOnEntity ||
                 entity.Flags.Skullfly() ||
                 entity.Flags.Stealth() ||
                 entity.Flags.BossSpawnShot() ||
                 entity.HasPendingCorpseCrash() ||
                 entity.CanEnemyFloatMove())) ||
            entity.Respawn ||
            entity.FrozenTics > 0 ||
            entity.Flags.Teleported())
            return false;

        if (WorldStatic.Sector3D && entity.Sector.HasDamageSector3D)
            return false;

        if (entity.PrevPosition != entity.Position ||
            entity.PrevAngleRadians != entity.AngleRadians ||
            entity.PrevPitchRadians != entity.PitchRadians ||
            entity.PrevRollRadians != entity.RollRadians)
            return false;

        if (entity.Flags.CountKill() && entity.IsDeathStateFinished && !entity.Flags.NoRespawn() &&
            (entity.Properties.RespawnTicks ?? WorldStatic.RespawnTicks) > 0)
            return false;

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsStaticSelfLoopFrame(Entity entity)
    {
        var frame = entity.FrameState.Frame;
        return frame.Ticks > 0 &&
               frame.RandomTicksMin < 0 &&
               frame.BranchType != Resources.Definitions.Decorate.States.ActorStateBranch.Stop &&
               frame.ActionFunction == null &&
               frame.ScriptAction == null &&
               ReferenceEquals(frame.NextFrame, frame) &&
               !frame.IsNullFrame;
    }

    private bool CanSleepOnMaster(Entity entity)
    {
        if (entity.Flags.Missile() || !CanParkBase(entity))
            return false;

        var master = entity.Master();
        if (master == null || master.IsDisposed || !master.IsInIdleLookSleep)
            return false;

        var dmg = m_sectorDamageSpecials[entity.SectorId];
        if (dmg != null && (dmg.InstantKillEffect & InstantKillEffect.KillMonsters) != 0 && !entity.IsDead())
            return false;

        var startFrame = entity.FrameState.Frame;
        byte state = startFrame.MasterSleepLoopState;
        if (state == 0)
        {
            state = ValidateMasterSleepLoop(startFrame) ? (byte)1 : (byte)2;
            startFrame.MasterSleepLoopState = state;
        }
        return state == 1;
    }

    private static bool ValidateMasterSleepLoop(EntityFrame startFrame)
    {
        if (startFrame.IsNullFrame)
            return false;

        var cur = startFrame;
        bool hasPositiveTick = false;
        for (int i = 0; i < 16; i++)
        {
            if (cur.IsNullFrame ||
                cur.BranchType == Resources.Definitions.Decorate.States.ActorStateBranch.Stop ||
                cur.RandomTicksMin >= 0 ||
                cur.Ticks < 0 ||
                !EntityActionFunctions.IsMasterSleepSafeFrame(cur))
                return false;

            if (cur.Ticks > 0)
                hasPositiveTick = true;

            cur = cur.NextFrame;
            if (ReferenceEquals(cur, startFrame))
                return hasPositiveTick;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetDeadMonsterCorpseThrottleDelay(Entity entity, out int delay)
    {
        delay = 0;
        if (!WorldStatic.SlowTickEnabled ||
            entity.IsPlayer ||
            !entity.IsDead() ||
            !entity.Flags.IsMonster() ||
            !entity.Flags.Corpse() ||
            !entity.Definition.HasScriptTickOverride ||
            entity.ScriptTickQuiescent ||
            entity.TickingScriptInventoryCount > 0 ||
            entity.ScriptTickProbeCooldown == 0 ||
            (entity.ZDoomFlags & ZDoomEntityFlags.NoTimeFreeze) != 0 ||
            entity.Velocity.X != 0 || entity.Velocity.Y != 0 || entity.Velocity.Z != 0 ||
            !entity.OnGround ||
            entity.ShouldApplyGravity() ||
            entity.OnEntity() != null ||
            entity.HadOnEntity ||
            entity.Respawn ||
            entity.FrozenTics > 0 ||
            entity.Flags.Stealth() ||
            entity.HasPendingCorpseCrash() ||
            entity.PrevPosition != entity.Position ||
            (WorldStatic.Sector3D && entity.Sector.HasDamageSector3D))
            return false;

        if (entity.Flags.CountKill() && entity.IsDeathStateFinished && !entity.Flags.NoRespawn() &&
            (entity.Properties.RespawnTicks ?? WorldStatic.RespawnTicks) > 0)
            return false;

        bool farOrOffscreen = entity.LastRenderGametick < Gametick - 2;
        if (!farOrOffscreen && WorldStatic.SlowTickDistance > 0 && Player is { } plr)
        {
            double dx = entity.Position.X - plr.Position.X;
            double dy = entity.Position.Y - plr.Position.Y;
            farOrOffscreen = dx * dx + dy * dy > (double)WorldStatic.SlowTickDistance * WorldStatic.SlowTickDistance;
        }

        var tgt = entity.Target();
        bool targetInert = tgt == null || tgt.IsDisposed || tgt.IsDead();
        if (!farOrOffscreen && !targetInert)
            return false;

        int baseDelay = Math.Max(4, (int)WorldStatic.SlowTickChaseMultiplier * 2);
        if (farOrOffscreen)
            baseDelay = Math.Max(baseDelay, 16);
        delay = baseDelay + (int)(m_pureVisualStagger++ & 15u);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanSleepForTick(Entity entity)
    {
        if ((entity.FrameState.CurrentTick != -1 && !IsStaticSelfLoopFrame(entity)) ||
            (entity.Flags.Missile() && entity.HasZDoomBounceAutoOff()) ||
            !CanParkBase(entity))
            return false;

        var dmg = m_sectorDamageSpecials[entity.SectorId];
        if (dmg != null && (dmg.InstantKillEffect & InstantKillEffect.KillMonsters) != 0 && !entity.IsDead())
            return false;

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanScheduleInTickWheel(Entity entity)
    {
        if (entity.Flags.Dormant() ||
            (entity.ZDoomFlags & ZDoomEntityFlags.NoTimeFreeze) != 0 ||
            !CanParkBase(entity))
            return false;

        if (entity.Flags.Missile() &&
            ((!entity.Flags.NoBlockmap() && !entity.Flags.NoClip()) ||
             (entity.ZDoomFlags & ZDoomEntityFlags.FastProjectile) != 0 ||
             entity.HasZDoomBounceAutoOff()))
            return false;

        var dmg = m_sectorDamageSpecials[entity.SectorId];
        if (dmg != null && (dmg.InstantKillEffect & InstantKillEffect.KillMonsters) != 0 && !entity.IsDead())
            return false;

        return true;
    }

    private uint m_pureVisualStagger;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsOffscreenPureVisualCycle(Entity entity) =>
        WorldStatic.SlowTickEnabled &&
        entity.LastRenderGametick != Gametick &&
        entity.FrameState.CurrentTick == 1 &&
        !entity.Flags.IsMonster() &&
        !entity.Flags.Missile() &&
        !entity.Flags.CountKill() &&
        entity.FrameState.Frame.IsPureVisualCycle();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetTickWheelDelay(Entity entity, int curTick)
    {
        if (WorldStatic.SlowTickEnabled && entity.LastRenderGametick != Gametick)
        {
            if (curTick < 35 &&
                !entity.Flags.IsMonster() &&
                !entity.Flags.Missile() &&
                !entity.Flags.CountKill() &&
                entity.FrameState.Frame.IsPureVisualCycle())
            {
                return 35 + (int)(m_pureVisualStagger++ & 31u);
            }

            // Coalesce consecutive action-free, deterministic visual frames on stationary off-screen
            // non-monster effects (e.g. SpawnedMaggotDec 28x4-tic animation ending in Stop) up to 35 tics
            // while preserving exact lifetime and state transition timing to the single tic.
            if (curTick > 0 && curTick < 32 &&
                !entity.Flags.IsMonster() &&
                !entity.Flags.CountKill() &&
                !entity.Definition.HasScriptTickOverride &&
                entity.DynamicLightListIndex < 0 &&
                entity.TickingScriptInventoryCount == 0 &&
                !entity.HasQuiescentScriptInventory &&
                !entity.HasTickQuiescentInventory &&
                TryCoalesceOffscreenPureVisualFrames(entity, curTick, out int coalescedDelay))
            {
                return coalescedDelay;
            }

            // Stagger distant off-screen idle A_Look monsters (e.g. restored from savegames with identical
            // saved frame timers) so they cannot drain out of the same TickWheel bucket in a single spike.
            if ((curTick < 24 || entity.LastFailedSightTargetId < 0) &&
                entity.Flags.IsMonster() &&
                entity.Target() == null &&
                !entity.IsDead() &&
                entity.Sector.SoundTarget.Get() == null &&
                entity.FrameState.Frame.IsSlowTickLook &&
                WorldStatic.SlowTickDistance > 0 &&
                Player is { } plr)
            {
                double dx = entity.Position.X - plr.Position.X;
                double dy = entity.Position.Y - plr.Position.Y;
                double farDistSq = (double)WorldStatic.SlowTickDistance * WorldStatic.SlowTickDistance * 4.0;
                if (dx * dx + dy * dy > farDistSq)
                    return 24 + (int)(m_pureVisualStagger++ % 23u);
            }
        }
        return curTick;
    }

    private static bool TryCoalesceOffscreenPureVisualFrames(Entity entity, int curTick, out int totalDelay)
    {
        totalDelay = curTick;
        var cur = entity.FrameState.Frame;
        if (cur.IsNullFrame || cur.BranchType is Resources.Definitions.Decorate.States.ActorStateBranch.Stop
            or Resources.Definitions.Decorate.States.ActorStateBranch.Fail
            or Resources.Definitions.Decorate.States.ActorStateBranch.Wait)
            return false;

        int accum = curTick;
        var target = cur;
        for (int steps = 0; steps < 16; steps++)
        {
            var next = target.NextFrame;
            if (ReferenceEquals(next, target) ||
                ReferenceEquals(next, cur) ||
                next.IsNullFrame ||
                next.Ticks <= 0 ||
                next.RandomTicksMin >= 0 ||
                next.ActionFunction != null ||
                next.ScriptAction != null ||
                next.ScriptActionMethod != null ||
                next.KeepSprite ||
                next.KeepFrame ||
                next.BranchType is Resources.Definitions.Decorate.States.ActorStateBranch.Stop
                    or Resources.Definitions.Decorate.States.ActorStateBranch.Fail
                    or Resources.Definitions.Decorate.States.ActorStateBranch.Wait)
            {
                break;
            }

            if (accum + next.Ticks > 35)
                break;

            accum += next.Ticks;
            target = next;
        }

        if (ReferenceEquals(target, cur))
            return false;

        entity.FrameState.SetCoalescedOffscreenFrame(target, accum);
        totalDelay = accum;
        return true;
    }

    private void WakeIdleLookSleepAffectedByGeometry(int sinceVersion, bool allowTickWheel)
    {
        ulong changedMask = 0;
        ulong moved = m_spatialMovedMask;
        while (moved != 0)
        {
            int idx = System.Numerics.BitOperations.TrailingZeroCount(moved);
            if (m_spatialTileVersion[idx] > sinceVersion)
                changedMask |= 1UL << idx;
            moved &= moved - 1;
        }
        if (changedMask == 0)
            return;

        EntityManager.WakeIdleLookSleepByGeometryMask(changedMask, allowTickWheel);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ParkInIdleLookSleep(Entity entity, double idleLookNearDistSq)
    {
        if (m_lineOfSightReject.Length > 0 && Player is { } plr && IsLineOfSightRejected(entity, plr))
        {
            EntityManager.AddToIdleLookSleep(entity, isFar: true, rayMask: 0UL, isReject: true);
            return;
        }
        EntityManager.AddToIdleLookSleep(entity, IsIdleLookFarEntity(entity, idleLookNearDistSq), GetIdleLookRayMask(entity));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong GetIdleLookRayMask(Entity entity)
    {
        if (Player is not { } plr)
            return ulong.MaxValue;

        // 1. Static REJECT-table occlusion: immutable sector-to-sector visibility bitmatrix.
        //    No sector movement or linedef flag change anywhere on the map can ever unblock LOS
        //    while neither entity nor player changes sector (and player movement wakes IdleLook).
        if (m_lineOfSightReject.Length > 0 && IsLineOfSightRejected(entity, plr))
            return 0UL;

        // 2. Cached blocker line intersecting the current entity->player ray:
        //    - One-sided solid wall: permanently opaque regardless of any moving sector -> 0UL.
        //    - BlockSight / BlockEverything / still-closed 2-sided sector line: only moving that
        //      blocker's own sector(s) or changing its line flags can unblock LOS.
        int blockerIdx = entity.LastSightBlockerLineIndex;
        if ((uint)blockerIdx < (uint)Blockmap.BlockLines.Length)
        {
            ref var blocker = ref Blockmap.BlockLines[blockerIdx];
            var seg = new Seg2D(new Vec2D(entity.Position.X, entity.Position.Y), new Vec2D(plr.Position.X, plr.Position.Y));
            if (seg.IntersectionInclusive(blocker.Segment.Start.X, blocker.Segment.Start.Y, blocker.Segment.End.X, blocker.Segment.End.Y, out _))
            {
                if (blocker.OneSided)
                    return 0UL;

                if (blocker.BlockFlags.Sight ||
                    (!WorldStatic.Sector3D &&
                     (blocker.BlockFlags.Everything ||
                      (blocker.BackSector != null &&
                       Math.Min(blocker.FrontSector.Ceiling.Z, blocker.BackSector.Ceiling.Z) <=
                       Math.Max(blocker.FrontSector.Floor.Z, blocker.BackSector.Floor.Z)))))
                {
                    ulong blockerMask = blocker.FrontSector.SpatialTileMask;
                    if (blocker.BackSector != null)
                        blockerMask |= blocker.BackSector.SpatialTileMask;
                    if (blocker.BlockFlags.Sight || blocker.BlockFlags.Everything)
                        blockerMask |= ComputeSpatialTileMask(blocker.Segment.Box);
                    return blockerMask;
                }
            }
        }

        // 3. Fallback (height/slope/3D-floor occlusion): supercover ray across the 8x8 spatial grid.
        ulong mask = entity.LastSightRayMask;
        if (mask == 0)
        {
            mask = ComputeSpatialRayTileMask(entity.Position.X, entity.Position.Y, plr.Position.X, plr.Position.Y);
            entity.LastSightRayMask = mask;
        }
        return mask != 0 ? mask : ulong.MaxValue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsIdleLookFarEntity(Entity entity, double nearDistSq)
    {
        if (Player is not { } plr || nearDistSq <= 0.0 || entity.LastRenderGametick >= Gametick - 2)
            return false;
        double dx = entity.Position.X - plr.Position.X;
        double dy = entity.Position.Y - plr.Position.Y;
        return dx * dx + dy * dy > nearDistSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanParkInIdleLookSleep(Entity entity)
    {
        var frame = entity.FrameState.Frame;
        bool singleFrame = entity.Definition.ValidForSingleFrameIdleLook && frame.FastAction == FastActionKind.Look;
        IdleLookCycleInfo? cycleInfo = null;
        if (!singleFrame)
        {
            if (!WorldStatic.SlowTickEnabled ||
                LastRenderGametick <= 0 ||
                entity.LastRenderGametick == Gametick ||
                entity.LastFailedSightTargetId < 0 ||
                entity.LastSightResult)
                return false;

            cycleInfo = frame.GetIdleLookCycleInfo(entity.Definition);
            if (!cycleInfo.IsIdleLookCycle)
                return false;
        }

        if (entity.Target() != null ||
            entity.IsDead() ||
            entity.Flags.Friendly() ||
            entity.Flags.Dormant() ||
            entity.Sector.SoundTarget.Get() != null ||
            entity.Args.Arg0 != 0 || entity.Args.Arg1 != 0 || entity.Args.Arg2 != 0 || entity.Args.Arg3 != 0 || entity.Args.Arg4 != 0 ||
            !CanScheduleInTickWheel(entity))
            return false;

        if (singleFrame)
        {
            if (!frame.IsPureIdleLookCycle(entity.Definition) && entity.ActorInventory != null && entity.ActorInventory.Count > 0)
                return false;
            return true;
        }

        if (cycleInfo!.NeedsDryWater && entity.WaterSubmersionLevel > 0)
            return false;

        if (cycleInfo.RequiredAbsentInventory != null)
        {
            var reqInv = cycleInfo.RequiredAbsentInventory;
            for (int i = 0; i < reqInv.Length; i++)
            {
                if (EntityActionFunctions.CountActorInventory(entity, reqInv[i].ItemName) >= reqInv[i].MinAmount)
                    return false;
            }
        }

        if (cycleInfo.IdempotentScriptFrames != null)
        {
            if (ZScriptRuntime == null || !ZScriptRuntime.AreIdleScriptFramesIdempotent(entity, cycleInfo.IdempotentScriptFrames))
                return false;
        }

        return true;
    }

    private static void CheckDamageSector3D(Entity entity)
    {
        for (int i = 0; i < entity.Sector.Sectors3D.Length; i++)
        {
            var sector3D = entity.Sector.Sectors3D[i];

            if (sector3D.IsSolid)
            {
                if (entity.Position.Z != sector3D.ControlTop.Z)
                    continue;
            }
            else
            {
                if (entity.Position.Z > sector3D.ControlTop.Z || entity.Position.Z + entity.Height < sector3D.ControlBottom.Z)
                    continue;
            }

            sector3D.ControlSector.SectorDamageSpecial?.Tick(entity, DamageTickOptions.None);
        }
    }

    private void TickPlayers()
    {
        Profiler.World.TickPlayer.Start();

        for (int i = 0; i < EntityManager.Players.Count; i++)
        {
            if (WorldState == WorldState.Exit)
                break;

            var player = EntityManager.Players[i];
            // Doom did not apply sector damage to voodoo dolls
            if (player.IsVooDooDoll || player.IsDisposed || player.PlayerState == PlayerState.Ignore)
                continue;

            player.SetInterpolation();
            player.HandleTickCommand();

            // HandleTickCommand -> EntityUse can respawn the player in Solo-Net/multiplayer (marking
            // the old corpse PlayerState.Ignore and replacing EntityManager.Players[i]) or reset the
            // level. Never run PlayerTick or weapon PSprite overlays on a replaced/disposed corpse.
            if (WorldState == WorldState.Exit || player.IsDisposed || player.PlayerState == PlayerState.Ignore ||
                i >= EntityManager.Players.Count || !ReferenceEquals(EntityManager.Players[i], player))
            {
                player.TickCommand.TickHandled();
                continue;
            }

            player.PlayerTick();
            player.TickCommand.TickHandled();

            if (player.Sector.Secret && player.OnSectorFloorZ(player.Sector))
            {
                player.Sector.SetSecret(false);
                PlayerSecret(player);
            }

            if (m_sectorToMusicChange.TryGetValue(player.Sector.Id, out var musInfo) && !ReferenceEquals(musInfo, m_lastMusicChange))
            {
                m_lastMusicChange = musInfo;
                m_changeMusicTicks = 30;
            }
        }

        Profiler.World.TickPlayer.Stop();
    }

    private void PlayerSecret(Player player)
    {
        DisplayMessage(player, null, "$SECRETMESSAGE");
        LevelStats.SecretCount++;
        player.PlayerStats.SecretCount++;

        if (Config.Audio.EnableSecretSound)
        {
            SoundManager.PlayStaticSound("misc/secret");
        }
    }

    public void SectorInstantKillEffect(Entity entity, InstantKillEffect effect)
    {
        if (!WorldStatic.Mbf21)
            return;

        // Damage rules apply for instant kill sectors. Doom did not apply sector damage to voodoo dolls
        if (entity.IsDead() || (entity.PlayerObj != null && entity.PlayerObj.IsVooDooDoll))
            return;

        if (entity.Flags.Shootable() && !entity.Flags.Float() && !entity.IsPlayer && (effect & InstantKillEffect.KillMonsters) != 0)
        {
            entity.ForceGib();
            return;
        }

        if (entity.PlayerObj == null)
            return;

        Player player = entity.PlayerObj;
        if ((effect & InstantKillEffect.KillAllPlayersExit) != 0)
            ExitLevel(ExitLevelArgs.NextMap(LevelChangeFlags.KillAllPlayers));

        if ((effect & InstantKillEffect.KillAllPlayersSecretExit) != 0)
            ExitLevel(ExitLevelArgs.NextSecretMap(LevelChangeFlags.KillAllPlayers));

        if ((effect & InstantKillEffect.KillUnprotectedPlayer) != 0 && !player.Flags.Invulnerable() &&
            !player.Inventory.IsPowerupActive(PowerupType.IronFeet))
            player.ForceGib();

        if ((effect & InstantKillEffect.KillPlayer) != 0)
            player.ForceGib();
    }

    private void KillAllPlayers()
    {
        foreach (var player in EntityManager.Players)
        {
            if (player.IsVooDooDoll)
                continue;

            player.ForceGib();
        }
    }

    public virtual void Pause(PauseOptions options = PauseOptions.None)
    {
        if (Paused)
            return;

        DrawPause = (options & PauseOptions.DrawPause) != 0;
        SoundManager.Pause();

        Paused = true;
        WorldPaused?.Invoke(this, EventArgs.Empty);
    }

    public void ResetInterpolation()
    {
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
            entity.ResetInterpolation();

        SpecialManager.ResetInterpolation();
        TextureManager.ResetInterpolation();
        OnResetInterpolation?.Invoke(this, EventArgs.Empty);
    }

    public virtual void Resume()
    {
        DrawPause = false;
        if (!Paused || DemoEnded)
            return;

        SoundManager.Resume();
        Paused = false;
        WorldResumed?.Invoke(this, EventArgs.Empty);
    }

    public void BossDeath(Entity entity)
    {
        bool anyPlayerAlive = false;
        for (int i = 0; i < EntityManager.Players.Count; i++)
        {
            if (!EntityManager.Players[i].IsDead())
            {
                anyPlayerAlive = true;
                break;
            }
        }

        if (!anyPlayerAlive)
            return;

        int canonicalDefId = ResolveBossReplaceeDefinition(entity.Definition).Id;
        for (int i = 0; i < m_bossDeathSpecials.Count; i++)
        {
            var special = m_bossDeathSpecials[i];
            if (special.EntityDefinitionId == entity.Definition.Id ||
                special.EntityDefinitionId == canonicalDefId)
                special.Tick(entity);
        }
    }

    private void AddMapSpecial()
    {
        switch (MapInfo.MapSpecial)
        {
            case MapSpecial.BaronSpecial:
                AddMonsterCountSpecial((EntityFlags f) => f.E1M8Boss(), 666, MapInfo.MapSpecialAction);
                break;
            case MapSpecial.CyberdemonSpecial:
                AddMonsterCountSpecial((EntityFlags f) => f.E2M8Boss() || f.E4M6Boss(), 666, MapInfo.MapSpecialAction);
                break;
            case MapSpecial.SpiderMastermindSpecial:
                AddMonsterCountSpecial((EntityFlags f) => f.E3M8Boss() || f.E4M8Boss(), 666, MapInfo.MapSpecialAction);
                break;
            case MapSpecial.Map07Special:
                AddMonsterCountSpecial((EntityFlags f) => f.Map07Boss1(), 666, MapSpecialAction.LowerFloor);
                AddMonsterCountSpecial((EntityFlags f) => f.Map07Boss2(), 667, MapSpecialAction.FloorRaiseByLowestTexture);
                break;
        }

        foreach (var bossAction in MapInfo.BossActions)
        {
            var entityDef = GetBossActionDefinition(bossAction);
            if (entityDef == null)
                continue;

            m_bossDeathSpecials.Add(new BossActionMonsterCount(this, bossAction, entityDef.Id));
        }
    }

    private EntityDefinition? GetEntityDefinitionWithWarning(string definitionName, object forName)
    {
        var definition = EntityManager.DefinitionComposer.GetByName(definitionName);
        if (definition != null)
            return definition;
        HelionLog.Error($"Invalid actor name for ${forName}: {definitionName}");
        return null;
    }

    private void AddMonsterCountSpecial(EntityDefinition definition, int sectorTag, MapSpecialAction mapSpecialAction)
    {
        var type = mapSpecialAction switch
        {
            MapSpecialAction.LowerFloor => VanillaLineSpecialType.S1_LowerFloorToLowestAdjacentFloor,
            MapSpecialAction.OpenDoor => VanillaLineSpecialType.D1_OpenDoorStay,
            MapSpecialAction.FloorRaiseByLowestTexture => VanillaLineSpecialType.W1_RaiseFloorByShortestLowerTexture,
            MapSpecialAction.ExitLevel => VanillaLineSpecialType.S_EndLevel,
            _ => VanillaLineSpecialType.None,
        };

        if (type == VanillaLineSpecialType.None)
            return;

        m_bossDeathSpecials.Add(new BossActionMonsterCount(this, new(definition.Name, type, sectorTag), definition.Id));
    }

    private EntityDefinition? GetBossActionDefinition(BossAction bossAction)
    {
        EntityDefinition? definition;
        if (bossAction.EditorNumber.HasValue)
        {
            definition = ArchiveCollection.EntityDefinitionComposer.GetByID(bossAction.EditorNumber.Value);
        }
        else
        {
            var translatedName = GetTranslatedDehackedName(bossAction.ActorName);
            definition = EntityManager.DefinitionComposer.GetByExactName(translatedName) ??
                GetEntityDefinitionWithWarning(translatedName, "boss action");
        }

        return definition != null ? ResolveBossReplaceeDefinition(definition) : null;
    }

    private static string GetTranslatedDehackedName(string actorName)
    {
        const string DehActor = "Deh_Actor_";
        if (actorName.StartsWith(DehActor, StringComparison.OrdinalIgnoreCase))
        {
            string stringIndex = actorName[DehActor.Length..];
            if (!int.TryParse(stringIndex, out int index))
                return actorName;

            return DehackedApplier.GetDehackedActorName(index);
        }

        return actorName;
    }

    private IEnumerable<EntityDefinition> GetEntityDefinitionsByFlag(Func<EntityFlags, bool> isMatch)
    {
        foreach (var def in EntityManager.DefinitionComposer.GetEntityDefinitions())
            if (isMatch(def.Flags))
                yield return def;
    }

    private void AddMonsterCountSpecial(Func<EntityFlags, bool> isMatch, int sectorTag,
        MapSpecialAction mapSpecialAction)
    {
        HashSet<int>? addedDefIds = null;
        foreach (var def in GetEntityDefinitionsByFlag(isMatch))
        {
            var canonicalDef = ResolveBossReplaceeDefinition(def);
            addedDefIds ??= [];
            if (addedDefIds.Add(canonicalDef.Id))
                AddMonsterCountSpecial(canonicalDef, sectorTag, mapSpecialAction);
        }
    }

    private void InitBossBrainTargets()
    {
        List<Entity> targets = new();
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity.Definition.Name.Equals("BOSSTARGET", StringComparison.OrdinalIgnoreCase))
                targets.Add(entity);
        }

        // Doom chose for some reason to iterate in reverse order.
        targets.Reverse();
        m_bossBrainTargets = targets.ToArray();
    }

    public IList<Sector> FindBySectorTag(int tag) =>
        Geometry.FindBySectorTag(tag);

    public LinkableList<Entity> FindByTid(int tid) =>
        EntityManager.FindByTid(tid);

    public IEnumerable<Line> FindByLineId(int lineId) =>
        Geometry.FindByLineId(lineId);

    public void SetLineId(Line line, int lineId) =>
        Geometry.SetLineId(line, lineId);

    public void Dispose()
    {
        if (IsDisposed)
            return;

        ZScriptRuntime?.Events.OnWorldUnloaded(string.Empty);
        ZScriptRuntime?.Events.UnregisterAll();
        OnDestroying?.Invoke(this, EventArgs.Empty);
        SpecialManager.SectorMoveComplete -= SpecialManager_SectorMoveComplete;
        SoundManager.UnregisterEvents();
        PerformDispose();
        GC.SuppressFinalize(this);
    }

    const int ExitTicks = 15;

    public void ExitLevel(ExitLevelArgs args)
    {
        if (WorldState != WorldState.Exit &&
            args.Type != LevelChangeType.LoadNewest && args.Type != LevelChangeType.ResetOrLoadLast)
        {
            ZScriptRuntime?.Events.OnWorldUnloaded(args.MapName ?? string.Empty);
            if (ZScriptRuntime != null &&
                args.Type is LevelChangeType.Next or LevelChangeType.SecretNext or LevelChangeType.SpecificLevel or LevelChangeType.SpecificMap or LevelChangeType.SpecificMapName)
            {
                GlobalData.PersistentZScriptState = Helion.ZScript.Serialization.ZScriptSerializer.SavePersistentState(ZScriptRuntime);
            }
        }

        if (m_hasAcsModules && WorldState != WorldState.Exit &&
            args.Type != LevelChangeType.LoadNewest && args.Type != LevelChangeType.ResetOrLoadLast)
        {
            if (m_inAcsExec)
            {
                m_pendingUnloadingAcs = true;
            }
            else
            {
                StartScript(HelionACS.ScriptType.Unloading, [], Player, null, false);
                AcsExecutor.Exec();
            }
        }

        SoundManager.ClearSounds();
        m_exitLevelArgs = args;
        WorldState = WorldState.Exit;
        // The exit ticks thing is fudge. Change random to secondary to not break demos later.
        m_random = SecondaryRandom;
        m_exitTicks = GetExitTicks(args);
        LevelExiting?.Invoke(this, EventArgs.Empty);
    }

    private static int GetExitTicks(ExitLevelArgs args)
    {
        switch(args.Type)
        {
            case LevelChangeType.LoadNewest:
            case LevelChangeType.ResetOrLoadLast:
            case LevelChangeType.Reset:
            case LevelChangeType.SpecificLevel:
            case LevelChangeType.SpecificMapName:
                return 0;
            default:
                return ExitTicks;
        }
    }

    public Entity[] GetBossTargets()
    {
        m_easyBossBrain ^= 1;
        if (SkillDefinition.EasyBossBrain && m_easyBossBrain == 0)
            return Array.Empty<Entity>();

        return m_bossBrainTargets;
    }

    public void TelefragBlockingEntities(Entity entity)
    {
        DynamicArray<Entity> blockingEntities = DataCache.GetEntityList();
        WorldStatic.World.BlockmapTraverser.SolidBlockTraverse(entity, entity.Position,
            !WorldStatic.InfinitelyTallThings && !WorldStatic.FinalDoomTeleport, blockingEntities, true);
        for (int i = 0; i < blockingEntities.Length; i++)
            blockingEntities[i].ForceGib();
        DataCache.FreeEntityList(blockingEntities);
    }

    /// <summary>
    /// Executes use logic on the entity. EntityUseActivated event will
    /// fire if the entity activates a line special or is in range to hit
    /// a blocking line. PlayerUseFail will fire if the entity is a player
    /// and we hit a block line but didn't activate a special.
    /// </summary>
    /// <remarks>
    /// If the line has a special and we are hitting the front then we
    /// can use it (player Z does not apply here). If there's a LineOpening
    /// with OpeningHeight less than or equal to 0, it's a closed sector.
    /// The special line behind it cannot activate until the sector has an
    /// opening.
    /// </remarks>
    /// <param name="entity">The entity to execute use.</param>
    public virtual bool EntityUse(Entity entity)
    {
        if (entity.IsDead())
            return false;

        bool hitBlockLine = false;
        bool activateSuccess = false;
        Vec2D start = entity.Position.XY;
        Vec2D end = start + (Vec2D.UnitCircle(entity.AngleRadians) * entity.Properties.Player.UseRange);
        var intersections = WorldStatic.Intersections;
        double openFloorZ = double.MinValue;
        double openCeilingZ = double.MaxValue;
        intersections.Clear();
        BlockmapTraverser.UseTraverse(new Seg2D(start, end), intersections);

        for (int i = 0; i < intersections.Length; i++)
        {
            ref var bi = ref intersections.Data[i];
            if (bi.GetIndex(out var lineIndex) != IntersectType.Line)
                continue;

            var line = Lines[Blockmap.BlockLines[lineIndex].LineId];
            OnTryEntityUseLine(entity, line);

            if ((entity.IsPlayer && (line.Flags.Activations & LineActivations.UseLineBack) != 0) || line.Segment.OnRight(start))
            {
                if (line.HasSpecial)
                {
                    if ((line.Flags.Activations & LineActivations.CheckSwitchRange) != 0 && !CheckSwitchRange(entity, openFloorZ, openCeilingZ))
                        continue;

                    activateSuccess = ActivateSpecialLine(entity, line, ActivationContext.UseLine, entity.Position.X, entity.Position.Y) || activateSuccess;

                    // Likely not intentional but the ML_PASSUSE flag in boom skipped the opening block check...
                    if (line.Flags.PassThrough)
                        continue;

                    if (activateSuccess)
                        break;
                }
            }

            if (line.Back == null || line.Flags.Blocking.Everything || line.Flags.Blocking.Use)
            {
                hitBlockLine = true;
                break;
            }

            if (line.Back != null)
            {
                var opening = PhysicsManager.GetLineOpening(line.Front.Sector, line.Back.Sector!);
                if (opening.OpeningHeight <= 0)
                {
                    hitBlockLine = true;
                    break;
                }

                if (opening.FloorZ > openFloorZ)
                    openFloorZ = opening.FloorZ;
                if (opening.CeilingZ < openCeilingZ)
                    openCeilingZ = opening.CeilingZ;

                // Keep checking if hit two-sided blocking line - this way the PlayerUserFail will be raised if no line special is hit
                if (!opening.CanPassOrStepThrough(entity))
                    hitBlockLine = true;
            }
        }

        if (!activateSuccess)
            activateSuccess = TryUseNearbySpecialActor(entity);

        if (!activateSuccess && hitBlockLine && entity.PlayerObj != null)
            entity.PlayerObj.PlayUseFailSound();

        return activateSuccess;
    }

    private static bool CheckSwitchRange(Entity entity, double openFloorZ, double openCeilingZ)
    {
        var bottomZ = entity.Position.Z;
        var topZ = entity.Position.Z + entity.Height;

        if (topZ < openFloorZ)
            return false;

        if (bottomZ > openCeilingZ)
            return false;

        return true;
    }

    public virtual void OnTryEntityUseLine(Entity entity, Line line)
    {

    }

    private void PlayerBumpUse(Entity entity)
    {
        if (Gametick - m_lastBumpActivateGametick < 16)
            return;

        bool shouldUse = false;
        Vec2D start = entity.Position.XY;
        Vec2D end = start + (Vec2D.UnitCircle(entity.AngleRadians) * entity.Properties.Player.UseRange);
        var intersections = WorldStatic.Intersections;
        intersections.Clear();
        BlockmapTraverser.UseTraverse(new Seg2D(start, end), intersections);

        for (int i = 0; i < intersections.Length; i++)
        {
            ref var bi = ref intersections.Data[i];
            if (bi.GetIndex(out var lineIndex) != IntersectType.Line)
                continue;

            var line = Lines[Blockmap.BlockLines[lineIndex].LineId];
            bool specialActivate = line.HasSpecial && ((line.Flags.Activations & LineActivations.UseLineBack) != 0 || line.Segment.OnRight(start));
            if (specialActivate)
                shouldUse = true;

            if (line.Back == null)
                continue;

            // This is mostly for doors. They can be reversed so ignore it if it's in motion.
            if (specialActivate && SideHasActiveMove(line.Back.Sector))
            {
                shouldUse = false;
                break;
            }
        }

        if (shouldUse)
        {
            EntityUse(entity);
            m_lastBumpActivateGametick = Gametick;
        }
    }

    private static bool SideHasActiveMove(Sector sector) => sector.ActiveCeilingMove != null || sector.ActiveFloorMove != null;

    public bool CanActivate(Entity entity, Line line, ActivationContext context, double originX, double originY)
    {
        bool frontSideOnly;
        if (context == ActivationContext.UseLine)
            frontSideOnly = (line.Flags.Activations & LineActivations.UseLineBack) == 0;
        else
            frontSideOnly = (line.Flags.Activations & LineActivations.FrontSideOnly) != 0;

        if (context != ActivationContext.Always && frontSideOnly && line.Segment.PerpDot(originX, originY) > 0)
            return false;

        bool success = line.Special.CanActivate(entity, line, context,
            ArchiveCollection.Definitions.LockDefinitions, out LockDef? lockFail);
        if (entity.PlayerObj != null && lockFail != null)
        {
            entity.PlayerObj.PlayUseFailSound();
            DisplayMessage(entity.PlayerObj, null, GetLockFailMessage(line, lockFail), true);
        }
        return success;
    }

    public bool CanUnlock(Entity entity, ZDoomKeyType key, bool objectMessage)
    {
        var success = LineSpecial.CanUnlock(entity, ArchiveCollection.Definitions.LockDefinitions, key, out var lockFail);
        if (!success && entity.PlayerObj != null && lockFail != null)
        {
            entity.PlayerObj.PlayUseFailSound();
            var message = objectMessage ? ArchiveCollection.Language.GetMessage(lockFail.ObjectMessage) : ArchiveCollection.Language.GetMessage(lockFail.DoorMessage);
            DisplayMessage(entity.PlayerObj, null, message, true);
        }
        return success;
    }

    private string GetLockFailMessage(Line line, LockDef lockDef)
    {
        if (line.Special.LineSpecialCompatibility != null &&
            line.Special.LineSpecialCompatibility.CompatibilityType == LineSpecialCompatibilityType.KeyObject)
            return ArchiveCollection.Language.GetMessage(lockDef.ObjectMessage);
        else
            return ArchiveCollection.Language.GetMessage(lockDef.DoorMessage);
    }

    /// <summary>
    /// Attempts to activate a line special given the entity, line, and context.
    /// </summary>
    /// <remarks>
    /// Does not do any range checking. Only verifies if the entity can activate the line special in this context.
    /// </remarks>
    /// <param name="entity">The entity to execute special.</param>
    /// <param name="line">The line containing the special to execute.</param>
    /// <param name="context">The ActivationContext to attempt to execute the special.</param>
    /// <param name="fromFront">If the line was activated from the front side.</param>
    public virtual bool ActivateSpecialLine(Entity entity, Line line, ActivationContext context, double originX, double originY)
    {
        if (!CanActivate(entity, line, context, originX, originY))
            return false;

        if (ZScriptRuntime != null && !ZScriptRuntime.Events.OnWorldLinePreActivated(entity, line, (int)context))
            return false;

        EntityActivateSpecial args = new(context, entity, line, line.Segment.PerpDot(originX, originY) <= 0);
        bool activated = EntityActivatedSpecial(args);
        if (activated)
            ZScriptRuntime?.Events.OnWorldLineActivated(entity, line, (int)context);
        return activated;
    }

    public bool GetAutoAimEntity(Entity startEntity, in Vec3D start, double angle, double distance, out double pitch, out Entity? entity) =>
        GetAutoAimAngle(startEntity, start, angle, distance, out pitch, out _, out entity, 1, 0);

    public virtual Entity? FireProjectile(Entity shooter, double angle, double pitch, double autoAimDistance, bool autoAim, EntityDefinition projectileDef, out Entity? autoAimEntity,
        double addAngle = 0, double addPitch = 0, double zOffset = 0, Vec3D? spawnPosOverride = null)
    {
        autoAimEntity = null;
        Player? player = shooter.PlayerObj;
        Vec3D start = spawnPosOverride ?? new Vec3D(shooter.ProjectileAttackPos.X, shooter.ProjectileAttackPos.Y, shooter.ProjectileAttackPos.Z + zOffset);

        if (autoAim && player != null &&
            GetAutoAimAngle(shooter, start, shooter.AngleRadians, autoAimDistance, out double autoAimPitch, out double autoAimAngle,
                out autoAimEntity, tracers: Constants.AutoAimTracers))
        {
            pitch = autoAimPitch;
            if (Config.Game.HorizontalAutoAim)
                angle = autoAimAngle;
        }

        pitch += addPitch;
        angle += addAngle;

        Entity projectile = EntityManager.Create(projectileDef, start, 0.0, angle, 0, default);
        if (projectile == null || projectile.IsDisposed || projectile.Definition == null)
            return null;
        // Doom set the owner as the target
        projectile.SetOwner(shooter);
        projectile.SetTarget(shooter);
        projectile.PitchRadians = pitch;
        projectile.PrevPitchRadians = pitch;

        if (projectile.Flags.RandomizeProjectile())
            projectile.SetRandomizeTicks();

        double speed = IsFastMonsters && projectile.Properties.FastSpeed > 0 ?
            projectile.Properties.FastSpeed : projectile.Properties.MissileMovementSpeed;

        Vec3D velocity = Vec3D.UnitSphere(angle, pitch) * speed;
        projectile.Velocity = velocity;

        projectile.PlaySeeSound(player != null
            ? new SoundContext(SoundEventType.WeaponFired, 0, ushort.MaxValue, 100)
            : default);

        if (projectile.Flags.NoClip() || (projectile.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0)
            return projectile;

        Vec3D testPos = projectile.Position;
        if (projectile.Properties.MissileMovementSpeed > 0)
        {
            // GZDoom P_CheckMissileSpawn(th, source->radius) steps forward by at most
            // min(vel * 0.5, shooter.Radius - 2): slow gore projectiles (e.g. Speed 3)
            // erupt at the body, while fast bullets (e.g. Speed 320 FastProjectiles)
            // stay at the muzzle instead of teleporting 160+ units past close enemies.
            double maxSpawnStep = Math.Max(0.0, shooter.Radius - 2.0);
            double forwardStep = spawnPosOverride.HasValue
                ? Math.Min(speed * 0.5, maxSpawnStep)
                : maxSpawnStep;
            testPos += Vec3D.UnitSphere(angle, pitch) * forwardStep;
        }

        if ((projectile.NoExplodeFloor || projectile.FloorHugger) && projectile.IsBlockedOnlyByFloorPlane())
            projectile.BlockingSectorPlane = null;
        if (projectile.CeilingHugger && projectile.IsBlockedOnlyByCeilingPlane())
            projectile.BlockingSectorPlane = null;

        // TryMoveXY will use the velocity of the projectile
        // A projectile spawned where it can't fit can cause BlockingSectorPlane or BlockingEntity (IsBlocked = true)
        if (!projectile.IsBlocked())
        {
            if (PhysicsManager.TryMoveXY(projectile, testPos.X, testPos.Y).Success)
            {
                projectile.Position = testPos;
                projectile.PrevPosition = testPos;
                projectile.Velocity = velocity;
                return projectile;
            }

            if (projectile.BouncedThisHit)
            {
                projectile.PrevPosition = projectile.Position;
                return projectile;
            }
        }

        projectile.Position = testPos;
        projectile.PrevPosition = testPos;
        HandleEntityHit(projectile, velocity, null);
        return null;
    }

    public virtual void FirePlayerHitscanBullets(Player shooter, int bulletCount, double spreadAngleRadians, double spreadPitchRadians, double pitch, double distance, bool autoAim,
        Func<DamageFuncParams, int>? damageFunc = null, DamageFuncParams damageParams = default)
    {
        double originalPitch = pitch;

        damageFunc ??= m_defaultDamageAction;

        if (autoAim)
        {
            Vec3D start = shooter.HitscanAttackPos;
            if (GetAutoAimAngle(shooter, start, shooter.AngleRadians, distance, out double autoAimPitch, out _, out _,
                tracers: Constants.AutoAimTracers))
            {
                pitch = autoAimPitch;
            }
        }

        if (Config.Developer.Render.Tracers && shooter.PlayerObj != null)
        {
            shooter.PlayerObj.Tracers.AddLookPath(shooter.HitscanAttackPos, shooter.AngleRadians, originalPitch, distance, Gametick);
            shooter.PlayerObj.Tracers.AddAutoAimPath(shooter.HitscanAttackPos, shooter.AngleRadians, pitch, distance, Gametick);
        }

        if (!damageParams.IgnorePlayerRefire && !shooter.Refire && bulletCount == 1)
        {
            int damage = damageFunc(damageParams);
            FireHitscan(shooter, shooter.AngleRadians, pitch, distance, damage);
            return;
        }

        for (int i = 0; i < bulletCount; i++)
        {
            int damage = damageFunc(damageParams);
            double angle = shooter.AngleRadians + (m_random.NextDiff() * spreadAngleRadians / 255);
            double newPitch = pitch + (m_random.NextDiff() * spreadPitchRadians / 255);
            FireHitscan(shooter, angle, newPitch, distance, damage);
        }
    }

    private int DefaultDamage(DamageFuncParams damageParams) => 5 * ((m_random.NextByte() % 3) + 1);

    public virtual Entity? FireHitscan(Entity shooter, double angle, double pitch, double distance, int damage,
        HitScanOptions options = HitScanOptions.Default, EntityDefinition? customPuff = null, bool noRandomPuffZ = false,
        Vec3F? railColor = null, string? customDamageType = null, double spawnOffsetXY = 0.0, double spawnOffsetZ = 0.0,
        int railDuration = 35, string? railSpawnClass = null, double railSparsity = 1.0, double railMaxDiff = 0.0, bool railFullbright = false,
        bool suppressDefaultRailColor = false)
    {
        var sinAngle = Math.Sin(angle);
        var cosAngle = Math.Cos(angle);
        var tanPitch = Math.Tan(pitch);
        var zOffset = tanPitch * distance;

        var intersect = Vec3D.Zero;
        var start = shooter.HitscanAttackPos;
        if (spawnOffsetXY != 0.0)
        {
            double rightAngle = angle - MathHelper.HalfPi;
            start.X += Math.Cos(rightAngle) * spawnOffsetXY;
            start.Y += Math.Sin(rightAngle) * spawnOffsetXY;
        }
        start.Z += spawnOffsetZ;
        var end = new Vec3D(start.X + cosAngle * distance, start.Y + sinAngle * distance, start.Z + zOffset);

        var bi = FireHitScan(shooter, start, end, angle, pitch, distance, damage, options,
            tanPitch, ref intersect, out var hitSector, out var hitPlane3D, customPuff, noRandomPuffZ, customDamageType);

        if ((options & HitScanOptions.DrawRail) != 0)
        {
            bool stoppedAtHit = (bi != null && (bi.Value.GetIndex(out _) == IntersectType.Line || (options & HitScanOptions.PassThroughEntities) == 0))
                || hitSector != null || hitPlane3D != null;
            Vec3D railEnd = stoppedAtHit ? intersect : end;

            EntityDefinition? spawnDef = !string.IsNullOrEmpty(railSpawnClass) &&
                !railSpawnClass.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? EntityManager.DefinitionComposer.GetByName(railSpawnClass)
                : null;

            if (spawnDef != null)
            {
                SpawnRailTrail(shooter, start, railEnd, angle, pitch, spawnDef, railSparsity, railMaxDiff, railFullbright);
            }
            else if (railColor.HasValue || !suppressDefaultRailColor)
            {
                var tracerOwner = shooter.PlayerObj ?? Player;
                if (tracerOwner != null)
                {
                    Vec3D visStart = start;
                    if (railColor.HasValue && shooter.IsPlayer && (spawnOffsetXY != 0.0 || spawnOffsetZ != 0.0))
                    {
                        Vec3D delta = railEnd - start;
                        double totalDist = delta.Length();
                        if (totalDist > 1.0)
                            visStart = start + delta * (Math.Min(totalDist * 0.5, shooter.Radius) / totalDist);
                    }
                    tracerOwner.Tracers.AddTracer(PrimitiveRenderType.Rail, (visStart, railEnd), Gametick,
                        railColor ?? (0.2f, 0.2f, 1), railDuration > 0 ? railDuration : 35);
                }
            }
        }

        if (bi == null)
            return null;

        if (bi.Value.GetIndex(out int index) == IntersectType.Entity)
            return DataCache.Entities[index];

        return null;
    }

    private void SpawnRailTrail(Entity shooter, in Vec3D start, in Vec3D railEnd, double angle, double pitch,
        EntityDefinition spawnDef, double sparsity, double maxDiff, bool railFullbright)
    {
        Vec3D delta = railEnd - start;
        double totalDist = delta.Length();
        if (totalDist < 1.0)
            return;

        Vec3D dir = delta / totalDist;
        double baseStep = sparsity < 1.0 ? 32.0 : sparsity;

        if (TryResolveSimpleRailParticle(spawnDef, out string texName, out float size, out float baseAlpha,
            out int lifetime, out bool frameBright, out var renderStyle))
        {
            // Stride dense trails (e.g. sparsity=1 over 2000u) to stay well within the particle budget,
            // scaling additive alpha proportionally so visual brightness matches GZDoom.
            double step = Math.Max(baseStep, Math.Max(4.0, totalDist / 256.0));
            float alpha = renderStyle == Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Add
                ? Math.Clamp(baseAlpha * (float)(step / baseStep), baseAlpha, 1.0f)
                : baseAlpha;
            bool fullbright = frameBright || railFullbright;
            double startDist = shooter.IsPlayer ? Math.Min(totalDist, Math.Max(step, shooter.Radius)) : 0.0;

            Vec3D jitter = Vec3D.Zero;
            for (double d = startDist; d <= totalDist; d += step)
            {
                if (maxDiff > 0.0)
                {
                    int rnd = m_random.NextByte();
                    if ((rnd & 1) != 0) jitter.X = Math.Clamp(jitter.X + ((rnd & 8) != 0 ? 1.0 : -1.0), -maxDiff, maxDiff);
                    if ((rnd & 2) != 0) jitter.Y = Math.Clamp(jitter.Y + ((rnd & 16) != 0 ? 1.0 : -1.0), -maxDiff, maxDiff);
                    if ((rnd & 4) != 0) jitter.Z = Math.Clamp(jitter.Z + ((rnd & 32) != 0 ? 1.0 : -1.0), -maxDiff, maxDiff);
                }
                Vec3D pos = start + dir * d + jitter;
                Particles.Spawn(pos.Float, Vec3F.Zero, Vec3F.Zero, Vec3F.One, size, 0f, alpha, 0f, lifetime,
                    fullbright, noTimeFreeze: false, textureName: texName, renderStyle: renderStyle, useSpriteOffsets: true);
            }
            return;
        }

        // Animated or scripted trail actor (e.g. PulseCannonBeamTrail, BFGLightningTrial_Small): spawn real actors with a safe cap.
        double actorStep = Math.Max(baseStep, totalDist / 64.0);
        double actorStartDist = shooter.IsPlayer ? Math.Min(totalDist, Math.Max(actorStep, shooter.Radius)) : 0.0;
        Vec3D actorJitter = Vec3D.Zero;
        for (double d = actorStartDist; d <= totalDist; d += actorStep)
        {
            if (maxDiff > 0.0)
            {
                int rnd = m_random.NextByte();
                if ((rnd & 1) != 0) actorJitter.X = Math.Clamp(actorJitter.X + ((rnd & 8) != 0 ? 1.0 : -1.0), -maxDiff, maxDiff);
                if ((rnd & 2) != 0) actorJitter.Y = Math.Clamp(actorJitter.Y + ((rnd & 16) != 0 ? 1.0 : -1.0), -maxDiff, maxDiff);
                if ((rnd & 4) != 0) actorJitter.Z = Math.Clamp(actorJitter.Z + ((rnd & 32) != 0 ? 1.0 : -1.0), -maxDiff, maxDiff);
            }
            Vec3D pos = start + dir * d + actorJitter;
            var trailActor = EntityManager.Create(spawnDef, pos, 0.0, angle, 0, default);
            if (trailActor != null && !trailActor.IsDisposed)
            {
                trailActor.SetOwner(shooter);
                trailActor.SetTarget(shooter);
                trailActor.PitchRadians = pitch;
                trailActor.PrevPitchRadians = pitch;
            }
        }
    }

    private bool TryResolveSimpleRailParticle(EntityDefinition def, out string texName, out float size,
        out float alpha, out int lifetime, out bool bright, out Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle renderStyle)
    {
        texName = string.Empty;
        size = 0f;
        alpha = 1f;
        lifetime = 1;
        bright = false;
        renderStyle = def.Properties.RenderStyle;

        if (def.HasScriptTickOverride || !def.SpawnState.HasValue)
            return false;

        int frameIdx = def.SpawnState.Value;
        EntityFrame? visibleFrame = null;
        for (int hops = 0; hops < 8; hops++)
        {
            if ((uint)frameIdx >= (uint)WorldStatic.Frames.Count)
                return false;
            var frame = WorldStatic.Frames[frameIdx];
            if (frame.IsNullFrame)
                return false;
            if (frame.ActionFunction != null)
                return false;
            if (frame.Ticks > 0)
            {
                visibleFrame = frame;
                break;
            }
            frameIdx = frame.NextFrameIndex;
        }

        if (visibleFrame == null || visibleFrame.Ticks <= 0 ||
            (visibleFrame.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop && !visibleFrame.NextFrame.IsNullFrame))
            return false;
        if (string.IsNullOrEmpty(visibleFrame.Sprite) || visibleFrame.Sprite.Equals("TNT1", StringComparison.OrdinalIgnoreCase))
            return false;

        char frameChar = (char)('A' + visibleFrame.Frame);
        string candidate0 = $"{visibleFrame.Sprite}{frameChar}0";
        string candidate1 = $"{visibleFrame.Sprite}{frameChar}1";
        var img = ArchiveCollection.ImageRetriever.Get(candidate0, Helion.Resources.ResourceNamespace.Sprites);
        if (img != null)
        {
            texName = candidate0;
        }
        else
        {
            img = ArchiveCollection.ImageRetriever.Get(candidate1, Helion.Resources.ResourceNamespace.Sprites);
            if (img != null)
                texName = candidate1;
            else
                return false;
        }

        if (img.Dimension.Width <= 0 || img.Dimension.Height <= 0)
            return false;

        double scaleX = def.Properties.ScaleX ?? def.Properties.Scale;
        double scaleY = def.Properties.ScaleY ?? def.Properties.Scale;
        if (scaleX <= 0.0) scaleX = 1.0;
        if (scaleY <= 0.0) scaleY = 1.0;
        if (Math.Abs(scaleX - scaleY) > 0.001)
            return false;

        int logicalW = img.LogicalDimension.Width > 0 ? img.LogicalDimension.Width : img.Dimension.Width;
        int logicalH = img.LogicalDimension.Height > 0 ? img.LogicalDimension.Height : img.Dimension.Height;
        size = (float)(Math.Max(logicalW, logicalH) * scaleX);
        alpha = (float)Math.Clamp(def.Properties.Alpha, 0.01, 1.0);
        lifetime = visibleFrame.Ticks;
        bright = visibleFrame.Properties.Bright;
        return size > 0f;
    }

    private void DamageMapObject(Entity entity, Line line, int damage)
    {
        var objectHealth = line.ObjectHealth;
        LineHealthGroup? group = null;
        if (line.ObjectHealth.HealthGroup > 0)
            m_lineHealthGroups.TryGetValue(line.ObjectHealth.HealthGroup, out group);

        if (!objectHealth.Damage(damage))
            return;

        bool killed = objectHealth.Health <= 0;
        if (objectHealth.DamageSpecial || killed)
        {
            ActivateSpecialLine(entity, line, ActivationContext.Always, 0, 0);
            if (group == null || !killed)
                return;

            for (int i = 0; i < group.Lines.Count; i++)
            {
                var groupLine = group.Lines[i];
                groupLine.ObjectHealth.Health = 0;
                if (line != groupLine)
                    ActivateSpecialLine(entity, groupLine, ActivationContext.Always, 0, 0);
            }
        }
    }

    public virtual BlockmapIntersect? FireHitScan(Entity shooter, Vec3D start, Vec3D end, double angle, double pitch, double distance, int damage,
        HitScanOptions options, double tanPitch, ref Vec3D intersect, out Sector? hitSector, out SectorPlane? hitPlane3D,
        EntityDefinition? customPuff = null, bool noRandomPuffZ = false, string? customDamageType = null, Sector? startSector = null)
    {
        hitSector = null;
        hitPlane3D = null;
        BlockmapIntersect? returnValue = null;
        var hitValues3D = new HitValues3D();
        var passThrough = (options & HitScanOptions.PassThroughEntities) != 0;
        var isRail = (options & HitScanOptions.DrawRail) != 0;
        double railCosAngle = isRail ? Math.Cos(angle) : 0.0;
        double railSinAngle = isRail ? Math.Sin(angle) : 0.0;
        var noCrossCheck = true;
        var skyClipped = false;
        Sector traceStartSector = startSector
            ?? ((start.X == shooter.Position.X && start.Y == shooter.Position.Y)
                ? shooter.Sector
                : ToSubsector(start.X, start.Y).Sector);
        Sector currentSector = traceStartSector;
        var seg = new Seg2D(start.XY, end.XY);
        var intersections = WorldStatic.Intersections;
        intersections.Clear();
        BlockmapTraverser.ShootTraverse(seg, intersections, includeEntities: (options & HitScanOptions.IgnoreEntities) == 0);

        var data = intersections.Data;
        int length = intersections.Length;

        var normalSolid = shooter.IsNormalByContext(start.Z, SolidContext.HitScan);

        for (int i = 0; i < length; i++)
        {
            ref var bi = ref data[i];
            var isLine = bi.GetIndex(out var index) == IntersectType.Line;

            if (isLine)
            {
                noCrossCheck = false;
                ref var line = ref Blockmap.BlockLines[index];

                // Calculate 3D intersection point and distance for this line
                var point = seg.FromTime(bi.SegTime);
                var segDistance = bi.SegTime * distance;
                var deltaZ = tanPitch * segDistance;
                var currentDistanceSquared = segDistance * segDistance + deltaZ * deltaZ;

                // Early exit if we've already found a closer 3D hit
                if (WorldStatic.Sector3D && currentDistanceSquared > hitValues3D.MinDistanceSquared3D)
                    break;

                intersect.X = point.X;
                intersect.Y = point.Y;
                intersect.Z = start.Z + deltaZ;

                if (damage != Constants.HitscanTestDamage && line.HasSpecial)
                {
                    var mapLine = Lines[line.LineId];
                    if (mapLine.ObjectHealth != ObjectHealth.Default)
                        DamageMapObject(shooter, mapLine, damage);
                    ActivateSpecialLine(shooter, mapLine, ActivationContext.HitscanImpactsWall, shooter.Position.X, shooter.Position.Y);
                }

                double floorZ, ceilingZ;
                // One-sided wall
                if (line.BackSector == null || line.BlockFlags.Hitscan || line.BlockFlags.Everything)
                {
                    floorZ = line.FrontSector.ToFloorZ(intersect);
                    ceilingZ = line.FrontSector.ToCeilingZ(intersect);

                    if (intersect.Z > floorZ && intersect.Z < ceilingZ)
                    {
                        // Direct wall hit - this is definitely the closest
                        returnValue = bi;
                        hitValues3D.ClearHit();
                        break;
                    }

                    if (IsSkyClipOneSided(line.FrontSector, floorZ, ceilingZ, intersect))
                    {
                        skyClipped = true;
                        break;
                    }

                    GetSectorPlaneIntersection(start, end, line.FrontSector, floorZ, ceilingZ, intersect.Z, ref intersect);
                    hitSector = line.FrontSector;
                    returnValue = bi;
                    hitValues3D.ClearHit();
                    break;
                }

                GetOrderedSectors(line, start, out var front, out var back);

                if (line.FrontSector != line.BackSector)
                {
                    if (IsSkyClipTwoSided(front, back, intersect))
                    {
                        if ((options & HitScanOptions.NoIgnoreSky) != 0)
                            returnValue = bi;
                        skyClipped = true;
                        break;
                    }

                    floorZ = front.ToFloorZ(intersect);
                    ceilingZ = front.ToCeilingZ(intersect);
                }
                else
                {
                    // Emulate doom behavior where the line would be ignored if self referencing
                    floorZ = double.MinValue;
                    ceilingZ = double.MaxValue;
                }

                // Check 3D sector blocking
                if (WorldStatic.Sector3D)
                {
                    Vec3D test3D = default;
                    var distance3D = double.MaxValue;
                    if (SegBlockedByHitScanSector3D(front, back, start, end, intersect, ref test3D, front, ref normalSolid, ref distance3D, out var sector3D, out var plane))
                    {
                        // Only update if this is closer than our previous best 3D hit
                        if (distance3D < hitValues3D.MinDistanceSquared3D)
                        {
                            hitValues3D.MinDistanceSquared3D = distance3D;
                            hitValues3D.MinReturnValue3D = bi;
                            hitValues3D.MinHitSector3D = sector3D?.FakeSector;
                            hitValues3D.MinHitSectorPlane3D = plane;
                            if (plane != null)
                                hitValues3D.MinIntersect3D = test3D;
                            else
                                hitValues3D.MinIntersect3D = intersect;
                        }
                    }
                }

                // Check standard blocking
                if (intersect.Z < floorZ || intersect.Z > ceilingZ)
                {
                    GetSectorPlaneIntersection(start, end, front, floorZ, ceilingZ, intersect.Z, ref intersect);
                    hitSector = front;
                    returnValue = bi;
                    hitValues3D.ClearHit();
                    break;
                }

                var opening = PhysicsManager.GetLineOpening(line.FrontSector, line.BackSector!);
                if ((floorZ != double.MinValue && opening.FloorZ > intersect.Z && intersect.Z > floorZ) ||
                    (ceilingZ != double.MaxValue && opening.CeilingZ < intersect.Z && intersect.Z < ceilingZ))
                {
                    returnValue = bi;
                    hitValues3D.ClearHit();
                    break;
                }

                if (line.FrontSector != line.BackSector)
                    currentSector = back;

                continue;
            }

            if (!isLine && shooter.Index != index)
            {
                var entity = DataCache.Entities[index];
                if (entity.IsDisposed)
                    continue;
                if (entity.BoxIntersects(start, end, ref intersect))
                {
                    if (WorldStatic.Sector3D)
                    {
                        // Early exit if we've already found a closer 3D hit
                        var currentDistanceSquared = start.DistanceSquared(intersect);
                        if (currentDistanceSquared >= hitValues3D.MinDistanceSquared3D)
                            break;

                        if (passThrough)
                        {
                            returnValue = bi;
                            if (damage != Constants.HitscanTestDamage)
                            {
                                string? dmgType = customDamageType ?? customPuff?.Properties.DamageType;
                                DamageEntity(entity, shooter, damage, DamageType.AlwaysApply, Thrust.Horizontal, customDamageType: dmgType);
                                var puffPos = isRail ? GetRailEntityHitPos(entity, start, intersect, railCosAngle, railSinAngle, tanPitch) : intersect;
                                CreateBloodOrPulletPuff(entity, puffPos, angle, distance, damage, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, shooter: shooter);
                            }
                            continue;
                        }

                        hitValues3D.ValidateEntityDistance3D = currentDistanceSquared;
                        hitValues3D.ValidateEntity3D = entity;
                        hitValues3D.ValidateEntityIntersect3D = intersect;
                        break;
                    }
                    else
                    {
                        returnValue = bi;

                        if (damage != Constants.HitscanTestDamage)
                        {
                            string? dmgType = customDamageType ?? customPuff?.Properties.DamageType;
                            DamageEntity(entity, shooter, damage, DamageType.AlwaysApply, Thrust.Horizontal, customDamageType: dmgType);
                            var puffPos = isRail ? GetRailEntityHitPos(entity, start, intersect, railCosAngle, railSinAngle, tanPitch) : intersect;
                            CreateBloodOrPulletPuff(entity, puffPos, angle, distance, damage, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, shooter: shooter);
                        }
                        if (!passThrough)
                            break;
                    }
                }
            }
        }

        if (intersect.X == 0 && intersect.Y == 0 && intersect.Z == 0)
            intersect = end;

        if (WorldStatic.Sector3D)
        {
            // Calculate the plane intersection point of this sector and then all 3d sectors of this sector.
            // Set whichever is closest.
            Vec3D currentPlaneIntersect = default;
            var currentDistanceSquared = double.MaxValue;
            if (IntersectPlane(traceStartSector.Ceiling, traceStartSector.Floor, traceStartSector, start, end, ref currentPlaneIntersect, out _))
                currentDistanceSquared = start.DistanceSquared(currentPlaneIntersect);

            var distance3D = double.MaxValue;
            if (hitValues3D.MinReturnValue3D != null && !SegBlockedByHitScanSector3D(traceStartSector, null, start, end, intersect, ref hitValues3D.MinIntersect3D, traceStartSector, ref normalSolid, ref distance3D, out _, out _) 
                || (distance3D <= hitValues3D.MinDistanceSquared3D && distance3D <= currentDistanceSquared && currentDistanceSquared != double.MaxValue))
            {
                returnValue = null;
            }
            else if (noCrossCheck)
            {
                if (SegBlockedByHitScanSector3D(traceStartSector, null, start, end, intersect, ref hitValues3D.MinIntersect3D, traceStartSector, ref normalSolid, ref distance3D, out var hitSector3D, out var hitPlane))
                {
                    intersect = hitValues3D.MinIntersect3D;
                    returnValue = null;
                    hitValues3D.MinReturnValue3D = new();
                    hitValues3D.MinHitSector3D = hitSector3D?.FakeSector;
                    hitValues3D.MinHitSectorPlane3D = hitPlane;
                }
                else if (GetSectorPlaneIntersection(start, end, traceStartSector, traceStartSector.ToFloorZ(end), traceStartSector.ToCeilingZ(end), end.Z, ref intersect))
                {
                    bool isFloor = end.Z <= traceStartSector.ToFloorZ(end);
                    bool isSky = ArchiveCollection.TextureManager.IsSkyTexture(
                        isFloor ? traceStartSector.Floor.TextureHandle : traceStartSector.Ceiling.TextureHandle);
                    if (!isSky || (options & HitScanOptions.NoIgnoreSky) != 0)
                        hitSector = traceStartSector;
                    intersect = currentPlaneIntersect;
                }
            }
            else if (!skyClipped && returnValue == null && hitValues3D.MinReturnValue3D == null && hitValues3D.ValidateEntity3D == null)
            {
                double endFloorZ = currentSector.ToFloorZ(end);
                double endCeilZ = currentSector.ToCeilingZ(end);
                if (GetSectorPlaneIntersection(start, end, currentSector, endFloorZ, endCeilZ, end.Z, ref intersect))
                {
                    bool isFloor = end.Z <= endFloorZ;
                    bool isSky = ArchiveCollection.TextureManager.IsSkyTexture(
                        isFloor ? currentSector.Floor.TextureHandle : currentSector.Ceiling.TextureHandle);
                    if (!isSky || (options & HitScanOptions.NoIgnoreSky) != 0)
                        hitSector = currentSector;
                }
            }

            if (hitValues3D.ValidateEntity3D != null && distance3D > hitValues3D.ValidateEntityDistance3D)
            {
                var hitEntity = true;
                if (noCrossCheck && 
                    SegBlockedByHitScanSector3D(traceStartSector, null, start, end, intersect, ref hitValues3D.MinIntersect3D, traceStartSector, ref normalSolid, ref distance3D, out var hitSector3D, out var hitPlane) &&
                    distance3D <= hitValues3D.ValidateEntityDistance3D)
                {
                    intersect = hitValues3D.MinIntersect3D;
                    returnValue = null;
                    hitValues3D.MinReturnValue3D = new();
                    hitValues3D.MinHitSector3D = hitSector3D?.FakeSector;
                    hitValues3D.MinHitSectorPlane3D = hitPlane;
                    hitEntity = false;
                }

                if (hitEntity && !hitValues3D.ValidateEntity3D.IsDisposed)
                {
                    intersect = hitValues3D.ValidateEntityIntersect3D;
                    if (damage != Constants.HitscanTestDamage)
                    {
                        string? dmgType = customDamageType ?? customPuff?.Properties.DamageType;
                        DamageEntity(hitValues3D.ValidateEntity3D, shooter, damage, DamageType.AlwaysApply, Thrust.Horizontal, customDamageType: dmgType);
                        var puffPos = isRail
                            ? GetRailEntityHitPos(hitValues3D.ValidateEntity3D, start, hitValues3D.ValidateEntityIntersect3D, railCosAngle, railSinAngle, tanPitch)
                            : hitValues3D.ValidateEntityIntersect3D;
                        CreateBloodOrPulletPuff(hitValues3D.ValidateEntity3D, puffPos, angle, distance, damage, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, shooter: shooter);
                    }
                    return new()
                    {
                        Index = hitValues3D.ValidateEntity3D.Index | BlockmapIntersect.EntityFlag
                    };
                }
            }
        }
        else if (!skyClipped && returnValue == null)
        {
            double endFloorZ = currentSector.ToFloorZ(end);
            double endCeilZ = currentSector.ToCeilingZ(end);
            if (GetSectorPlaneIntersection(start, end, currentSector, endFloorZ, endCeilZ, end.Z, ref intersect))
            {
                bool isFloor = end.Z <= endFloorZ;
                bool isSky = ArchiveCollection.TextureManager.IsSkyTexture(
                    isFloor ? currentSector.Floor.TextureHandle : currentSector.Ceiling.TextureHandle);
                if (!isSky || (options & HitScanOptions.NoIgnoreSky) != 0)
                    hitSector = currentSector;
            }
        }

        // Apply deferred 3D hit if it was the closest and we didn't find a concrete blocker
        if (hitValues3D.MinReturnValue3D != null && returnValue == null)
        {
            returnValue = hitValues3D.MinReturnValue3D;
            intersect = hitValues3D.MinIntersect3D;
            hitPlane3D = hitValues3D.MinHitSectorPlane3D;
            // 3D sector plane takes priority
            hitSector = hitPlane3D == null ? hitValues3D.MinHitSector3D : null;
        }

        if (damage != Constants.HitscanTestDamage && (damage > 0 || customPuff != null))
        {
            if (returnValue != null)
            {
                // Entity hits already spawned their blood/puff inside the traversal loop (or 3D validation block);
                // only wall/floor/ceiling/3D-plane hits need a puff spawned here.
                bool isLine = returnValue.Value.GetIndex(out var index) == IntersectType.Line;
                if (isLine)
                {
                    if (hitSector == null && hitValues3D.MinHitSectorPlane3D == null)
                    {
                        int hitLineId = Blockmap.BlockLines[index].LineId;
                        if ((uint)hitLineId < (uint)Lines.Count)
                            Decals.SpawnFromHitscanWall(this, Lines[hitLineId], start, intersect, shooter, customPuff);
                        MoveIntersectCloser(start, ref intersect, angle, returnValue.Value.SegTime * distance);
                    }
                    else if (hitPlane3D == null && hitSector?.Sector3D != null && hitValues3D.MinReturnValue3D.HasValue)
                        MoveIntersectCloser(start, ref intersect, angle, hitValues3D.MinReturnValue3D.Value.SegTime * distance);

                    if (hitValues3D.MinHitSectorPlane3D != null && hitValues3D.MinHitSectorPlane3D.Facing == SectorPlaneFace.Floor)
                        intersect.Z -= Constants.CeilingPlaneOffset;

                    CreateBloodOrPulletPuff(null, intersect, angle, distance, damage, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, shooter: shooter);
                }
            }
            else if (hitSector != null)
            {
                bool isFloor = end.Z <= hitSector.ToFloorZ(end);
                bool isSky = ArchiveCollection.TextureManager.IsSkyTexture(
                    isFloor ? hitSector.Floor.TextureHandle : hitSector.Ceiling.TextureHandle);
                if (!isSky)
                    CreateBloodOrPulletPuff(null, intersect, angle, distance, damage, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, shooter: shooter);
            }
        }

        return returnValue;
    }

    private bool SegBlockedByHitScanSector3D(Sector front, Sector? back, in Vec3D start, in Vec3D end, in Vec3D intersect, ref Vec3D hitIntersect, 
        Sector frontSector, ref bool normalSolid, ref double minDistanceSquared3D, out Sector3D? sector3D, out SectorPlane? plane, bool earlyExit = false)
    {
        Vec3D minHit = default;
        plane = null;
        sector3D = null;
        SectorPlane? hitPlane = null;

        CheckForBlockedHitScanSector3D(start, end, intersect, frontSector, normalSolid, ref minHit, ref hitPlane, ref minDistanceSquared3D, front, earlyExit, out var hitSector3D);
        if (back != null)
            CheckForBlockedHitScanSector3D(start, end, intersect, frontSector, normalSolid, ref minHit, ref hitPlane, ref minDistanceSquared3D, back, earlyExit, out hitSector3D);

        if (hitSector3D != null)
            normalSolid = (hitSector3D.Flags & SectorFlags3D.ShootInvert) == 0;

        if (minDistanceSquared3D < start.DistanceSquared(end))
        {
            hitIntersect = minHit;
            if (hitPlane == null)
                sector3D = hitSector3D;
            plane = hitPlane;
            return true;
        }

        return false;
    }

    private void CheckForBlockedHitScanSector3D(in Vec3D start, in Vec3D end, in Vec3D intersect, Sector frontSector,
        bool normalSolid, ref Vec3D minHit, ref SectorPlane? hitPlane, ref double minDistanceSquared3D, Sector sector, bool earlyExit, out Sector3D? hitSector3D)
    {
        hitSector3D = null;
        Vec3D test = default;
        for (int i = 0; i < sector.Sectors3D.Length; i++)
        {
            var sector3D = sector.Sectors3D[i];

            if (!normalSolid)
            {
                if ((sector3D.Flags & SectorFlags3D.ShootInvert) != 0)
                    continue;
            }
            else
            {
                if (!sector3D.IsSolidByContext(SolidContext.HitScan))
                    continue;
            }

            if (frontSector != sector && sector3D.ControlBottom.Z <= intersect.Z && sector3D.ControlTop.Z >= intersect.Z)
            {
                if (earlyExit)
                {
                    hitPlane = null;
                    hitSector3D = sector3D;
                    minHit = intersect;
                    minDistanceSquared3D = 0;
                    return;
                }

                var distance = start.DistanceSquared(intersect);
                if (distance < minDistanceSquared3D)
                {
                    hitPlane = null;
                    hitSector3D = sector3D;
                    minHit = intersect;
                    minDistanceSquared3D = distance;
                    return;
                }
            }

            if (IntersectPlane3D(sector3D, start, end, ref test, out var testPlane))
            {
                if (earlyExit)
                {
                    hitPlane = testPlane;
                    minHit = test;
                    minDistanceSquared3D = start.DistanceSquared(test);
                    return;
                }

                var distance = start.DistanceSquared(test);
                if (distance <= minDistanceSquared3D)
                {
                    hitSector3D = sector3D;
                    hitPlane = testPlane;
                    minHit = test;
                    minDistanceSquared3D = distance;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IntersectPlane3D(Sector3D sector3D, Vec3D start, Vec3D end, ref Vec3D intersect, out SectorPlane? plane)
    {
        return IntersectPlane(sector3D.ControlTop, sector3D.ControlBottom, sector3D.ParentSector, start, end, ref intersect, out plane);
    }

    private bool IntersectPlane(SectorPlane top, SectorPlane bottom, Sector sector, Vec3D start, Vec3D end, ref Vec3D intersect, out SectorPlane? plane)
    {
        plane = null;

        var checkTopZ = top.Z;
        var checkBottomZ = bottom.Z;
        if (start.Z <= top.Z && start.Z >= bottom.Z)
            (checkTopZ, checkBottomZ) = (checkBottomZ, checkTopZ);

        if (start.Z < checkBottomZ && bottom.Plane.Intersects(start, end, ref intersect) && PointInSector(sector, intersect))
        {
            plane = bottom;
            return true;
        }

        if (start.Z > checkTopZ && top.Plane.Intersects(start, end, ref intersect) && PointInSector(sector, intersect))
        {
            intersect.Z -= Constants.CeilingPlaneOffset;
            plane = top;
            return true;
        }

        return false;
    }

    private bool PointInSector(Sector sector, in Vec3D point)
    {
        var subsector = ToSubsector(point.X, point.Y);
        return subsector.Sector == sector;
    }

    internal bool TryGetDamageMobjReentryContext(Entity target, out DamageType damageType, out Thrust thrust, out DamageEntityOptions options)
    {
        if (m_damageMobjReentry.Active && m_damageMobjReentry.TargetId == target.Id)
        {
            damageType = m_damageMobjReentry.DamageType;
            thrust = m_damageMobjReentry.Thrust;
            options = m_damageMobjReentry.Options;
            return true;
        }
        damageType = DamageType.Normal;
        thrust = Thrust.HorizontalAndVertical;
        options = DamageEntityOptions.Default;
        return false;
    }

    public virtual bool DamageEntity(Entity target, Entity? source, int damage, DamageType damageType,
        Thrust thrust = Thrust.HorizontalAndVertical, Sector? sectorSource = null, DamageEntityOptions options = DamageEntityOptions.Default,
        string? customDamageType = null)
    {
        bool forced = (options & DamageEntityOptions.Forced) != 0;
        if (target.IsDisposed || (!forced && (!target.Flags.Shootable() || target.Flags.Dormant())) || damage == 0 || target.IsDead())
            return false;

        if (target.ScriptTickQuiescent || target.HasTickQuiescentInventory)
            ZScriptRuntime?.WakeEntityTickQuiescence(target);

        if (string.IsNullOrEmpty(customDamageType) && source != null && !source.IsDisposed)
        {
            if (!string.IsNullOrEmpty(source.ScriptDamageType))
                customDamageType = source.ScriptDamageType;
            else if (!string.IsNullOrEmpty(source.Definition.Properties.DamageType))
                customDamageType = source.Definition.Properties.DamageType;
            else if ((source.ZDoomFlags & ZDoomEntityFlags.IceDamage) != 0)
                customDamageType = "Ice";
        }

        if (ZScriptRuntime != null && target.Definition.HasScriptDamageMobj)
        {
            var dmgSrc = source != null && !source.IsDisposed ? (source.Owner() ?? source) : null;
            double dmgAng = source != null && !source.IsDisposed ? source.Position.Angle(target.Position) * (180.0 / Math.PI) : 0.0;
            int scriptDmgFlags = 0;
            if ((options & DamageEntityOptions.NoArmor) != 0) scriptDmgFlags |= 1;
            if ((options & DamageEntityOptions.NoProtect) != 0) scriptDmgFlags |= 2;
            if ((options & DamageEntityOptions.NoFactor) != 0) scriptDmgFlags |= 4;
            if (forced) scriptDmgFlags |= 8;
            if (thrust == Thrust.None) scriptDmgFlags |= 32;
            if ((options & DamageEntityOptions.NoPain) != 0) scriptDmgFlags |= 64;

            var prevReentry = m_damageMobjReentry;
            m_damageMobjReentry = new DamageMobjReentryContext(target.Id, damageType, thrust, options, active: true);
            try
            {
                if (ZScriptRuntime.TryInvokeDamageMobj(target, source, dmgSrc, damage, customDamageType, scriptDmgFlags, dmgAng, out int dealt))
                    return dealt > 0;
            }
            finally
            {
                m_damageMobjReentry = prevReentry;
            }
        }

        if (source != null && !source.IsDisposed && source.Owner() == target && !forced)
        {
            damage = (int)(damage * source.Properties.SelfDamageFactor);
            if (damage == 0)
                return false;
        }

        if (damage < Entity.KillDamage && !forced)
        {
            if (ZScriptRuntime != null && (options & DamageEntityOptions.NoProtect) == 0)
            {
                var dmgAttacker = source != null && !source.IsDisposed ? (source.Owner() ?? source) : null;
                bool hasScriptDamageHooks =
                    target.DamageScriptInventoryCount > 0 ||
                    (target.PlayerObj != null && target.PlayerObj.Inventory.HasScriptDamagePowerup) ||
                    (dmgAttacker != null && (dmgAttacker.DamageScriptInventoryCount > 0 ||
                        (dmgAttacker.PlayerObj != null && dmgAttacker.PlayerObj.Inventory.HasScriptDamagePowerup)));
                if (hasScriptDamageHooks)
                {
                    damage = ZScriptRuntime.ModifyDamage(target, source, dmgAttacker, damage, customDamageType, 0);
                    if (damage <= 0 || target.IsDisposed)
                        return false;
                }
            }
            if (source != null && !source.IsDisposed)
            {
                var attacker = source.Owner() ?? source;
                if (attacker.PlayerObj is { } attackerPlayer && attacker != target)
                {
                    double powerDmgMult = attackerPlayer.Inventory.GetPowerDamageMultiplier(customDamageType);
                    if (Math.Abs(powerDmgMult - 1.0) > 1e-6)
                        damage = Math.Max(0, (int)(damage * powerDmgMult));
                }
            }
            if (target.PlayerObj is { } targetPlayer && (options & DamageEntityOptions.NoProtect) == 0)
            {
                double powerProtMult = targetPlayer.Inventory.GetPowerProtectionMultiplier(customDamageType);
                if (Math.Abs(powerProtMult - 1.0) > 1e-6)
                    damage = Math.Max(0, (int)(damage * powerProtMult));
            }
            if (damage <= 0)
                return false;

            if ((options & DamageEntityOptions.NoFactor) == 0)
            {
                if (!string.IsNullOrEmpty(customDamageType) &&
                    target.Definition.Properties.DamageFactors != null &&
                    target.Definition.Properties.DamageFactors.TryGetValue(customDamageType, out double typedFactor))
                {
                    if (typedFactor <= 0.0)
                        return false;
                    damage = (int)(damage * typedFactor);
                }
                else if (string.IsNullOrEmpty(customDamageType) &&
                    target.Definition.Properties.DamageFactors != null &&
                    target.Definition.Properties.DamageFactors.TryGetValue("Normal", out double normalFactor))
                {
                    if (normalFactor <= 0.0)
                        return false;
                    damage = (int)(damage * normalFactor);
                }
                if (target.Definition.Properties.DamageFactor != 1.0)
                {
                    if (target.Definition.Properties.DamageFactor <= 0.0)
                        return false;
                    damage = (int)(damage * target.Definition.Properties.DamageFactor);
                }
            }
            if (damage <= 0)
                return false;
        }

        if ((target.ZDoomFlags & ZDoomEntityFlags.DontThrust) != 0 ||
            (source != null && (source.ZDoomFlags & ZDoomEntityFlags.NoDamageThrust) != 0))
            thrust = Thrust.None;

        Vec3D thrustVelocity = Vec3D.Zero;
        if (source != null && thrust != Thrust.None)
        {
            Vec3D savePos = source.Position;
            // Check if the source is owned by this target and the same position and move to get a valid thrust angle. (player shot missile against wall)
            if (source.Owner() == target && source.Position.XY == target.Position.XY)
            {
                Vec3D move = (source.Position.XY + Vec2D.UnitCircle(target.AngleRadians) * 2).To3D(source.Position.Z);
                source.Position = move;
            }

            var angle = source.Position.Angle(target.Position);
            var thrustAmount = damage * source.ProjectileKickBack * 0.125 / Math.Max(1, target.EffectiveMass);

            // Silly vanilla doom feature that allows target to be thrown forward sometimes
            if (damage < 40 && damage > target.Health &&
                target.Position.Z - source.Position.Z > 64 && (m_random.NextByte() & 1) != 0)
            {
                angle += Math.PI;
                thrustAmount *= 4;
            }

            if (thrust == Thrust.HorizontalAndVertical)
            {
                var pitch = 0.0;
                var zEqual = Math.Abs(target.Position.Z - source.Position.Z) <= double.Epsilon;
                var xyEqual = Math.Abs(source.Position.X - target.Position.X) <= 1.0 && Math.Abs(source.Position.Y - target.Position.Y) <= 1.0;
                // Player rocket jumping check, back up the source Z to get a valid pitch
                // Only done for players, otherwise blowing up enemies will launch them in the air
                if (zEqual && target.IsPlayer && source.Owner() == target)
                {
                    var sourcePos = new Vec3D(source.Position.X, source.Position.Y, source.Position.Z - 1.0);
                    pitch = sourcePos.Pitch(target.Position, 0.0);
                }
                else if (source.Position.Z < target.Position.Z || source.Position.Z > target.Position.Z + target.Height)
                {
                    var sourcePos = source.CenterPoint;
                    var targetPos = target.Position;
                    if (source.Position.Z > target.Position.Z + target.Height)
                        targetPos.Z += target.Height;
                    pitch = sourcePos.Pitch(targetPos, sourcePos.XY.Distance(targetPos.XY));
                }

                if (!xyEqual)
                    thrustVelocity = Vec3D.UnitSphere(angle, 0.0);

                thrustVelocity.Z = Math.Sin(pitch);
            }
            else
            {
                thrustVelocity = Vec3D.UnitSphere(angle, 0.0);
            }

            thrustVelocity *= thrustAmount;
            if (savePos != source.Position)
                source.Position = savePos;
        }

        int effectivePainChance = target.Properties.PainChance;
        if (!string.IsNullOrEmpty(customDamageType) &&
            target.Definition.Properties.PainChances != null &&
            target.Definition.Properties.PainChances.TryGetValue(customDamageType, out int typedPainChance))
            effectivePainChance = typedPainChance;

        var setPainState = (options & DamageEntityOptions.NoPain) == 0 && m_random.NextByte() < effectivePainChance;
        if (source != null && (options & DamageEntityOptions.NoPain) == 0)
        {
            if ((source.ZDoomFlags & ZDoomEntityFlags.Painless) != 0)
                setPainState = false;
            else if ((source.ZDoomFlags & ZDoomEntityFlags.ForcePain) != 0 && !target.ScriptNoPain)
                setPainState = true;
        }
        if (target.PlayerObj != null)
        {
            damage = (int)(damage * WorldStatic.DamageReceiveMultiplier);
            // Voodoo dolls did not take sector damage in the original
            if (target.PlayerObj.IsVooDooDoll && sectorSource != null)
                return false;
            // Sector damage is applied to real players, but not their voodoo dolls
            if (sectorSource == null)
                ApplyVooDooDamage(target.PlayerObj, damage, setPainState);
        }
        else if (source?.PlayerObj != null)
        {
            damage = (int)(damage * WorldStatic.DamageApplyMultiplier);
        }

        bool wasAlive = !target.IsDead();
        var success = target.Damage(source, damage, setPainState, damageType, options, customDamageType);
        if ((success || target.IsInvulnerable) && !target.IsDisposed)
        {
            target.Velocity += thrustVelocity;
            target.WakeForTick();
        }

        if (success && source != null && !source.IsDisposed && damage > 0 && damage < Entity.KillDamage)
        {
            var drainAttacker = source.Owner() ?? source;
            if (drainAttacker != target && drainAttacker.PlayerObj is { } drainPlayer && !drainPlayer.IsDead() &&
                drainPlayer.Inventory.IsPowerupActive(PowerupType.Drain))
            {
                int steal = Math.Max(1, damage / 2);
                int maxHealth = drainPlayer.GetEffectiveMaxHealth();
                if (drainPlayer.Health < maxHealth)
                    drainPlayer.Health = Math.Min(maxHealth, drainPlayer.Health + steal);
            }
        }

        if (success && ZScriptRuntime != null && !target.IsDisposed)
        {
            var inflictor = source != null && !source.IsDisposed ? source : null;
            var damageSource = inflictor != null ? (inflictor.Owner() ?? inflictor) : null;
            if (damageSource != null && damageSource.IsDisposed)
                damageSource = null;
            double dmgAngle = inflictor != null ? inflictor.Position.Angle(target.Position) * (180.0 / Math.PI) : 0.0;
            ZScriptRuntime.Events.OnWorldThingDamaged(target, damageSource, damage, inflictor, customDamageType, 0, dmgAngle);
            if (wasAlive && !target.IsDisposed && target.IsDead())
            {
                ZScriptRuntime.Events.OnWorldThingDied(target, inflictor, damageSource, customDamageType);
                if (target.PlayerObj != null)
                    ZScriptRuntime.Events.OnPlayerDied(target.PlayerObj.PlayerNumber);
            }
        }

        return success;
    }

    public virtual void ApplyVelocity(Entity entity, Vec3D velocity)
    {
        entity.Velocity = velocity;
        entity.WakeForTick();
    }

    public virtual bool SetPosition(Entity entity, Vec3D pos, bool checkBlocking)
    {
        if (IsPositionBlocked(entity, pos))
            return false;

        entity.UnlinkFromWorld();
        entity.Position = pos;
        Link(entity);
        entity.PrevPosition = entity.Position;
        return true;
    }

    public virtual bool GiveItem(Player player, Entity item, EntityFlags? flags, out EntityDefinition definition, bool pickupFlash = true)
    {
        if (!item.Definition.IgnoreVanillaSpriteLookup &&
            ArchiveCollection.Definitions.DehackedDefinition != null &&
            GetDehackedPickup(ArchiveCollection.Definitions.DehackedDefinition, item, out var vanillaDef))
        {
            definition = vanillaDef;
            flags = GetCombinedPickupFlags(vanillaDef.Flags, flags);
            return GiveItemInternal(player, vanillaDef, flags, pickupFlash);
        }
        else if (item.Definition.Properties.TranslatedPickups != null)
        {
            bool success = false;
            definition = item.Definition.Properties.TranslatedPickupDisplay ?? item.Definition;
            foreach (var pickupDef in item.Definition.Properties.TranslatedPickups)
            {
                var pickupFlags = GetCombinedPickupFlags(pickupDef.Flags, flags);
                if (GiveItemInternal(player, pickupDef, pickupFlags, pickupFlash))
                    success = true;
            }

            return success;
        }

        definition = item.Definition;
        if (ArchiveCollection.Definitions.DehackedDefinition == null &&
            definition.IsType(Inventory.WeaponClassName) &&
            EntityManager.DefinitionComposer.HasReplacement(definition.Name))
        {
            var replacement = EntityManager.DefinitionComposer.GetByName(definition.Name);
            if (replacement != null && replacement.IsType(Inventory.WeaponClassName) && !replacement.IsType("RandomSpawner"))
                definition = replacement;
        }
        return GiveItemInternal(player, definition, flags, pickupFlash, item.ScriptDropAmount > 0 ? item.ScriptDropAmount : -1,
            skipScriptTryPickup: ReferenceEquals(item, m_preparedPickupItem),
            weaponAmmoGive1: item.ScriptWeaponAmmoGive1,
            weaponAmmoGive2: item.ScriptWeaponAmmoGive2);
    }

    private bool GiveItemInternal(Player player, EntityDefinition pickupDef, EntityFlags? flags, bool pickupFlash, int amount = -1,
        bool skipScriptTryPickup = false, int? weaponAmmoGive1 = null, int? weaponAmmoGive2 = null)
    {
        if (player.IsVooDooDoll)
            return GiveVooDooItem(player, pickupDef, flags, pickupFlash);

        if (ZScriptRuntime != null && pickupDef.ScriptClass != null &&
            (pickupDef.ScriptClass.IsCustomInventory || (pickupDef.ScriptClass.IsInventory && !pickupDef.ScriptClass.IsNative && !pickupDef.IsType(Inventory.WeaponClassName))))
        {
            int scriptAmount = amount > 0
                ? amount
                : (pickupDef.IsType(Inventory.AmmoClassName) ? Math.Max(1, pickupDef.Properties.Inventory.Amount) : 1);
            return ZScriptRuntime.GiveScriptInventory(player, pickupDef.Name, scriptAmount,
                includeNativePlayerInventory: true, pickupFlags: flags, pickupFlash: pickupFlash,
                skipScriptTryPickup: skipScriptTryPickup);
        }

        if (pickupDef.IsType("CustomInventory"))
        {
            bool pickedUp = ExecuteCustomInventoryPickup(player, pickupDef);
            if (pickedUp && pickupFlash && !player.IsDead())
                player.BonusCount = pickupDef.Properties.Inventory.PickupBonusCount;
            return pickedUp;
        }

        return player.GiveItem(pickupDef, flags, pickupFlash, amount, weaponAmmoGive1: weaponAmmoGive1, weaponAmmoGive2: weaponAmmoGive2);
    }

    private static EntityFlags GetCombinedPickupFlags(EntityFlags dehackedFlags, EntityFlags? flags)
    {
        // Need to carry over flags that are modified by the world and affect pickups
        if (flags.HasValue)
        {
            dehackedFlags.SetDropped(flags.Value.Dropped());
            dehackedFlags.SetSpecialStaySingle(flags.Value.SpecialStaySingle());
            dehackedFlags.SetSpecialStayCooperative(flags.Value.SpecialStayCooperative());
            dehackedFlags.SetSpecialStayDeathmatch(flags.Value.SpecialStayDeathmatch());
        }

        return dehackedFlags;
    }

    private bool GetDehackedPickup(DehackedDefinition dehacked, Entity item, [NotNullWhen(true)] out EntityDefinition? definition)
    {
        // Vanilla determined pickups by the sprite name
        // E.g. batman doom has an enemy that drops a shotgun with the blue key sprite
        if (!dehacked.PickupLookup.TryGetValue(item.FrameState.Frame.Sprite, out string? def))
        {
            definition = null;
            return false;
        }

        definition = ArchiveCollection.EntityDefinitionComposer.ResolveInventoryDefinition(def);
        return definition != null && !definition.IsType("RandomSpawner");
    }

    public virtual void PerformItemPickup(Entity entity, Entity item)
    {
        if (entity.PlayerObj == null || entity.PlayerObj.IsDead())
            return;

        var shouldStay = ShouldItemStay(item);
        if (shouldStay && entity.PlayerObj.HasItemOrWeapon(item.Definition))
            return;

        int health = entity.PlayerObj.Health;
        bool preparedTryPickup = false;
        if (ZScriptRuntime != null && item.Definition.ScriptClass is { HasCustomTryPickup: true } pickupCls &&
            (pickupCls.HasCustomPickupMessage ||
             item.Definition.IsType(Inventory.HealthClassName) ||
             item.Definition.IsType(Inventory.BasicArmorPickupClassName) ||
             item.Definition.IsType(Inventory.BasicArmorBonusClassName)))
        {
            if (!ZScriptRuntime.PrepareScriptPickup(entity.PlayerObj, item))
                return;
            preparedTryPickup = true;
        }
        bool handledByScript = false;
        bool scriptPickupGood = false;
        bool droppedCurrentWeapon = false;
        if (ZScriptRuntime != null &&
            (item.Definition.IsType(EntityDefinitionType.Inventory) ||
             item.Definition.IsType(Inventory.WeaponClassName) ||
             item.Definition.ScriptClass is { IsInventory: true }))
        {
            handledByScript = ZScriptRuntime.TryHandlePickup(entity.PlayerObj, item, out scriptPickupGood, out droppedCurrentWeapon);
        }

        bool gave;
        EntityDefinition definition;
        if (handledByScript)
        {
            if (!scriptPickupGood)
                return;

            gave = true;
            definition = item.Definition;
            if (!entity.PlayerObj.IsDead() && !definition.InventoryNoScreenBlink)
                entity.PlayerObj.BonusCount = definition.Properties.Inventory.PickupBonusCount;
        }
        else
        {
            Entity? prevPrepared = m_preparedPickupItem;
            if (preparedTryPickup)
                m_preparedPickupItem = item;
            try
            {
                gave = GiveItem(entity.PlayerObj, item, item.Flags, out definition);
            }
            finally
            {
                m_preparedPickupItem = prevPrepared;
            }
            if (gave && droppedCurrentWeapon && definition.IsType(Inventory.WeaponClassName) && !definition.Flags.WeaponNoAutoSwitch())
            {
                var upgradedWeapon = entity.PlayerObj.Inventory.Weapons.GetWeapon(definition.Name);
                if (upgradedWeapon != null &&
                    !ReferenceEquals(entity.PlayerObj.PendingWeapon, upgradedWeapon) &&
                    !ReferenceEquals(entity.PlayerObj.Weapon, upgradedWeapon))
                {
                    entity.PlayerObj.ChangeWeapon(upgradedWeapon, allowInstantInterrupt: false);
                }
            }
        }
        if (!gave)
            return;

        if (item.IsDisposed)
            return;

        if (entity.PlayerObj != null)
        {
            PlayerPickedUpItem(entity.PlayerObj, item, health, definition);
            StartScript(HelionACS.ScriptType.Pickup, [], entity, null, false);
        }

        if (!shouldStay)
        {
            ActivateEntitySpecial(entity, item);
            EntityManager.Destroy(item);
        }
    }

    public virtual void ClearInventory(Player player)
    {
        player.Inventory.Clear();
    }

    public virtual bool GiveInventory(Player player, ReadOnlySpan<char> className, int amount)
    {
        var def = EntityManager.DefinitionComposer.ResolveInventoryDefinition(className);
        if (def == null)
            return false;

        if (def.IsType("CustomInventory"))
        {
            bool any = false;
            int count = Math.Max(1, amount);
            for (int i = 0; i < count; i++)
            {
                if (ExecuteCustomInventoryPickup(player, def))
                    any = true;
            }
            return any;
        }

        return player.GiveItem(def, null, pickupFlash: false, amount: amount, allowWhenDead: true);
    }

    public virtual void TakeInventory(Player player, ReadOnlySpan<char> className, int amount)
    {
        player.Inventory.Remove(className, amount);
    }

    private void ActivateEntitySpecial(Entity activator, Entity entity)
    {
        if (entity.Special != ZDoomLineSpecialType.None)
            SpecialManager.AddActivatedLineSpecial(activator, entity.Special, entity.Args);
    }

    public virtual bool ShouldItemStay(Entity item)
    {
        return WorldType switch
        {
            WorldType.Cooperative => item.Flags.SpecialStayCooperative() || ShouldItemStayMultiplayer(item),
            WorldType.Deathmatch => item.Flags.SpecialStayDeathmatch() || ShouldItemStayMultiplayer(item),
            _ => item.Flags.SpecialStaySingle(),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldItemStayMultiplayer(Entity item) =>
        item.Definition.IsType(Inventory.KeyClassName) ||
        (item.Definition.IsType(Inventory.WeaponClassName) &&
         !item.Flags.Dropped() &&
         item.Definition.IsMapPlaceable);

    private void PlayerPickedUpItem(Player player, Entity item, int previousHealth, EntityDefinition definition)
    {
        if (player.IsVooDooDoll)
        {
            var findPlayer = EntityManager.GetRealPlayer(player.PlayerNumber);
            if (findPlayer == null)
                return;
            player = findPlayer;
        }

        if (!definition.IsType("CustomInventory"))
        {
            m_itemPickupIndexToPlayers[item.Index] = player;
            item.FrameState.SetState(item, item.Definition, Constants.FrameStates.Pickup, warn: false);
            m_itemPickupIndexToPlayers.Remove(item.Index);
        }

        if (item.Flags.CountItem())
        {
            LevelStats.ItemCount++;
            player.PlayerStats.ItemCount++;
            item.Flags.ClearCountItem();
        }

        string message = definition.Properties.Inventory.PickupMessage;
        if (ZScriptRuntime != null && definition.ScriptClass is { HasCustomPickupMessage: true })
        {
            message = ZScriptRuntime.GetScriptPickupMessage(player, definition, item, previousHealth) ?? message;
        }
        else
        {
            var healthProperty = definition.Properties.HealthProperty;
            if (healthProperty != null && previousHealth < healthProperty.Value.LowMessageHealth && healthProperty.Value.LowMessage.Length > 0)
                message = healthProperty.Value.LowMessage;
        }

        DisplayMessage(player, null, message);

        if (!string.IsNullOrEmpty(definition.Properties.Inventory.PickupSound))
        {
            SoundManager.CreateSoundOn(player, definition.Properties.Inventory.PickupSound,
                new SoundParams(player, channel: SoundChannel.Item));
        }

        if (item.Flags.CountSecret())
        {
            PlayerSecret(Player);
            item.Flags.ClearCountSecret();
        }
    }

    public virtual void HandleEntityHit(Entity entity, in Vec3D previousVelocity, TryMoveData? tryMove)
    {
        if (entity.IsDisposed)
            return;

        entity.Hit(previousVelocity);

        if (entity.BlockingSectorPlane != null &&
            entity.BlockingSectorPlane.Facing == SectorPlaneFace.Floor &&
            (previousVelocity.Z < -1.0 || entity.Flags.Missile()))
        {
            TriggerTerrainSplash(entity, entity.Sector, entity.BlockingSectorPlane.Z);
        }

        if (tryMove != null && (entity.Flags.Missile() || entity.Flags.CountKill() || entity.IsPlayer))
        {
            for (int i = 0; i < tryMove.ImpactSpecialLines.Length; i++)
            {
                var line = Lines[tryMove.ImpactSpecialLines[i]];
                ActivateSpecialLine(entity, line, ActivationContext.EntityImpactsWall, entity.Position.X, entity.Position.Y);
            }

            if (entity.PlayerObj != null && !entity.PlayerObj.IsVooDooDoll && Config.Game.BumpUse)
                PlayerBumpUse(entity);
        }

        if (entity.ShouldDieOnCollision())
        {
            var hitEntity = entity.BlockingEntity;
            bool smhHandled = tryMove?.SpecialMissileHitHandled == true ||
                tryMove?.RipperStoppedBySpecialMissileHit == true ||
                entity.SpecialMissileHitHandled;
            bool skipDefaultDamage = tryMove?.SkipDefaultMissileDamage == true ||
                tryMove?.RipperStoppedBySpecialMissileHit == true ||
                entity.SkipNextScriptMissileDamage;
            entity.SpecialMissileHitHandled = false;
            entity.SkipNextScriptMissileDamage = false;

            if (!smhHandled && hitEntity != null && entity.Flags.Missile() && entity.Definition.HasScriptSpecialMissileHit && ZScriptRuntime != null)
            {
                int smh = ZScriptRuntime.InvokeSpecialMissileHit(entity, hitEntity);
                if (entity.IsDisposed)
                    return;
                if (smh == 1)
                {
                    // Pass through victim without exploding
                    entity.Velocity = previousVelocity;
                    return;
                }
                if (smh == 0)
                {
                    // GZDoom MHIT_DESTROY: explode into XDeath/Crash/Death without dealing default impact damage
                    skipDefaultDamage = true;
                }
            }

            // Reflective / MirrorReflect / AimReflect deflects incoming missiles back at their shooter.
            if (hitEntity != null && entity.Flags.Missile() && hitEntity.IsReflective())
            {
                var oldOwner = entity.Owner();
                var newOwner = hitEntity.ResolveReflectorOwner();
                entity.SetOwner(newOwner);

                double spd = previousVelocity.Length();
                if (spd < 1e-4)
                    spd = Math.Max(1.0, entity.Properties.MissileMovementSpeed);

                if ((hitEntity.ZDoomFlags & ZDoomEntityFlags.AimReflect) != 0 && oldOwner != null && !oldOwner.IsDisposed)
                {
                    Vec3D dir = oldOwner.CenterPoint - entity.CenterPoint;
                    double len = dir.Length();
                    if (len > 1e-4)
                        entity.Velocity = dir * (spd / len);
                    else if (previousVelocity.LengthSquared() > 1e-8)
                        entity.Velocity = -previousVelocity;
                    else
                    {
                        double backAngle = entity.AngleRadians + Math.PI;
                        entity.Velocity = new Vec3D(Math.Cos(backAngle) * spd, Math.Sin(backAngle) * spd, 0);
                    }
                }
                else if (previousVelocity.LengthSquared() > 1e-8)
                {
                    entity.Velocity = -previousVelocity;
                }
                else
                {
                    double backAngle = entity.AngleRadians + Math.PI;
                    entity.Velocity = new Vec3D(Math.Cos(backAngle) * spd, Math.Sin(backAngle) * spd, 0);
                }

                entity.AngleRadians = Math.Atan2(entity.Velocity.Y, entity.Velocity.X);
                entity.BlockingEntity = null;
                entity.MarkReflectedBy(hitEntity, newOwner, Gametick);
                return;
            }

            if (hitEntity != null)
            {
                if ((entity.ZDoomFlags & ZDoomEntityFlags.HitTracer) != 0)
                    entity.SetTracer(hitEntity);
                if ((entity.ZDoomFlags & ZDoomEntityFlags.HitMaster) != 0)
                    entity.SetMaster(hitEntity);
                if ((entity.ZDoomFlags & ZDoomEntityFlags.HitTarget) != 0)
                    entity.SetTarget(hitEntity);
            }

            if (!skipDefaultDamage && (hitEntity != null || (tryMove != null && tryMove.ImpactSpecialLines.Length > 0)))
            {
                int damage = GetProjectileDamage(entity);
                if (hitEntity != null && !DamageEntity(hitEntity, entity, damage, DamageType.Normal) && damage > 0)
                    ClearFutileSameSpeciesTarget(entity, hitEntity);

                if (tryMove != null)
                {
                    for (int i = 0; i < tryMove.ImpactSpecialLines.Length; i++)
                    {
                        var line = Lines[tryMove.ImpactSpecialLines[i]];
                        if (line.ObjectHealth == ObjectHealth.Default)
                            continue;
                        DamageMapObject(entity, line, damage);
                    }
                }
            }

            bool skyClip = false;
            int hitWallLineId = -1;
            if (entity.BlockingBlockLineIndex != -1)
            {
                ref var line = ref Blockmap.BlockLines[entity.BlockingBlockLineIndex];
                hitWallLineId = line.LineId;
                if (line.BackSector != null)
                {
                    GetOrderedSectors(line, entity.Position, out var front, out var back);
                    if (IsSkyClipTwoSided(front, back, entity.Position))
                        skyClip = true;
                }
            }

            if (!skyClip && hitEntity == null && (uint)hitWallLineId < (uint)Lines.Count)
                Decals.SpawnFromProjectileWallHit(this, entity, Lines[hitWallLineId]);

            if (entity.BlockingSectorPlane != null && ArchiveCollection.TextureManager.IsSkyTexture(entity.BlockingSectorPlane.TextureHandle))
                skyClip = true;

            if (skyClip && (entity.ZDoomFlags & ZDoomEntityFlags.SkyExplode) == 0)
                EntityManager.Destroy(entity);
            else if (entity.Flags.Missile() && !entity.Flags.IsMonster() && hitEntity != null && hitEntity.Flags.Shootable())
            {
                // ZDoom missile collision states: XDeath on bleeding shootable actor, Crash on NoBlood shootable actor, fallback Death
                bool bloodless = hitEntity.Flags.NoBlood() || (entity.ZDoomFlags & ZDoomEntityFlags.BloodlessImpact) != 0;
                if (!bloodless && entity.Definition.XDeathState.HasValue)
                    entity.SetXDeathState(null, DamageType.Normal);
                else if (bloodless && entity.Definition.CrashState is int crashState)
                    entity.ExplodeMissileToState(crashState);
                else
                    entity.SetDeathState(null, DamageType.Normal);
            }
            else
                entity.SetDeathState(null, DamageType.Normal);
        }
        else if (entity.Flags.Touchy() || (entity.BlockingEntity != null && entity.BlockingEntity.Flags.Touchy()))
        {
            if (entity.BlockingEntity != null && ShouldDieFromTouch(entity, entity.BlockingEntity))
                entity.BlockingEntity.Kill(null);
        }

        if (entity.BlockingBlockLineIndex != -1 &&
            entity.WaterSubmersionLevel != SubmersionLevel.None && entity.WaterSubmersionLevel < SubmersionLevel.Full && 
            entity.IsPlayer && entity.HasMovementXY)
        {
            ref var line = ref Blockmap.BlockLines[entity.BlockingBlockLineIndex];
            if (line.BackSector != null)
                entity.Velocity.Z = 3.8;
        }
    }

    public virtual void HandleEntityClipPlane(Entity entity, SectorPlane plane)
    {
        if (entity.Flags.Touchy())
            entity.Kill(null);
    }

    public virtual void HandleEntityIntersections(Entity entity, in Vec3D previousVelocity, TryMoveData? tryMove)
    {
        if (tryMove == null || tryMove.IntersectEntities2D.Length == 0)
            return;

        for (int i = 0; i < tryMove.IntersectEntities2D.Length; i++)
        {
            var intersectEntity = tryMove.IntersectEntities2D.Data[i];
            if (!entity.OverlapsZ(intersectEntity) || entity == intersectEntity)
                continue;

            if (intersectEntity.Flags.Touchy() && ShouldDieFromTouch(entity, intersectEntity))
                intersectEntity.Kill(null);
        }
    }

    public void ExplodeScriptMissile(Entity entity, Line? hitLine, Entity? hitEntity, bool onSky)
    {
        if (entity.IsDisposed)
            return;

        if (onSky && (entity.ZDoomFlags & ZDoomEntityFlags.SkyExplode) == 0)
        {
            EntityManager.Destroy(entity);
            return;
        }

        bool skipDefaultDamage = entity.SkipNextScriptMissileDamage;
        entity.SpecialMissileHitHandled = false;
        entity.SkipNextScriptMissileDamage = false;

        if (hitEntity != null && !hitEntity.IsDisposed)
        {
            if ((entity.ZDoomFlags & ZDoomEntityFlags.HitTracer) != 0)
                entity.SetTracer(hitEntity);
            if ((entity.ZDoomFlags & ZDoomEntityFlags.HitMaster) != 0)
                entity.SetMaster(hitEntity);
            if ((entity.ZDoomFlags & ZDoomEntityFlags.HitTarget) != 0)
                entity.SetTarget(hitEntity);

            if (!entity.Flags.Ripper() && !skipDefaultDamage)
            {
                int damage = GetProjectileDamage(entity);
                if (damage > 0 && !DamageEntity(hitEntity, entity, damage, DamageType.Normal))
                    ClearFutileSameSpeciesTarget(entity, hitEntity);
            }
        }
        else
        {
            Line? resolvedLine = hitLine;
            if (resolvedLine == null && entity.BlockingBlockLineIndex != -1 &&
                (uint)entity.BlockingBlockLineIndex < (uint)Blockmap.BlockLines.Length)
            {
                int lineId = Blockmap.BlockLines[entity.BlockingBlockLineIndex].LineId;
                if ((uint)lineId < (uint)Lines.Count)
                    resolvedLine = Lines[lineId];
            }

            if (resolvedLine != null)
            {
                if (resolvedLine.HasSpecial)
                    ActivateSpecialLine(entity, resolvedLine, ActivationContext.EntityImpactsWall, entity.Position.X, entity.Position.Y);
                Decals.SpawnFromProjectileWallHit(this, entity, resolvedLine);
            }
        }

        if (entity.IsDisposed)
            return;

        if (!entity.Flags.IsMonster() && hitEntity != null && !hitEntity.IsDisposed && hitEntity.Flags.Shootable())
        {
            bool bloodless = hitEntity.Flags.NoBlood() || (entity.ZDoomFlags & ZDoomEntityFlags.BloodlessImpact) != 0;
            if (!bloodless && entity.Definition.XDeathState.HasValue)
                entity.SetXDeathState(null, DamageType.Normal);
            else if (bloodless && entity.Definition.CrashState is int crashState)
                entity.ExplodeMissileToState(crashState);
            else if (entity.Definition.DeathState.HasValue)
                entity.SetDeathState(null, DamageType.Normal);
            else
                EntityManager.Destroy(entity);
        }
        else if (entity.Definition.DeathState.HasValue)
        {
            entity.SetDeathState(null, DamageType.Normal);
        }
        else
        {
            EntityManager.Destroy(entity);
        }
    }

    [ThreadStatic]
    private static List<Entity>? s_ripCandidateScratch;

    public virtual void HandleFinalizeEntityIntersections(Entity entity, TryMoveData? tryMove)
    {
        if (tryMove == null || tryMove.IntersectEntities2D.Length == 0 || !entity.Flags.Ripper())
            return;

        bool isMissile = entity.Flags.Missile();
        bool hasScriptSpecialMissileHit = isMissile && entity.Definition.HasScriptSpecialMissileHit && ZScriptRuntime != null;

        // Snapshot and deduplicate intersected entities before invoking callbacks/RipDamage:
        // 1. Multi-substep TryMoveXY appends to TryMoveData.IntersectEntities2D on every substep;
        //    deduplicating prevents a ripper projectile from hitting the same actor 2-4x in a single tic.
        // 2. RipDamage / SpawnBlood / SpecialMissileHit can call TryMoveXY re-entrantly and mutate
        //    the shared PhysicsManager.TryMoveData buffer mid-iteration.
        var candidates = s_ripCandidateScratch ??= new List<Entity>(16);
        int startCount = candidates.Count;
        int dedupStamp = ++WorldStatic.CheckCounter;
        var intersectData = tryMove.IntersectEntities2D.Data;
        int intersectLen = tryMove.IntersectEntities2D.Length;
        for (int i = 0; i < intersectLen; i++)
        {
            var intersectEntity = intersectData[i];
            if (ReferenceEquals(entity, intersectEntity) || intersectEntity.IsDisposed)
                continue;
            if (intersectEntity.BlockmapCount == dedupStamp)
                continue;
            intersectEntity.BlockmapCount = dedupStamp;

            if (!hasScriptSpecialMissileHit && intersectEntity.IsDead())
                continue;

            bool overlapsZ = isMissile
                ? entity.OverlapsMissileClipZ(intersectEntity, WorldStatic.MissileClip)
                : entity.OverlapsZ(intersectEntity);
            if (!overlapsZ)
                continue;

            if (!entity.CanRipEntity(intersectEntity))
                continue;

            candidates.Add(intersectEntity);
        }

        int endCount = candidates.Count;
        if (endCount == startCount)
            return;

        try
        {
            for (int i = startCount; i < endCount; i++)
            {
                if (entity.IsDisposed)
                    return;

                var intersectEntity = candidates[i];
                if (intersectEntity.IsDisposed)
                    continue;

                if ((entity.Definition.HasScriptCanCollideWith || intersectEntity.Definition.HasScriptCanCollideWith) &&
                    ZScriptRuntime != null &&
                    !ZScriptRuntime.InvokeCanCollideWith(entity, intersectEntity))
                {
                    continue;
                }

                if (hasScriptSpecialMissileHit)
                {
                    int smh = ZScriptRuntime!.InvokeSpecialMissileHit(entity, intersectEntity);
                    if (entity.IsDisposed)
                        return;
                    if (smh == 1)
                        continue;
                    if (smh == 0)
                    {
                        entity.BlockingEntity = intersectEntity;
                        tryMove.BlockingEntity = intersectEntity;
                        tryMove.RipperStoppedBySpecialMissileHit = true;
                        tryMove.Success = false;
                        return;
                    }
                    if (GetProjectileDamage(entity) <= 0)
                        continue;
                }

                RipDamage(entity, intersectEntity);
            }
        }
        finally
        {
            candidates.RemoveRange(startCount, endCount - startCount);
        }
    }

    internal int GetProjectileDamage(Entity projectile)
    {
        if (projectile.ScriptDamageOverride >= 0)
            return projectile.ScriptDamageOverride * ((m_random.NextByte() & 7) + 1);
        if (projectile.Definition.ScriptDamageFunction != null && ZScriptRuntime != null)
            return ZScriptRuntime.EvaluateDamageFunction(projectile, projectile.Definition.ScriptDamageFunction);
        if (!string.IsNullOrEmpty(projectile.Definition.DamageExpression))
            return Math.Max(0, (int)Math.Round(FrameArgs.EvaluateExpression(projectile.Definition.DamageExpression, projectile)));
        return projectile.Properties.Damage.Get(m_random);
    }

    private void RipDamage(Entity source, Entity target)
    {
        int damage = GetProjectileDamage(source);
        if (DamageEntity(target, source, damage, DamageType.Normal, Thrust.None))
        {
            CreateBloodOrPulletPuff(target, source.Position, source.AngleRadians, 0, damage, true, shooter: source);
            string sound = "misc/ripslop";
            if (source.Properties.RipSound.Length > 0)
                sound = source.Properties.RipSound;
            SoundManager.CreateSoundOn(source, sound, new SoundParams(source));
        }
        else if (damage > 0)
        {
            ClearFutileSameSpeciesTarget(source, target);
        }
    }

    private void ClearFutileSameSpeciesTarget(Entity projectile, Entity hitEntity)
    {
        var owner = projectile.Owner();
        if (owner == null || owner.IsDisposed || owner.IsPlayer || hitEntity.IsPlayer || hitEntity.IsDead())
            return;

        if (!ReferenceEquals(owner.Target(), hitEntity) || IsTotalInfighting)
            return;

        if (hitEntity.Flags.DoHarmSpecies() || !hitEntity.GetSpeciesName().EqualsIgnoreCase(owner.GetSpeciesName()))
            return;

        if ((projectile.ZDoomFlags & (ZDoomEntityFlags.DontHarmSpecies | ZDoomEntityFlags.DontHarmClass)) != 0 ||
            owner.CannotHarmSameSpecies())
        {
            owner.SetTarget(null);
            owner.Threshold = 0;
            owner.SetNewTarget(true);
        }
    }

    private static bool ShouldDieFromTouch(Entity entity, Entity blockingEntity)
    {
        // The documentation on Touchy is horrible
        // Based on testing crushers will kill it and it will only be killed if something walks into it
        // But not the other way around...
        // LostSouls will not kill PainElementals
        const string painElemental = "PainElemental";
        const string lostSoul = "LostSoul";
        if (!blockingEntity.Flags.Touchy() || !entity.Flags.Solid() || !blockingEntity.CanDamage(entity, DamageType.Normal))
            return false;

        if (entity.Definition.IsType(painElemental) && blockingEntity.Definition.IsType(lostSoul))
            return false;

        if (entity.Definition.IsType(lostSoul) && blockingEntity.Definition.IsType(painElemental))
            return false;

        return true;
    }

    public virtual bool CheckLineOfSight(Entity from, Entity to)
    {
        if (m_lineOfSightReject.Length > 0 && IsLineOfSightRejected(from, to))
        {
            if (!PlayingDemo && from.Id > 0 && to.Id > 0)
            {
                from.LastSightBlockerLineIndex = -1;
                from.LastFailedSightTargetId = to.Id;
                from.LastSightRayMask = 0UL;
                from.LastFailedSightGametick = Gametick;
                from.LastSightResult = false;
                from.LastFailedSightFromPos = new Vec3D(double.NaN, double.NaN, double.NaN);
            }
            return false;
        }

        var start = new Vec2D(from.Position.X, from.Position.Y);
        var end = new Vec2D(to.Position.X, to.Position.Y);

        if (start.X == end.X && start.Y == end.Y && !WorldStatic.Sector3D)
            return true;

        if (from.Sector.TransferHeights != null && TransferHeightsLineOfSightBlocked(from, to, from.Sector.TransferHeights))
            return false;
        if (to.Sector.TransferHeights != null && TransferHeightsLineOfSightBlocked(to, from, to.Sector.TransferHeights))
            return false;

        var sightPos = new Vec3D(from.Position.X, from.Position.Y, from.Position.Z + (from.Height * 0.75));
        var endSightPos = to.Position;
        var normalSolid = from.IsNormalByContext(sightPos.Z, SolidContext.LineOfSight);

        if (start.X == end.X && start.Y == end.Y && WorldStatic.Sector3D)
            return CheckLineOfSightPlane3D(from, to, sightPos, endSightPos, ref normalSolid);

        var seg = new Seg2D(start, end);
        bool canCache = !PlayingDemo && from.Id > 0 && to.Id > 0;
        if (canCache)
        {
            // Fast-path 1: cached 1-sided / BlockSight wall or still-closed 2-sided blocker line.
            // Reads live flags and sector plane heights directly, so it works even while moving
            // and never returns stale results even if a plane Z is modified directly.
            int blockerIdx = from.LastSightBlockerLineIndex;
            if ((uint)blockerIdx < (uint)Blockmap.BlockLines.Length)
            {
                ref var blocker = ref Blockmap.BlockLines[blockerIdx];
                bool isStillSolid = blocker.OneSided || blocker.BlockFlags.Sight ||
                    (!WorldStatic.Sector3D &&
                     (blocker.BlockFlags.Everything ||
                      (blocker.BackSector != null &&
                       Math.Min(blocker.FrontSector.Ceiling.Z, blocker.BackSector.Ceiling.Z) <=
                       Math.Max(blocker.FrontSector.Floor.Z, blocker.BackSector.Floor.Z))));
                if (isStillSolid &&
                    seg.IntersectionInclusive(blocker.Segment.Start.X, blocker.Segment.Start.Y, blocker.Segment.End.X, blocker.Segment.End.Y, out _))
                {
                    return false;
                }
            }

            // Fast-path 2: exact-position LOS cache (both visible and occluded) within and across ticks,
            // validated by 8x8 spatial tile geometry versions so unrelated distant moving sectors never
            // invalidate local LOS, while any door/lift/floor/ceiling/line-flag change overlapping the ray
            // immediately invalidates the cache. For distant/off-screen actors already in SlowTick mode,
            // small target displacement (< 32 map units) within SlowTickMultiplier tics also reuses the
            // spatially validated LOS result instead of re-raycasting on every non-chase ZScript Tick().
            if (from.LastFailedSightTargetId == to.Id &&
                from.LastFailedSightFromHeight == from.Height &&
                from.LastFailedSightToHeight == to.Height &&
                IsSpatialSightCacheValid(from.LastSightRayMask, from.LastFailedSightGeometryVersion))
            {
                if (from.LastFailedSightFromPos == from.Position &&
                    from.LastFailedSightToPos == to.Position)
                    return from.LastSightResult;

                if (WorldStatic.SlowTickEnabled && !from.IsPlayer)
                {
                    bool farOrOffscreen = from.SlowTickMultiplier > 1 ||
                        from.LastRenderGametick < Gametick - 2;
                    if (!farOrOffscreen && WorldStatic.SlowTickDistance > 0 && Player is { } plr)
                    {
                        double dx = from.Position.X - plr.Position.X;
                        double dy = from.Position.Y - plr.Position.Y;
                        farOrOffscreen = dx * dx + dy * dy > (double)WorldStatic.SlowTickDistance * WorldStatic.SlowTickDistance;
                    }
                    int sightReuseTicks = from.SlowTickMultiplier > 1
                        ? from.SlowTickMultiplier
                        : ((farOrOffscreen || (from.IsDead() && from.FrameState.CurrentTick == -1))
                            ? Math.Max(4, (int)WorldStatic.SlowTickChaseMultiplier)
                            : 0);
                    if (sightReuseTicks > 0 &&
                        (uint)(Gametick - from.LastFailedSightGametick) < (uint)sightReuseTicks &&
                        Math.Abs(from.Position.X - from.LastFailedSightFromPos.X) +
                        Math.Abs(from.Position.Y - from.LastFailedSightFromPos.Y) +
                        Math.Abs(from.Position.Z - from.LastFailedSightFromPos.Z) < 32.0 &&
                        Math.Abs(to.Position.X - from.LastFailedSightToPos.X) +
                        Math.Abs(to.Position.Y - from.LastFailedSightToPos.Y) +
                        Math.Abs(to.Position.Z - from.LastFailedSightToPos.Z) < 64.0)
                    {
                        return from.LastSightResult;
                    }
                }
            }
        }

        bool hitOneSidedLine;
        int hitBlockLineIndex;
        var intersections = WorldStatic.Intersections;
        intersections.Clear();

        m_sightTraverse.Init(sightPos, endSightPos, seg.Length(), from, to, normalSolid);

        if (WorldStatic.Sector3D)
        {
            BlockmapTraverser.SightTraverse(seg, intersections, m_testSightBlockAction, out hitOneSidedLine, out hitBlockLineIndex);
            if (hitOneSidedLine || !m_sightTraverse.Result)
            {
                if (canCache)
                    RecordFailedLineOfSight(from, to, hitOneSidedLine ? hitBlockLineIndex : m_sightTraverse.ClosedBlockerLineIndex);
                return false;
            }

            if (!m_sightTraverse.OnLine && m_sightTraverse.CrossLined)
            {
                if (canCache)
                    RecordLineOfSight(from, to, visible: true, -1);
                return true;
            }

            if (!m_sightTraverse.CrossLined)
            {
                bool planeVis = CheckLineOfSightPlane3D(from, to, m_sightTraverse.SightPos, endSightPos, ref m_sightTraverse.NormalSolid);
                if (canCache)
                    RecordLineOfSight(from, to, planeVis, -1);
                return planeVis;
            }

            if (!m_sightTraverse.OnLine)
            {
                if (canCache)
                    RecordLineOfSight(from, to, visible: true, -1);
                return true;
            }

            // Entity on line can produce false positives and leak through blocking 3D sector planes.
            ref var segStart = ref seg.Start;
            segStart.X += 1;
            segStart.Y += 1;

            m_sightTraverse.SightPos.X = segStart.X;
            m_sightTraverse.SightPos.Y = segStart.Y;

            intersections.Clear();
            var saveSector = from.Sector;
            from.Sector = ToSubsector(segStart.X, segStart.Y).Sector;
            m_sightTraverse.Result = true;
            BlockmapTraverser.SightTraverse(seg, intersections, m_testSightBlockAction, out hitOneSidedLine, out hitBlockLineIndex);
            from.Sector = saveSector;

            bool vis3D = !hitOneSidedLine && m_sightTraverse.Result;
            if (canCache)
                RecordLineOfSight(from, to, vis3D, -1);
            return vis3D;
        }

        BlockmapTraverser.SightTraverse(seg, intersections, m_testSightBlockAction, out hitOneSidedLine, out hitBlockLineIndex);
        bool visible = !hitOneSidedLine && m_sightTraverse.Result;
        if (canCache)
            RecordLineOfSight(from, to, visible, visible ? -1 : (hitOneSidedLine ? hitBlockLineIndex : m_sightTraverse.ClosedBlockerLineIndex));
        return visible;
    }

    private void RecordFailedLineOfSight(Entity from, Entity to, int blockerLineIndex) =>
        RecordLineOfSight(from, to, visible: false, blockerLineIndex);

    private void RecordLineOfSight(Entity from, Entity to, bool visible, int blockerLineIndex)
    {
        if (visible)
            from.LastSightBlockerLineIndex = -1;
        else if (blockerLineIndex >= 0)
            from.LastSightBlockerLineIndex = blockerLineIndex;

        from.LastFailedSightTargetId = to.Id;
        from.LastFailedSightGeometryVersion = m_spatialGeomVersion;
        from.LastSightRayMask = ComputeSpatialRayTileMask(from.Position.X, from.Position.Y, to.Position.X, to.Position.Y);
        from.LastFailedSightGametick = Gametick;
        from.LastSightResult = visible;
        from.LastFailedSightFromPos = from.Position;
        from.LastFailedSightToPos = to.Position;
        from.LastFailedSightFromHeight = from.Height;
        from.LastFailedSightToHeight = to.Height;
    }

    private bool TestSightBlock(DynamicArray<BlockmapIntersect> intersections)
    {
        m_sightTraverse.Result = GetBlockmapTraversalPitch(intersections, m_sightTraverse.SightPos, m_sightTraverse.From, m_sightTraverse.SegLength, m_sightTraverse.NormalSolid,
            SolidContext.LineOfSight, m_sightTraverse.InitSet, ref m_sightTraverse.TopSlope, ref m_sightTraverse.BottomSlope, out _, out _, out var crossedLine, out var hitLine, out var closedBlockerLineIndex) != TraversalPitchStatus.Blocked;
        m_sightTraverse.InitSet = false;
        m_sightTraverse.CrossLined |= crossedLine;
        m_sightTraverse.OnLine |= hitLine;
        if (closedBlockerLineIndex >= 0)
            m_sightTraverse.ClosedBlockerLineIndex = closedBlockerLineIndex;
        return m_sightTraverse.Result;
    }

    private bool CheckLineOfSightPlane3D(Entity from, Entity to, Vec3D sightPos, Vec3D endSightPos, ref bool normalSolid)
    {
        var test = double.MaxValue;
        Vec3D ignoreRange = new(0, 0, double.MinValue);
        Vec3D ignoreSet = default;

        // Validate sight segments against the sector that the entities are in.
        // This fixes cases where nothing between start and end when entity is at same x/y but different 3D sector plane.
        // Early exit is set as since order doesn't matter, just if it's blocked.
        if (SegBlockedByHitScanSector3D(from.Sector, null, sightPos, endSightPos, ignoreRange, ref ignoreSet, from.Sector, ref normalSolid, ref test, out _, out _, earlyExit: true))
            return false;

        if (SegBlockedByHitScanSector3D(to.Sector, null, sightPos, endSightPos, ignoreRange, ref ignoreSet, to.Sector, ref normalSolid, ref test, out _, out _, earlyExit: true))
            return false;

        return true;
    }

    private static bool TransferHeightsLineOfSightBlocked(Entity from, Entity to, TransferHeights heights)
    {
        var sector = heights.ControlSector;
        return (from.Position.Z + from.Height <= sector.Floor.Z && to.Position.Z >= sector.Floor.Z) ||
               (from.Position.Z >= sector.Ceiling.Z && to.Position.Z + to.Height <= sector.Ceiling.Z);
    }

    private bool CheckLineOfSight(Entity from, in BlockLine line)
    {
        if (line.Segment.OnRight(from.Position))
            return false;

        var fromPos = from.Position.XY;
        var closestPoint = line.Segment.ClosestPoint(fromPos);
        if (fromPos.DistanceSquared(closestPoint) > (double)m_radiusExplosion.Radius * m_radiusExplosion.Radius)
            return false;

        Sector front;
        Sector? back = null;
        if (line.OneSided)
            front = line.FrontSector;
        else
            GetOrderedSectors(line, from.Position, out front, out back);

        double floorZ, ceilingZ;
        if (back == null)
        {
            floorZ = line.FrontSector.Floor.Z;
            ceilingZ = line.FrontSector.Ceiling.Z;
        }
        else
        {
            floorZ = front.Floor.Z;
            ceilingZ = front.Ceiling.Z;
        }

        m_checkRadiusEntity.Position.X = closestPoint.X;
        m_checkRadiusEntity.Position.Y = closestPoint.Y;
        m_checkRadiusEntity.Position.Z = floorZ;
        m_checkRadiusEntity.Height = ceilingZ - floorZ;

        var success = CheckLineOfSight(from, m_checkRadiusEntity);
        return success;
    }

    private bool IsLineOfSightRejected(Entity from, Entity to)
    {
        int pnum = from.Sector.Id * Sectors.Count + to.Sector.Id;
        int bytenum = pnum >> 3;

        if (m_lineOfSightReject.Length <= bytenum)
            return false;

        if ((m_lineOfSightReject[bytenum] & (1 << (pnum & 7))) != 0)
            return true;

        return false;
    }

    public virtual bool InFieldOfView(Entity from, Entity to, double fieldOfViewRadians)
    {
        Vec2D entityLookingVector = Vec2D.UnitCircle(from.AngleRadians);
        Vec2D entityToTarget = new(to.Position.X - from.Position.X, to.Position.Y - from.Position.Y);
        entityToTarget.Normalize();
        var angle = Math.Acos(entityToTarget.Dot(entityLookingVector));
        return angle < fieldOfViewRadians / 2;
    }

    private static bool InFieldOfViewOrInMeleeDistance(Entity from, Entity to)
    {
        if (from.AngleRadians != from.CachedLookAngle)
        {
            from.CachedLookAngle = from.AngleRadians;
            (from.CachedLookSin, from.CachedLookCos) = Math.SinCos(from.AngleRadians);
        }

        double dx = to.Position.X - from.Position.X;
        double dy = to.Position.Y - from.Position.Y;

        // Not in front 180 FOV
        if (dx * from.CachedLookCos + dy * from.CachedLookSin < 0 && from.Position.ApproximateDistance2D(to.Position) > Constants.EntityMeleeDistance)
            return false;

        return true;
    }

    public virtual void RadiusExplosion(Entity damageSource, Entity? attackSource, int radius, int maxDamage,
        bool hurtSource = true, int fullDamageDistance = 0, bool thrustless = false, bool circular = false, bool zdoomFalloff = false,
        string? customDamageType = null)
    {
        if (radius <= 0 || maxDamage <= 0)
            return;

        // Snapshot targets/lines before damaging anything so entities that wake/move/relink or trigger
        // nested explosions during damage cannot corrupt m_radiusExplosion or be damaged twice across blockmap cells.
        int targetStart = m_explosionTargets.Count;
        int lineStart = m_explosionLines.Count;
        var prevExplosion = m_radiusExplosion;
        try
        {
            m_radiusExplosion.DamageSource = damageSource;
            m_radiusExplosion.AttackSource = attackSource;
            m_radiusExplosion.Radius = radius;
            m_radiusExplosion.MaxDamage = maxDamage;
            m_radiusExplosion.Thrust = thrustless
                ? Thrust.None
                : (damageSource.Flags.OldRadiusDmg() ? Thrust.Horizontal : Thrust.HorizontalAndVertical);
            m_radiusExplosion.HurtSource = hurtSource;
            m_radiusExplosion.FullDamageDistance = Math.Clamp(fullDamageDistance, 0, Math.Max(0, radius - 1));
            m_radiusExplosion.Circular = circular;
            m_radiusExplosion.ZDoomFalloff = zdoomFalloff;
            m_radiusExplosion.DamageType = customDamageType;
            Vec2D pos2D = damageSource.Position.XY;
            Vec2D radius2D = new(radius, radius);
            Box2D explosionBox = new(pos2D - radius2D, pos2D + radius2D);

            if (m_explosionTraverseLines)
                BlockmapTraverser.ExplosionTraverseWithLines(explosionBox, m_radiusExplosionEntityAction, m_radiusExplosionLineAction);
            else
                BlockmapTraverser.ExplosionTraverse(explosionBox, m_radiusExplosionEntityAction);

            int targetEnd = m_explosionTargets.Count;
            int lineEnd = m_explosionLines.Count;

            for (int i = targetStart; i < targetEnd; i++)
            {
                var entity = m_explosionTargets[i];
                if (!entity.IsDisposed)
                    HandleRadiusExplosionEntity(entity);
            }

            for (int i = lineStart; i < lineEnd; i++)
                HandleRadiusExplosionLine(m_explosionLines[i]);
        }
        finally
        {
            m_explosionTargets.RemoveRange(targetStart, m_explosionTargets.Count - targetStart);
            m_explosionLines.RemoveRange(lineStart, m_explosionLines.Count - lineStart);
            m_radiusExplosion = prevExplosion;
        }
    }

    private void HandleRadiusExplosionEntity(Entity entity)
    {
        if (!m_radiusExplosion.HurtSource &&
            (ReferenceEquals(entity, m_radiusExplosion.AttackSource) || ReferenceEquals(entity, m_radiusExplosion.DamageSource)))
            return;

        if (!entity.CanApplyRadiusExplosionDamage(m_radiusExplosion.DamageSource))
            return;

        bool originalExplosion = WorldStatic.OriginalExplosion || m_radiusExplosion.DamageSource.Flags.OldRadiusDmg() || entity.Flags.OldRadiusDmg();
        bool checkZ = !originalExplosion;
        int applyDamage = CalcRadiusExplosionDamage(m_radiusExplosion.DamageSource, entity,
            m_radiusExplosion.Radius, m_radiusExplosion.MaxDamage,
            originalExplosion, checkZ, m_radiusExplosion.FullDamageDistance, m_radiusExplosion.Circular, m_radiusExplosion.ZDoomFalloff);
        if (applyDamage <= 0)
            return;

        if (!ShouldApplyExplosionDamage(entity, m_radiusExplosion.DamageSource, m_radiusExplosion.AttackSource))
            return;

        ApplyExplosionDamageAndThrust(m_radiusExplosion.DamageSource, m_radiusExplosion.AttackSource, entity, applyDamage, m_radiusExplosion.Thrust);
    }

    private void HandleRadiusExplosionLine(int blockLineIndex)
    {
        int lineId = Blockmap.BlockLines[blockLineIndex].LineId;
        var line = Lines[lineId];

        if (line.ObjectHealth == ObjectHealth.Default || line.ObjectHealth.Health <= 0)
            return;

        ref var blockLine = ref Blockmap.BlockLines[blockLineIndex];
        if (!CheckLineOfSight(m_radiusExplosion.DamageSource, blockLine))
            return;

        var applyDamage = CalcRadiusExplosionDamage(m_radiusExplosion.DamageSource, m_checkRadiusEntity, m_radiusExplosion.Radius,
            m_radiusExplosion.MaxDamage, approxDistance2D: true, checkZ: false, m_radiusExplosion.FullDamageDistance,
            m_radiusExplosion.Circular, m_radiusExplosion.ZDoomFalloff);
        if (applyDamage > 0)
            DamageMapObject(m_radiusExplosion.DamageSource, line, applyDamage);
    }

    private bool ShouldApplyExplosionDamage(Entity entity, Entity damageSource, Entity? attackSource)
    {
        bool noRadiusDmg = entity.Flags.NoRadiusDmg() ||
            (HasDehacked && entity.Flags.Boss() && !entity.Definition.ExplicitAllowRadiusDmg);
        bool forceRadiusDmg = damageSource.Flags.ForceRadiusDmg() ||
            (damageSource.ZDoomFlags & ZDoomEntityFlags.ForceRadiusDmg) != 0;
        if (noRadiusDmg && !forceRadiusDmg)
            return false;

        Entity? attacker = attackSource ?? damageSource.Owner();
        if (attacker != null &&
            !attacker.IsDisposed &&
            !ReferenceEquals(entity, attacker) &&
            !IsTotalInfighting &&
            (!attacker.IsPlayer || WorldType == WorldType.Cooperative))
        {
            var combinedFlags = damageSource.ZDoomFlags | attacker.ZDoomFlags;
            if ((combinedFlags & ZDoomEntityFlags.DontHarmSpecies) != 0 &&
                !entity.Flags.DoHarmSpecies() &&
                entity.GetSpeciesName().EqualsIgnoreCase(attacker.GetSpeciesName()))
            {
                return false;
            }

            if ((combinedFlags & ZDoomEntityFlags.DontHarmClass) != 0 &&
                entity.Definition.Name.EqualsIgnoreCase(attacker.Definition.Name))
            {
                return false;
            }
        }

        if (!entity.CanApplyRadiusExplosionDamage(damageSource) || !CheckLineOfSight(entity, damageSource))
            return false;

        return true;
    }

    public virtual TryMoveData TryMoveXY(Entity entity, Vec2D position)
        => PhysicsManager.TryMoveXY(entity, position.X, position.Y);

    public virtual bool IsPositionValid(Entity entity, Vec2D position) =>
        PhysicsManager.IsPositionValid(entity, position.X, position.Y);

    public virtual SectorMoveStatus MoveSectorZ(double speed, double destZ, SectorMoveSpecial moveSpecial)
    {
        moveSpecial.Sector.MoveEventGameTick = Gametick;
        if (moveSpecial.IsInitialMove)
            SectorMoveStart?.Invoke(this, moveSpecial.SectorPlane);

        var status = PhysicsManager.MoveSectorZ(speed, destZ, moveSpecial, moveSpecial.Sector);
        SectorMoveVersion++;
        NotifySpatialGeometryChanged(moveSpecial.Sector.SpatialTileMask);
        SectorMove?.Invoke(this, moveSpecial.SectorPlane);
        return status;
    }

    public void InvokeSectorMoveStart(SectorPlane sectorPlane)
    {
        SectorMoveStart?.Invoke(this, sectorPlane);
    }
    
    public void InvokeSectorMove(SectorPlane sectorPlane)
    {
        sectorPlane.Sector.MoveEventGameTick = Gametick;
        SectorMoveVersion++;
        NotifySpatialGeometryChanged(sectorPlane.Sector.SpatialTileMask);
        SectorMove?.Invoke(this, sectorPlane);
    }

    public virtual void HandleEntityDeath(Entity deathEntity, Entity? deathSource, DamageType damageType, bool gibbed)
    {
        CheckDropItem(deathEntity);

        Entity? killer = null;
        if (deathSource != null && !deathSource.IsDisposed)
        {
            Entity? originator = EntityActionFunctions.ResolveOriginator(deathSource.Owner());
            if (originator != null)
                killer = originator;
            else if (!deathSource.Definition.Flags.Missile() && !deathSource.Flags.Missile() &&
                     (deathSource.IsPlayer || deathSource.Flags.IsMonster()))
                killer = deathSource;
        }

        if (deathEntity.Flags.CountKill())
        {
            var player = (killer ?? deathSource)?.PlayerObj;

            if (!deathEntity.Flags.Friendly())
            {
                LevelStats.KillCount++;
                if (player != null)
                    player.PlayerStats.MonsterKillCount++;
            }
            else
            {
                if (player != null)
                    player.PlayerStats.FriendlyKillCount++;
            }
        }

        if (deathEntity.PlayerObj != null)
        {
            HandleObituary(deathEntity.PlayerObj, deathSource, damageType);
            ApplyVooDooKill(deathEntity.PlayerObj, deathSource, gibbed);
            StartScript(HelionACS.ScriptType.Death, [], deathEntity, null, false);
        }
        else if (!deathEntity.Definition.Flags.Missile() && (deathEntity.Flags.Corpse() || deathEntity.DontCorpse))
        {
            if (killer != null && killer != deathEntity && !killer.IsDisposed)
                deathEntity.SetTarget(killer);

            if (!deathEntity.Flags.NoKillScripts() &&
                (deathEntity.Flags.UseKillScripts() || ArchiveCollection.Definitions.MapInfoDefinition.GameDefinition.ForceKillScripts))
            {
                StartScriptForced(HelionACS.ScriptType.Kill, [], deathEntity, null, false);
            }
        }

        ActivateEntitySpecial(deathSource ?? deathEntity, deathEntity);
    }

    private void CheckDropItem(Entity deathEntity)
    {
        // RandomSpawner uses DropItem as its spawn table, never as a death drop.
        if (deathEntity.Definition.IsType("RandomSpawner"))
            return;

        var dropItems = deathEntity.Definition.Properties.DropItems;
        if (dropItems != null && dropItems.Count > 0)
        {
            for (int d = 0; d < dropItems.Count; d++)
                SpawnDeathDropItem(deathEntity, dropItems[d]);
            return;
        }

        ref var dropItemDef = ref deathEntity.Definition.Properties.DropItem;
        if (dropItemDef != null)
            SpawnDeathDropItem(deathEntity, dropItemDef.Value);
    }

    private void SpawnDeathDropItem(Entity deathEntity, in DropItemProperty drop)
    {
        if (drop.Probability != DropItemProperty.DefaultProbability && m_random.NextByte() >= drop.Probability)
            return;

        int count = Math.Max(1, drop.Amount);
        for (int i = 0; i < count; i++)
        {
            bool initSpawn = true;
            Vec3D pos = deathEntity.Position;
            pos.Z = deathEntity.Sector.Floor.Z;
            double addVelocity = 0;
            if (!WorldStatic.NoTossDrops)
            {
                initSpawn = false;
                pos.Z = deathEntity.Position.Z + deathEntity.Definition.Properties.Height / 2;
                addVelocity = 4;
            }

            Entity? dropItem = EntityManager.Create(drop.ClassName, pos, initSpawn: initSpawn,
                beforeInit: e => e.Flags.SetDropped());
            if (dropItem == null)
                continue;

            dropItem.Flags.SetDropped();
            dropItem.Velocity.Z += addVelocity;
        }
    }

    private void HandleObituary(Player player, Entity? deathSource, DamageType damageType)
    {
        if (ArchiveCollection.IWadType == IWadBaseType.ChexQuest)
            return;

        string? obituary = null;
        Entity? killer = null;
        if (deathSource != null)
        {
            killer = deathSource.Owner() ?? deathSource;
            if (player == killer)
            {
                obituary = "$OB_SUICIDE";
            }
            else
            {
                // Monster obituaries can come from the projectile, while the player obituaries always come from the owner player
                var obituarySource = killer;
                if (killer.IsPlayer)
                    obituarySource = deathSource;

                if (obituarySource == deathSource && obituarySource.Definition.Properties.HitObituary.Length > 0)
                    obituary = obituarySource.Definition.Properties.HitObituary;
                else
                    obituary = obituarySource.Definition.Properties.Obituary;
            }
        }

        if (damageType == DamageType.Drowning)
            obituary = "$OB_WATER";

        if (!string.IsNullOrEmpty(obituary))
            DisplayMessage(player, killer?.PlayerObj, obituary);
    }

    public virtual void DisplayMessage(string message, bool isCentered = false) => DisplayMessage(new(message, null, null, isCentered));

    public virtual void DisplayMessage(Player? player, Player? other, string message, bool isCentered = false) => DisplayMessage(new(message, player, other, isCentered));

    public virtual void DisplayMessage(DisplayMessageArgs args)
    {
        args.Message = ArchiveCollection.Definitions.Language.GetMessage(args.Player, args.Other, args.Message);
        if (args.Message.Length == 0)
            return;
  
        if (args.ForAllPlayers)
        {
            for (int i = 0; i < EntityManager.Players.Count; i++)
            {
                var player = EntityManager.Players[i];
                if (player.IsVooDooDoll)
                    continue;

                PlayerMessage?.Invoke(this, new PlayerMessageEvent(player, args));
            }
        }
        else
        {
            if (args.Player == GetCameraPlayer())
                PlayerMessage?.Invoke(this, new PlayerMessageEvent(args.Player, args));
        }        
    }

    private void HandleRespawn(Entity entity)
    {
        entity.Respawn = false;
        if (entity.Definition.Flags.Solid() && IsPositionBlockedByEntity(entity, entity.SpawnPoint))
            return;

        var newEntity = EntityManager.Create(entity.Definition, entity.SpawnPoint, 0, entity.AngleRadians, entity.ThingId, entity.Args, true);
        CreateTeleportFog(entity.Position);
        CreateTeleportFog(entity.SpawnPoint);

        newEntity.Flags.SetFriendly(entity.Flags.Friendly());
        newEntity.AngleRadians = entity.AngleRadians;
        newEntity.ReactionTime = 18;

        entity.Dispose();
    }

    public bool IsPositionBlockedByEntity(Entity entity, in Vec3D position)
    {
        if (!entity.Definition.Flags.Solid())
            return true;

        double oldHeight = entity.Height;
        entity.Flags.SetSolid();
        entity.Height = entity.Definition.Properties.Height;

        // This is original functionality, the original game only checked against other things
        // It didn't check if it would clip into map geometry
        bool blocked = !BlockmapTraverser.SolidBlockTraverse(entity, entity.Position, !WorldStatic.InfinitelyTallThings);

        entity.Flags.ClearSolid();
        entity.Height = oldHeight;
        return blocked;
    }

    public bool IsPositionBlocked(Entity entity, Vec3D position) =>
        IsPositionBlocked(entity, position, checkActors: true, checkLines: true, checkDropoff: false, out _);

    public bool IsPositionBlocked(Entity entity, Vec3D position, bool checkActors, bool checkLines, bool checkDropoff, out Entity? blockingEntity)
    {
        blockingEntity = null;
        if (checkActors && !BlockmapTraverser.SolidBlockTraverse(entity, position, !WorldStatic.InfinitelyTallThings, out blockingEntity))
            return true;

        if (checkLines)
        {
            double savedZ = entity.Position.Z;
            var savedBlkEnt = entity.BlockingEntity;
            int savedBlkLine = entity.BlockingBlockLineIndex;
            bool savedThru = entity.Flags.ThruActors();
            try
            {
                entity.Position.Z = position.Z;
                if (!checkActors)
                    entity.Flags.SetThruActors(true);

                var subsector = ToSubsector(position.X, position.Y);
                if (position.Z < subsector.Sector.Floor.Z || position.Z + entity.Height > subsector.Sector.Ceiling.Z)
                    return true;

                if (!PhysicsManager.IsPositionValid(entity, position.X, position.Y))
                {
                    blockingEntity = checkActors ? entity.BlockingEntity : null;
                    return true;
                }

                if (checkDropoff && !entity.CheckDropOff(PhysicsManager.TryMoveData))
                    return true;
            }
            finally
            {
                entity.Position.Z = savedZ;
                entity.BlockingEntity = savedBlkEnt;
                entity.BlockingBlockLineIndex = savedBlkLine;
                entity.Flags.SetThruActors(savedThru);
            }
        }

        return false;
    }

    public void ResetGametick() => Gametick = 0;

    public void FindKeys()
    {
        HighlightAreas.Clear();
        m_findObjects.Clear();
        MarkSpecials.FindKeys(this, m_findObjects);
        if (m_findObjects.Count == 0)
        {
            DisplayMessage("No keys found");
            return;
        }

        for (int i = 0; i < m_findObjects.Count; i++)
            HighlightAreas.Add(new HighlightArea(((Entity)m_findObjects[i]).Position, HighlightSize));
    }

    public void FindKeyLines(FindKeyLineOptions options)
    {
        m_findObjects.Clear();
        HighlightAreas.Clear();
        MarkSpecials.FindKeyLines(this, m_findObjects, options);
        if (m_findObjects.Count == 0)
        {
            DisplayMessage("No keys found");
            return;
        }

        for (int i = 0; i < m_findObjects.Count; i++)
            HighlightLine((Line)m_findObjects[i]);
    }

    public void FindExits()
    {
        m_findObjects.Clear();
        HighlightAreas.Clear();
        MarkSpecials.FindExits(this, m_findObjects);
        if (m_findObjects.Count == 0)
        {
            DisplayMessage("No exits found");
            return;
        }

        foreach (var obj in m_findObjects)
        {
            if (obj is Line line)
                HighlightLine(line);
            else if (obj is Sector sector)
                HighlightSector(sector);
        }
    }

    public bool SetSkillLevel(SkillLevel skill)
    {
        var skillDef = ArchiveCollection.Definitions.MapInfoDefinition.MapInfo.GetSkill(skill);
        if (skillDef == null)
            return false;

        SkillLevel = skill;
        SkillDefinition = skillDef;
        return true;
    }

    public void SetGravity(double gravity)
    {
        Gravity = gravity;
    }

    private void HighlightSector(Sector sector)
    {
        var islands = Geometry.IslandGeometry.SectorIslands[sector.Id];
        if (islands.Count == 0)
            return;
        var island = islands[0];
        var center = island.Box.TopLeft + (island.Box.Width / 2, -island.Box.Height / 2);
        var pos = center.To3D(Math.Max(sector.Floor.Z, sector.Floor.Z));
        HighlightAreas.Add(new HighlightArea(pos, HighlightSize));
    }

    private void HighlightLine(Line? line)
    {
        if (line == null)
        {
            DisplayMessage("No more results");
            return;
        }

        var pos = line.Segment.FromTime(0.5).To3D(Math.Max(line.Front.Sector.Floor.Z, line.Back?.Sector.Floor.Z ?? double.MinValue));
        HighlightAreas.Add(new HighlightArea(pos, HighlightSize));
    }

    private void ApplyExplosionDamageAndThrust(Entity source, Entity? attackSource, Entity entity, int applyDamage, Thrust thrust)
    {
        if (applyDamage <= 0)
            return;

        bool selfSource = ReferenceEquals(attackSource, source);
        Entity? originalOwner = source.Owner();
        if (!selfSource)
            source.SetOwner(attackSource);
        DamageEntityOptions dmgOpts = selfSource
            ? DamageEntityOptions.Default
            : DamageEntityOptions.IgnoreNullDamageSource;
        DamageEntity(entity, source, applyDamage, DamageType.AlwaysApply, thrust, options: dmgOpts, customDamageType: m_radiusExplosion.DamageType);
        if (!selfSource)
            source.SetOwner(originalOwner);
    }

    private static int CalcRadiusExplosionDamage(Entity source, Entity entity, double radius, int maxDamage, bool approxDistance2D,
        bool checkZ, int fullDamageDistance, bool circular, bool zdoomFalloff)
    {
        if (radius <= 0 || maxDamage <= 0)
            return 0;

        // Horizontal distance from explosion point to target cylinder/box (never 3D distance to target feet when Z overlaps!)
        double dist2D = !circular && approxDistance2D
            ? Math.Max(0.0, entity.Position.ApproximateExplosionDistance2D(source.Position) - entity.Radius)
            : Math.Max(0.0, entity.Position.XY.Distance(source.Position.XY) - entity.Radius);

        // Vertical gap from explosion Z to target's [Z, Z + Height] span (0 when Z overlaps target body)
        double dz = 0.0;
        if (checkZ)
        {
            if (source.Position.Z < entity.Position.Z)
                dz = entity.Position.Z - source.Position.Z;
            else if (source.Position.Z > entity.Position.Z + entity.Height)
                dz = source.Position.Z - (entity.Position.Z + entity.Height);
        }

        double distance = !circular && approxDistance2D
            ? Math.Max(dist2D, dz)
            : Math.Sqrt(dist2D * dist2D + dz * dz);

        if (!zdoomFalloff)
        {
            int vanillaDamage = Math.Clamp((int)(radius - distance), 0, maxDamage);
            return vanillaDamage <= 0 ? 0 : vanillaDamage;
        }

        if (distance >= radius)
            return 0;

        double effectiveDistance = Math.Max(0.0, distance - fullDamageDistance);
        double falloffRange = Math.Max(1.0, radius - fullDamageDistance);
        int applyDamage = Math.Clamp((int)(maxDamage * (1.0 - effectiveDistance / falloffRange)), 0, maxDamage);
        return applyDamage <= 0 ? 0 : applyDamage;
    }

    protected bool ChangeToMusic(int number)
    {
        if (!MapWarp.GetMap(number, ArchiveCollection, out MapInfoDef? mapInfoDef) || mapInfoDef == null)
            return false;

        return PlayLevelMusic(mapInfoDef.Music);
    }

    protected void ResetLevel(bool loadLastWorldModel)
    {
        LevelChangeType type = loadLastWorldModel ? LevelChangeType.ResetOrLoadLast : LevelChangeType.Reset;
        LevelExit?.Invoke(this, new LevelChangeEvent(type, LevelChangeFlags.None));
    }

    protected virtual void PerformDispose()
    {
        if (IsDisposed)
            return;

        foreach (var sector in Sectors)
        {
            sector.SpatialWorld = null;
            sector.UnlinkFromWorld(this);
        }

        IsDisposed = true;
        UnRegisterConfigChanges();
        SpecialManager.Dispose();
        PhysicsManager.ClearReferences();
        SoundManager.ClearSounds();
        if (!m_reuse)
            SoundManager.Dispose();
        AcsExecutor?.DetachWorld(this);
    }

    internal void CreateBloodOrPulletPuff(Entity? entity, Vec3D intersect, double angle, double attackDistance, int damage, bool ripper = false,
        EntityDefinition? customPuff = null, bool noRandomPuffZ = false, Entity? shooter = null)
    {
        if (entity != null && entity.IsDisposed)
            return;

        bool customBloodless = customPuff != null && (customPuff.ZDoomFlags & ZDoomEntityFlags.BloodlessImpact) != 0;
        bool bulletPuff = entity == null || entity.Flags.NoBlood() || entity.Flags.Dormant() || customBloodless;
        EntityDefinition? def = null;
        Vec3D puffIntersect = intersect;
        if (bulletPuff)
        {
            def = customPuff ?? EntityManager.DefinitionComposer.BulletPuffDefinition;
            if (!noRandomPuffZ)
                puffIntersect.Z += Random.NextDiff() * Constants.PuffRandZ;
        }
        else if (entity != null)
        {
            def = entity!.GetBloodDefinition();
        }

        if (def == null)
            return;

        int bloodOffset = !bulletPuff && !ripper
            ? (damage <= 12 && damage >= 9 ? 1 : (damage < 9 ? 2 : 0))
            : 0;
        var create = EntityManager.Create(
            def,
            bulletPuff ? puffIntersect : intersect,
            0,
            angle,
            0,
            default,
            beforeInit: spawned =>
            {
                if (bulletPuff)
                {
                    ApplyPuffPointers(spawned, entity, shooter);
                }
                else if (entity != null)
                {
                    spawned.SetOwner(entity);
                    spawned.SetTarget(entity);
                }
            },
            skipNoDelay: bloodOffset > 0);
        if (create.IsDisposed)
            return;
        if (bulletPuff)
        {
            ApplyPuffPointers(create, entity, shooter);
            FinalizeSpawnedPuff(create, entity, attackDistance);
        }
        else
        {
            SetBloodValues(entity, create, damage, ripper);

            // ZDoom +ALWAYSPUFF / +PUFFONACTORS also spawns the puff actor on bleeding actor hits.
            if (customPuff != null &&
                (customPuff.ZDoomFlags & (ZDoomEntityFlags.AlwaysPuff | ZDoomEntityFlags.PuffOnActors)) != 0)
            {
                Vec3D extraPuffPos = intersect;
                if (!noRandomPuffZ)
                    extraPuffPos.Z += Random.NextDiff() * Constants.PuffRandZ;
                var extraPuff = EntityManager.Create(
                    customPuff,
                    extraPuffPos,
                    0,
                    angle,
                    0,
                    default,
                    beforeInit: spawned => ApplyPuffPointers(spawned, entity, shooter));
                if (!extraPuff.IsDisposed)
                {
                    ApplyPuffPointers(extraPuff, entity, shooter);
                    FinalizeSpawnedPuff(extraPuff, entity, attackDistance);
                }
            }
        }
    }

    private static void ApplyPuffPointers(Entity puff, Entity? hitEntity, Entity? shooter)
    {
        if (shooter != null)
        {
            var originator = EntityActionFunctions.ResolveOriginator(shooter);
            puff.SetOwner(originator);
            if ((puff.ZDoomFlags & ZDoomEntityFlags.PuffGetsOwner) != 0)
                puff.SetTarget(originator);
        }
        if (hitEntity != null && !hitEntity.IsDisposed)
        {
            if ((puff.ZDoomFlags & ZDoomEntityFlags.HitTarget) != 0)
                puff.SetTarget(hitEntity);
            if ((puff.ZDoomFlags & ZDoomEntityFlags.HitMaster) != 0)
                puff.SetMaster(hitEntity);
            if ((puff.ZDoomFlags & ZDoomEntityFlags.HitTracer) != 0)
                puff.SetTracer(hitEntity);
        }
    }

    private static void FinalizeSpawnedPuff(Entity puff, Entity? hitEntity, double attackDistance)
    {
        puff.Velocity.Z = puff.Definition.Properties.VSpeed;
        if (puff.Flags.RandomizeProjectile())
            puff.SetRandomizeTicks();

        // GZDoom P_SpawnPuff state selection (src/playsim/p_mobj.cpp):
        // - Wall/floor/miss (!(flags & PF_HITTHING)) -> Crash (if defined)
        // - Bleeding shootable actor hit (PF_HITTHINGBLEED: !(actor.flags & MF_NOBLOOD)) -> XDeath (if defined)
        //   Optional compatibility fix (PuffXDeathOnNoBlood): allow +PUFFONACTORS puffs to also enter XDeath
        //   when hitting +NOBLOOD shootable actors.
        // - Melee hit (PF_MELEERANGE) -> Melee (if defined)
        bool hitThing = hitEntity != null && !hitEntity.IsDisposed && hitEntity.Flags.Shootable();
        if (!hitThing)
        {
            if (puff.Definition.CrashState.HasValue)
            {
                puff.FrameState.SetFrameIndex(puff, puff.Definition.CrashState.Value);
                return;
            }
        }
        else
        {
            bool hitThingBleed = !hitEntity!.Flags.NoBlood();
            bool allowNoBloodXDeath = WorldStatic.PuffXDeathOnNoBlood &&
                (puff.ZDoomFlags & ZDoomEntityFlags.PuffOnActors) != 0;
            if ((hitThingBleed || allowNoBloodXDeath) && puff.Definition.XDeathState.HasValue)
            {
                puff.FrameState.SetFrameIndex(puff, puff.Definition.XDeathState.Value);
                return;
            }
        }

        // Doom skips the initial sparking state of the bullet puff for punches (Melee state)
        if (attackDistance == Constants.EntityMeleeDistance)
            puff.SetMeleeState();
    }

    private static Vec3D GetRailEntityHitPos(Entity entity, in Vec3D start, in Vec3D intersect, double cosAngle, double sinAngle, double tanPitch)
    {
        // Doom/ZDoom P_RailAttack intercepts actors along the cross-section passing through the actor's center
        // (PIT_AddThingIntercepts) rather than stopping at the front bounding-box face. Project the actor center
        // onto the ray and clamp inside the actor's 3D box so puffs and spawned sub-actors originate within the target.
        double entryDistXY = (intersect.X - start.X) * cosAngle + (intersect.Y - start.Y) * sinAngle;
        double centerDistXY = (entity.Position.X - start.X) * cosAngle + (entity.Position.Y - start.Y) * sinAngle;
        if (centerDistXY <= entryDistXY)
            return intersect;

        double px = start.X + cosAngle * centerDistXY;
        double py = start.Y + sinAngle * centerDistXY;
        double pz = start.Z + tanPitch * centerDistXY;
        double minX = entity.Position.X - entity.Radius;
        double maxX = entity.Position.X + entity.Radius;
        double minY = entity.Position.Y - entity.Radius;
        double maxY = entity.Position.Y + entity.Radius;
        double minZ = entity.Position.Z;
        double maxZ = entity.Position.Z + entity.Height;
        return new Vec3D(
            Math.Clamp(px, minX, maxX),
            Math.Clamp(py, minY, maxY),
            Math.Clamp(pz, minZ, maxZ));
    }

    private void SetBloodValues(Entity? entity, Entity blood, int damage, bool ripper)
    {
        blood.SetOwner(entity);
        if (entity != null)
            blood.SetTarget(entity);
        if (ripper)
        {
            if (entity != null)
            {
                blood.Velocity.X = entity.Velocity.X / 2;
                blood.Velocity.Y = entity.Velocity.Y / 2;
            }

            blood.Velocity.X += m_random.NextDiff() / 16.0;
            blood.Velocity.Y += m_random.NextDiff() / 16.0;
            blood.Velocity.Z += m_random.NextDiff() / 16.0;
            return;
        }

        blood.Velocity.Z = 2;

        int offset = 0;
        if (damage <= 12 && damage >= 9)
            offset = 1;
        else if (damage < 9)
            offset = 2;

        blood.SetRandomizeTicks();

        if (HasDehacked)
        {
            if (offset > 0)
                blood.FrameState.SetFrameIndex(blood, ArchiveCollection.EntityFrameTable.GetBloodFrameIndex() + offset);
            return;
        }

        if (blood.Definition.SpawnState != null)
            blood.FrameState.SetFrameIndex(blood, blood.Definition.SpawnState.Value + offset);
    }

    private static void MoveIntersectCloser(in Vec3D start, ref Vec3D intersect, double angle, double distXY)
    {
        distXY -= 2.0;
        intersect.X = start.X + (Math.Cos(angle) * distXY);
        intersect.Y = start.Y + (Math.Sin(angle) * distXY);
    }

    /// <summary>
    /// Fires when an entity activates a line special with use or by crossing a line.
    /// </summary>
    /// <param name="shooter">The entity firing.</param>
    /// <param name="start">The position the enity is firing from.</param>
    /// <param name="angle">The angle the entity is firing.</param>
    /// <param name="distance">The distance to use for firing.</param>
    /// <param name="pitch">The pitch to use for the hit entity.</param>
    /// <param name="setAngle">The angle to use for the hit entity.</param>
    /// <param name="entity">The hit entity.</param>
    /// <param name="tracers">The number of tracers to use excluding the angle of the player. Vanilla doom used 2.</param>
    /// <returns>True if a valid entity is found and the pitch is set.</returns>
    /// <param name="tracerSpread">Doom would check at -5 degress and +5 degrees for a hit as well.
    /// Doom used the pitch for hitscan weapons, but would use the angle as well for projectiles.</param>
    private bool GetAutoAimAngle(Entity shooter, in Vec3D start, double angle, double distance,
        out double pitch, out double setAngle, out Entity? entity,
        int tracers = 0, double tracerSpread = Constants.DefaultSpreadAngle)
    {
        entity = null;
        pitch = 0;
        setAngle = angle;

        double spread;
        int iterateTracers;
        if (tracers <= 1)
        {
            spread = 0;
            tracers = 1;
            iterateTracers = 1;
        }
        else
        {
            spread = tracerSpread / (tracers / 2);
            iterateTracers = tracers + 1;
        }

        var shootNormal = shooter.IsNormalByContext(start.Z, SolidContext.HitScan);

        for (int i = 0; i < iterateTracers; i++)
        {
            var end = (start + Vec3D.UnitSphere(setAngle, 0) * distance);
            Seg2D seg = new(start.XY, end.XY);
            var intersections = WorldStatic.Intersections;
            intersections.Clear();
            BlockmapTraverser.ShootTraverse(seg, intersections);

            double max = MaxPitch;
            double min = MinPitch;
            var status = GetBlockmapTraversalPitch(intersections, start, shooter, distance, shootNormal, SolidContext.HitScan, true, ref max, ref min, out pitch, out entity, out _, out _, out _);
            if (status == TraversalPitchStatus.PitchSet)
                return true;

            setAngle += spread;
            if (i == tracers / 2)
                setAngle = angle - tracerSpread;
        }

        return false;
    }

    private void AddSlopeSpan(double topSlope, double bottomSlope)
    {
        for (int i = 0; i < m_visibleSpans.Length; i++)
        {
            ref var span = ref m_visibleSpans.Data[i];

            // No overlap
            if (topSlope <= span.Bottom || bottomSlope >= span.Top)
                continue;

            // Fully blocked
            if (bottomSlope <= span.Bottom && topSlope >= span.Top)
            {
                m_visibleSpans.RemoveAt(i);
                i--;
                continue;
            }

            // Split span into two
            if (bottomSlope > span.Bottom && topSlope < span.Top)
            {
                if (m_visibleSpans.Length < m_visibleSpans.Capacity)
                {
                    ref var addSpan = ref m_visibleSpans.Data[m_visibleSpans.Length++];
                    addSpan.Bottom = topSlope;
                    addSpan.Top = span.Top;
                }

                span.Top = bottomSlope;
                continue;
            }

            // Cut top
            if (bottomSlope <= span.Top && bottomSlope > span.Bottom)
                span.Top = bottomSlope;

            // Cut bottom
            if (topSlope >= span.Bottom && topSlope < span.Top)
                span.Bottom = topSlope;
        }
    }

    private TraversalPitchStatus GetBlockmapTraversalPitch(DynamicArray<BlockmapIntersect> intersections, in Vec3D start, Entity startEntity, double segLength,
        bool normalSolid, SolidContext context, bool init,
        ref double topSlope, ref double bottomSlope, out double pitch, out Entity? entity, out bool crossedLine, out bool onLine, out int closedBlockerLineIndex)
    {
        pitch = 0.0;
        entity = null;
        crossedLine = false;
        onLine = false;
        closedBlockerLineIndex = -1;

        var data = intersections.Data;
        int length = intersections.Length;

        if (init)
        {
            WorldStatic.CheckCounter++;

            m_visibleSpans.Length = 1;
            m_lastSector3D = startEntity.Sector;
            ref var startSpan = ref m_visibleSpans.Data[0];
            startSpan.Top = topSlope;
            startSpan.Bottom = bottomSlope;
        }

        for (int i = 0; i < length; i++)
        {
            ref var bi = ref data[i];

            if (bi.GetIndex(out int index) == IntersectType.Line)
            {
                ref var line = ref Blockmap.BlockLines[index];
                if (line.BackSector == null || line.BlockFlags.Everything)
                {
                    closedBlockerLineIndex = index;
                    return TraversalPitchStatus.Blocked;
                }

                if (line.FrontSector == line.BackSector)
                    continue;

                crossedLine = true;
                var segTimeLength = bi.SegTime * segLength;

                if (bi.SegTime == 0)
                {
                    segTimeLength = 1;
                    onLine = true;
                }

                if (WorldStatic.Sector3D)
                {
                    GetOrderedSectors(line, start, out var front, out var back);

                    if (!CheckSlope3D(front, start, segTimeLength, normalSolid, context))
                        return TraversalPitchStatus.Blocked;

                    m_lastSector3D = front;

                    if (!CheckSlope3D(back, start, segTimeLength, normalSolid, context))
                        return TraversalPitchStatus.Blocked;

                    m_lastSector3D = back;
                }

                if (line.BackSector != null &&
                    line.FrontSector.Floor.Z == line.BackSector.Floor.Z &&
                    line.FrontSector.Ceiling.Z == line.BackSector.Ceiling.Z)
                    continue;

                var opening = PhysicsManager.GetLineOpening(line.FrontSector, line.BackSector!);
                if (opening.FloorZ < opening.CeilingZ)
                {
                    var floorSlope = (opening.FloorZ - start.Z) / segTimeLength;
                    var updateFloor = floorSlope > bottomSlope;
                    if (updateFloor)
                        bottomSlope = floorSlope;

                    var ceilingSlope = (opening.CeilingZ - start.Z) / segTimeLength;
                    var updateCeiling = ceilingSlope < topSlope;
                    if (updateCeiling)
                        topSlope = ceilingSlope;

                    if (WorldStatic.Sector3D && (updateFloor || updateCeiling) && !UpdateVisibleSpans(topSlope, bottomSlope))
                        return TraversalPitchStatus.Blocked;

                    if (topSlope <= bottomSlope)
                        return TraversalPitchStatus.Blocked;
                }
                else
                {
                    closedBlockerLineIndex = index;
                    return TraversalPitchStatus.Blocked;
                }
            }
            else if (startEntity.Index != index)
            {
                if (bi.SegTime == 0)
                    continue;

                var segTimeLength = bi.SegTime * segLength;

                // If we didn't complete the last slope block range create one here
                if (WorldStatic.Sector3D && m_lastSector3D != null && m_lastSector3D.Sectors3D.Length > 0 &&
                    !CheckSlope3D(m_lastSector3D, start, segTimeLength, normalSolid, context))
                {
                    return TraversalPitchStatus.Blocked;
                }

                var currentEntity = DataCache.Entities[index];
                var thingTopSlope = (currentEntity.Position.Z + currentEntity.Height - start.Z) / segTimeLength;
                if (thingTopSlope < bottomSlope)
                    continue;

                var thingBottomSlope = (currentEntity.Position.Z - start.Z) / segTimeLength;
                if (thingBottomSlope > topSlope)
                    continue;

                if (WorldStatic.Sector3D)
                {
                    double topSlopeTest = topSlope, bottomSlopeTest = bottomSlope;
                    topSlopeTest = Math.Min(topSlopeTest, thingTopSlope);
                    bottomSlopeTest = Math.Max(bottomSlopeTest, thingBottomSlope);

                    if (!SetValidClipSpan(ref topSlopeTest, ref bottomSlopeTest))
                        continue;

                    if (thingBottomSlope > topSlopeTest)
                        continue;
                    if (thingTopSlope < bottomSlopeTest)
                        continue;

                    pitch = Math.Atan((bottomSlopeTest + topSlopeTest) * 0.5);
                    entity = currentEntity;
                    return TraversalPitchStatus.PitchSet;
                }

                if (thingBottomSlope > topSlope)
                    return TraversalPitchStatus.Blocked;
                if (thingTopSlope < bottomSlope)
                    return TraversalPitchStatus.Blocked;

                if (thingTopSlope < topSlope)
                    topSlope = thingTopSlope;
                if (thingBottomSlope > bottomSlope)
                    bottomSlope = thingBottomSlope;

                pitch = Math.Atan((bottomSlope + topSlope) * 0.5);
                entity = currentEntity;
                return TraversalPitchStatus.PitchSet;
            }
        }

        // If we didn't complete the last slope block range create one here
        if (WorldStatic.Sector3D && m_lastSector3D != null && m_lastSector3D.Sectors3D.Length > 0 &&
            !CheckSlope3D(m_lastSector3D, start, segLength, normalSolid, context))
        {
            return TraversalPitchStatus.Blocked;
        }

        return TraversalPitchStatus.PitchNotSet;
    }

    private bool UpdateVisibleSpans(double ceilingSlope, double floorSlope)
    {
        for (int i = 0; i < m_visibleSpans.Length; i++)
        {
            ref var span = ref m_visibleSpans.Data[i];
            if (span.Top <= floorSlope || span.Bottom >= ceilingSlope)
            {
                m_visibleSpans.RemoveAt(i);
                i--;
                continue;
            }

            if (span.Bottom < floorSlope)
                span.Bottom = floorSlope;

            if (span.Top > ceilingSlope)
                span.Top = ceilingSlope;
        }

        return m_visibleSpans.Length > 0;
    }

    private bool SetValidClipSpan(ref double thingTopSlope, ref double thingBottomSlope)
    {
        var maxSpanRange = double.MinValue;
        var bestTop = double.MinValue;
        var bestBottom = double.MaxValue;
        for (int i = 0; i < m_visibleSpans.Count; i++)
        {
            ref var span = ref m_visibleSpans.Data[i];
            if (thingBottomSlope < span.Top && span.Bottom < thingTopSlope)
            {
                var top = Math.Min(thingTopSlope, span.Top);
                var bottom = Math.Max(thingBottomSlope, span.Bottom);

                if (top <= bottom)
                    continue;

                var spanRange = top - bottom;
                if (spanRange > maxSpanRange)
                {
                    maxSpanRange = spanRange;
                    bestTop = top;
                    bestBottom = bottom;
                }
            }
        }

        if (maxSpanRange == double.MinValue)
            return false;

        thingTopSlope = bestTop;
        thingBottomSlope = bestBottom;
        return true;
    }

    private bool CheckSlope3D(Sector sector, in Vec3D start, double segTimeLength, bool normalSolid, SolidContext context)
    {
        for (int i = 0; i < sector.Sectors3D.Length; i++)
        {
            var sector3D = sector.Sectors3D[i];
            // Only flip for HitScan. GZDoom forces LOS to block here. Non-solid inverted sectors that touch will block visibility.
            if (!normalSolid && context == SolidContext.HitScan)
            {
                if (!sector3D.IsInvertedByContext(context))
                    continue;
            }
            else
            {
                if (!sector3D.IsSolidByContext(context))
                    continue;
            }

            var topZ = sector3D.ControlTop.Z;
            var bottomZ = sector3D.ControlBottom.Z;
            var topSlope3D = (topZ - start.Z) / segTimeLength;
            var bottomSlope3D = (bottomZ - start.Z) / segTimeLength;

            // If leaving the current 3D sector then add this interval and create a new one from the start point to complete the span.
            if (m_lastSector3D == sector)
            {
                AddSlopeSpan(topSlope3D, bottomSlope3D);
                if (m_visibleSpans.Length == 0)
                    return false;

                // If started in a 3D sector then the slope needs be initialized.
                // Since the seg length is zero set to the z distance.
                if (sector3D.LastSlopeCheckCount != WorldStatic.CheckCounter)
                {
                    sector3D.LastSlopeTop = topZ - start.Z;
                    sector3D.LastSlopeBottom = bottomZ - start.Z;
                }

                if (start.Z < bottomZ)
                {
                    bottomSlope3D = topSlope3D;
                    topSlope3D = sector3D.LastSlopeTop;
                }
                else
                {
                    topSlope3D = bottomSlope3D;
                    bottomSlope3D = sector3D.LastSlopeBottom;
                }
            }
            else
            {
                sector3D.LastSlopeCheckCount = WorldStatic.CheckCounter;
                sector3D.LastSlopeTop = topSlope3D;
                sector3D.LastSlopeBottom = bottomSlope3D;
            }

            AddSlopeSpan(topSlope3D, bottomSlope3D);
            if (m_visibleSpans.Length == 0)
                return false;
        }

        return true;
    }

    private bool IsSkyClipOneSided(Sector sector, double floorZ, double ceilingZ, in Vec3D intersect)
    {
        if (intersect.Z > ceilingZ && ArchiveCollection.TextureManager.IsSkyTexture(sector.Ceiling.TextureHandle))
            return true;
        else if (intersect.Z < floorZ && ArchiveCollection.TextureManager.IsSkyTexture(sector.Floor.TextureHandle))
            return true;

        return false;
    }

    private bool IsSkyClipTwoSided(Sector front, Sector back, in Vec3D intersect)
    {
        bool isFrontCeilingSky = ArchiveCollection.TextureManager.IsSkyTexture(front.Ceiling.TextureHandle);
        bool isBackCeilingSky = ArchiveCollection.TextureManager.IsSkyTexture(back.Ceiling.TextureHandle);

        if (isFrontCeilingSky && isBackCeilingSky && intersect.Z > back.ToCeilingZ(intersect))
            return true;

        if (isFrontCeilingSky && intersect.Z > front.ToCeilingZ(intersect))
            return true;

        if (ArchiveCollection.TextureManager.IsSkyTexture(front.Floor.TextureHandle) && intersect.Z < front.ToFloorZ(intersect))
            return true;

        return false;
    }

    private static bool GetSectorPlaneIntersection(in Vec3D start, in Vec3D end, Sector sector, double floorZ, double ceilingZ, double z, ref Vec3D intersect)
    {
        if (z <= floorZ)
        {
            sector.Floor.Plane.Intersects(start, end, ref intersect);
            intersect.Z = sector.ToFloorZ(intersect);
            return true;
        }
        else if (z >= ceilingZ)
        {
            sector.Ceiling.Plane.Intersects(start, end, ref intersect);
            intersect.Z = sector.ToCeilingZ(intersect) - Constants.CeilingPlaneOffset;
            return true;
        }

        return false;
    }

    private static void GetOrderedSectors(in BlockLine line, in Vec3D start, out Sector front, out Sector back)
    {
        // On front of line
        if (line.Segment.PerpDot(start) <= 0)
        {
            front = line.FrontSector;
            back = line.BackSector!;
        }
        else
        {
            front = line.BackSector!;
            back = line.FrontSector;
        }
    }

    public void CreateTeleportFog(in Vec3D pos)
    {
        if (m_teleportFogDef == null)
            return;

        var teleport = EntityManager.Create(m_teleportFogDef, pos, 0.0, 0.0, 0, default);
        SoundManager.CreateSoundOn(teleport, Constants.TeleportSound, new SoundParams(teleport));
    }

    public void CreateTeleportFog(Entity entity)
    {
        if (m_teleportFogDef == null)
            return;

        var fogDist = Vec2D.UnitCircle(entity.AngleRadians) * Constants.TeleportOffsetDist;
        var teleportFogPos = entity.Position;
        teleportFogPos.X += fogDist.X;
        teleportFogPos.Y += fogDist.Y;

        CreateTeleportFog(teleportFogPos);
    }

    public Entity? SpawnEntity(EntityDefinition definition, in Vec3D pos, int tid, double angle, in SpecialArgs args, bool teleportFog)
    {
        if (!BlockmapTraverser.SolidBlockTraverse(definition, pos, !WorldStatic.InfinitelyTallThings))
            return null;

        var entity = EntityManager.Create(definition, pos, 0, angle, tid, args);
        if (teleportFog && entity != null)
            CreateTeleportFog(entity.Position);

        return entity;
    }

    public void ActivateCheat(Player player, ICheat cheat)
    {
        if (!string.IsNullOrEmpty(cheat.CheatOn))
        {
            string msg;
            if (cheat.IsToggleCheat)
                msg = player.Cheats.IsCheatActive(cheat.CheatType) ? cheat.CheatOn : cheat.CheatOff;
            else
                msg = cheat.CheatOn;

            DisplayMessage(player, null, msg);
        }

        if (cheat is LevelCheat levelCheat)
        {
            if (levelCheat.CheatType == CheatType.ChangeLevel)
            {
                LevelExit?.Invoke(this, new LevelChangeEvent(levelCheat.LevelNumber, isCheat: true));
                return;
            }
            else if (levelCheat.CheatType == CheatType.ChangeMusic && !ChangeToMusic(levelCheat.LevelNumber))
            {
                return;
            }
        }

        bool isActive = player.Cheats.IsCheatActive(cheat.CheatType);
        switch (cheat.CheatType)
        {
            case CheatType.NoClip:
                player.Flags.SetNoClip(isActive);
                break;
            case CheatType.Fly:
                player.Flags.SetFly(isActive);
                player.Flags.SetNoGravity(isActive);
                break;
            case CheatType.Kill:
                ClearConsole?.Invoke(this, EventArgs.Empty);
                player.ForceGib();
                break;
            case CheatType.Resurrect:
                ClearConsole?.Invoke(this, EventArgs.Empty);
                if (player.IsDead())
                    player.SetRaiseState();
                break;
            case CheatType.KillAllMonsters:
                ClearConsole?.Invoke(this, EventArgs.Empty);
                DisplayMessage(player, null, $"{KillAllMonsters(0)} {ArchiveCollection.Language.GetMessage(cheat.CheatOn)}");
                break;
            case CheatType.God:
                if (!player.IsDead())
                    SetGodModeHealth(player);
                player.Flags.SetInvulnerable(isActive);
                break;
            case CheatType.GiveAllNoKeys:
                player.GiveAllWeapons(EntityManager.DefinitionComposer);
                GiveCheatArmor(player, cheat.CheatType);
                break;
            case CheatType.GiveAll:
                player.GiveAllWeapons(EntityManager.DefinitionComposer);
                player.Inventory.GiveAllKeys(EntityManager.DefinitionComposer);
                GiveCheatArmor(player, cheat.CheatType);
                break;
            case CheatType.Chainsaw:
                GiveChainsaw(player);
                break;
            case CheatType.BeholdRadSuit:
            case CheatType.BeholdPartialInvisibility:
            case CheatType.BeholdInvulnerability:
            case CheatType.BeholdComputerAreaMap:
            case CheatType.BeholdLightAmp:
            case CheatType.BeholdBerserk:
            case CheatType.Automap:
                TogglePowerup(player, PowerupNameFromCheatType(cheat.CheatType), PowerupTypeFromCheatType(cheat.CheatType));
                break;
            case CheatType.Exit:
            case CheatType.ExitSecret:
                ClearConsole?.Invoke(this, EventArgs.Empty);
                ExitLevel(cheat.CheatType == CheatType.ExitSecret ? ExitLevelArgs.NextSecretMap() : ExitLevelArgs.NextMap());
                break;
            case CheatType.EndGame:
                ClearConsole?.Invoke(this, EventArgs.Empty);
                ExitLevel(ExitLevelArgs.EndGame());
                break;
        }
    }

    public int KillAllMonsters(int sectorTag)
    {
        int killCount = 0;
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (sectorTag != 0 && entity.Sector.Tag != sectorTag)
                continue;

            if (!entity.IsDead() && (entity.Flags.CountKill() || entity.Flags.IsMonster()))
            {
                entity.ForceGib();
                killCount++;
            }
        }

        return killCount;
    }

    private void SetGodModeHealth(Player player)
    {
        if (ArchiveCollection.Dehacked != null && ArchiveCollection.Dehacked.Misc != null && ArchiveCollection.Dehacked.Misc.GodModeHealth.HasValue)
        {
            if (ArchiveCollection.Dehacked.Misc.GodModeHealth.Value > 0)
                player.Health = ArchiveCollection.Dehacked.Misc.GodModeHealth.Value;
        }
        else
        {
            player.Health = player.Definition.Properties.Player.MaxHealth;
        }
    }

    public int EntityCount(int entityDefinitionId) =>
        EntityCount(entityDefinitionId, EntityManager.NoTid, Sector.NoTag, false);

    public int EntityAliveCount(int entityDefinitionId, int tid, int sectorTag, Entity? ignoreEntity = null) =>
        EntityCount(entityDefinitionId, tid, sectorTag, true, ignoreEntity);

    public bool AnyEntityAlive(int entityDefinitionId, int tid, int sectorTag, Entity? ignoreEntity = null) =>
        EntityCount(entityDefinitionId, tid, sectorTag, true, ignoreEntity, stopOnFirstAlive: true) > 0;

    private int EntityCount(int entityDefinitionId, int tid, int sectorTag, bool checkAlive, Entity? ignoreEntity = null, bool stopOnFirstAlive = false)
    {
        int count = 0;
        if (sectorTag != Sector.NoTag)
        {
            var sectors = FindBySectorTag(sectorTag);
            foreach (var sector in sectors)
            {
                for (var node = sector.Entities.Head; node != null; node = node.Next)
                {
                    CountEntity(node.Value, entityDefinitionId, tid, checkAlive, ignoreEntity, ref count);
                    if (stopOnFirstAlive && count > 0)
                        return count;
                }
            }

            return count;
        }

        if (tid != EntityManager.NoTid)
        {
            // If searching by thing id then pre-filter by tid list.
            var entities = EntityManager.FindByTid(tid);
            for (var node = entities.Head; node != null; node = node.Next)
            {
                CountEntity(node.Value, entityDefinitionId, tid, checkAlive, ignoreEntity, ref count);
                if (stopOnFirstAlive && count > 0)
                    return count;
            }

            return count;
        }

        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            CountEntity(entity, entityDefinitionId, tid, checkAlive, ignoreEntity, ref count);
            if (stopOnFirstAlive && count > 0)
                return count;
        }

        return count;
    }

    private static void CountEntity(Entity entity, int entityDefinitionId, int tid, bool checkAlive, Entity? ignoreEntity, ref int count)
    {
        if (entity == ignoreEntity || (tid != 0 && entity.ThingId != tid))
            return;

        if (entityDefinitionId >= 0 && entity.Definition.Id != entityDefinitionId)
            return;

        if (!checkAlive || !entity.IsDead())
            count++;
    }

    public bool HealChase(Entity entity, EntityFrame healState, string healSound)
    {
        m_healChaseData.HealEntity = entity;
        m_healChaseData.HealState = healState;
        m_healChaseData.HealSound = healSound;
        m_healChaseData.Healed = false;
        var moveFactor = PhysicsManager.GetMoveFactor(entity);
        entity.GetEnemySpeed(moveFactor, out var speedX, out var speedY);
        Box2D nextBox = new(entity.Position.X + speedX, entity.Position.Y + speedY, entity.Radius);
        BlockmapTraverser.HealTraverse(nextBox, m_healChaseAction);

        return m_healChaseData.Healed;
    }

    private void HandleHealChase(Entity entity)
    {
        if (ZScriptRuntime != null && entity.Definition.HasScriptCanRaise && !ZScriptRuntime.InvokeCanRaise(entity))
            return;
        var healChaseEntity = m_healChaseData.HealEntity;
        m_healChaseData.Healed = true;
        entity.Flags.SetSolid();
        entity.Height = entity.Definition.Properties.Height;

        var saveTarget = healChaseEntity.Target();
        healChaseEntity.SetTarget(entity);
        EntityActionFunctions.A_FaceTarget(healChaseEntity);
        healChaseEntity.SetTarget(saveTarget);
        healChaseEntity.FrameState.SetState(healChaseEntity, m_healChaseData.HealState);

        if (m_healChaseData.HealSound.Length > 0)
            WorldStatic.SoundManager.CreateSoundOn(entity, m_healChaseData.HealSound, new SoundParams(entity));

        bool setVileGhost = Config.Compatibility.VileGhosts.Value.ToBool() && entity.Flags.CrushGiblets();
        entity.SetRaiseState(!setVileGhost);
        if (setVileGhost)
        {
            entity.Flags.SetShootable(entity.Definition.Flags.Shootable());
            entity.Flags.ClearSolid();
            entity.SyncBlockmapPhysicsState();
            entity.Height = 0;
            entity.Radius = 0;
        }
        entity.Flags.SetFriendly(healChaseEntity.Flags.Friendly());
    }

    public void TracerSeek(Entity entity, double threshold, double maxTurnAngle, SetTracerAngle setTracerAngle, GetTracerVelocityZ velocityZ)
    {
        var tracer = entity.Tracer();
        if (tracer == null)
            return;

        if (tracer.IsDead() || !tracer.Flags.Shootable())
        {
            entity.SetTracer(null);
            return;
        }

        setTracerAngle(entity, tracer, threshold, maxTurnAngle);

        double z = entity.Velocity.Z;
        entity.Velocity = Vec3D.UnitSphere(entity.AngleRadians, 0.0) * entity.Definition.Properties.MissileMovementSpeed;
        entity.Velocity.Z = z;

        entity.Velocity.Z = velocityZ(entity, tracer);
    }

    public void SetNewTracerTarget(Entity entity, double fieldOfViewRadians, double radius)
    {
        m_newTracerTargetData.Entity = entity;
        m_newTracerTargetData.Owner = entity.Owner() ?? entity;
        m_newTracerTargetData.FieldOfViewRadians = fieldOfViewRadians;
        m_newTracerTargetData.TargetEntity = null;
        BlockmapTraverser.EntityTraverseSpiralBlocks(entity.Position.X, entity.Position.Y, radius, m_setNewTracerTargetAction, physicsOnly: true);

        if (m_newTracerTargetData.TargetEntity != null)
            entity.SetTracer(m_newTracerTargetData.TargetEntity);
    }

    private GridIterationStatus HandleSetNewTracerTarget(Entity checkEntity)
    {
        if (!checkEntity.Flags.Shootable())
            return GridIterationStatus.Continue;

        if (m_newTracerTargetData.Owner == checkEntity || !m_newTracerTargetData.Owner.ValidEnemyTarget(checkEntity))
            return GridIterationStatus.Continue;

        if (m_newTracerTargetData.FieldOfViewRadians > 0 &&
            !InFieldOfView(m_newTracerTargetData.Entity, checkEntity, m_newTracerTargetData.FieldOfViewRadians))
            return GridIterationStatus.Continue;

        if (!CheckLineOfSight(m_newTracerTargetData.Entity, checkEntity))
            return GridIterationStatus.Continue;

        m_newTracerTargetData.TargetEntity = checkEntity;
        return GridIterationStatus.Stop;
    }

    public void EntityTeleported(Entity teleportEntity)
    {
        teleportEntity.ClearMonsterCloset();

        if (teleportEntity.PlayerObj == null || teleportEntity.PlayerObj.IsVooDooDoll)
            return;

        var playerSubsectorId = teleportEntity.SubsectorId;
        if (playerSubsectorId < 0 || playerSubsectorId >= Geometry.SubsectorToIslandId.Length)
            return;

        var playerIslandId = Geometry.SubsectorToIslandId[playerSubsectorId];
        if (playerIslandId < 0 || playerIslandId >= Geometry.IslandGeometry.Islands.Count)
            return;

        var island = Geometry.IslandGeometry.Islands[playerIslandId];
        bool wasMonsterCloset = island.IsMonsterCloset;
        bool wasVooDooCloset = island.IsVooDooCloset;

        if (wasMonsterCloset || wasVooDooCloset)
            ClearSectorIslandClosetStatus(island, wasMonsterCloset, wasVooDooCloset);

        island.IsMonsterCloset = false;
        island.IsVooDooCloset = false;

        if (!wasMonsterCloset)
            return;

        // Whoops. Player teleported into a monster closet.       
        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            if ((entity.ClosetFlags & ClosetFlags.MonsterCloset) != 0)
                continue;

            if (entity.SubsectorId < 0 || entity.SubsectorId >= Geometry.SubsectorToIslandId.Length)
                continue;

            var islandId = Geometry.SubsectorToIslandId[entity.SubsectorId];
            if (islandId < 0 || islandId >= Geometry.IslandGeometry.Islands.Count)
                continue;

            if (islandId != island.Id)
                continue;

            entity.ClearMonsterCloset();
        }
    }

    private static void ClearSectorIslandClosetStatus(Island island, bool wasMonsterCloset, bool wasVooDooCloset)
    {
        for (int i = 0; i < WorldStatic.World.Geometry.IslandGeometry.SectorIslands.Length; i++)
        {
            var sectorIslands = WorldStatic.World.Geometry.IslandGeometry.SectorIslands[i];
            for (int j = 0; j < sectorIslands.Count; j++)
            {
                var sectorIsland = sectorIslands[j];
                if (sectorIsland.ParentIsland != island)
                    continue;

                if (wasVooDooCloset)
                    sectorIsland.IsVooDooCloset = false;
                if (wasMonsterCloset)
                    sectorIsland.IsMonsterCloset = false;
            }
        }
    }

    public void SetEntityPosition(Entity entity, Vec3D pos)
    {
        entity.ResetInterpolation();
        entity.UnlinkFromWorld();
        entity.Position = pos;
        Link(entity);
    }

    public void SetEntitySound(Entity entity, ReadOnlySpan<char> sound, float volume)
    {
        if (volume <= 0f)
            return;

        // ZDoom ActivatorSound and ThingSound play on CHAN_AUTO so they overlap cleanly
        // without cutting off or being cut off by CHAN_BODY (Default) sounds on the same actor.
        SoundManager.CreateSoundOn(entity, sound, new SoundParams(entity, volume: volume, channel: SoundChannel.Auto));
    }

    public void PlayStaticSound(Player? player, ReadOnlySpan<char> sound, float volume)
    {
        if (player == null || player == Player)
            SoundManager.PlayStaticSound(sound, volume);
    }

    public void SetLineBlockFlags(int lineId, ZDoomLineBlockFlags setFlags, ZDoomLineBlockFlags clearFlags)
    {
        var updated = false;
        var line = Lines[lineId];

        if (clearFlags != 0)
            SetLineBlockFlags(line, clearFlags, false, ref updated);

        if (setFlags != 0)
            SetLineBlockFlags(line, setFlags, true, ref updated);

        if (updated)
            SetLineBlockFlags(line, line.Flags.Blocking);
    }

    public void SetLineBlockFlags(Line line, in LineBlockFlags flags)
    {
        line.Flags.Blocking = flags;
        line.DataChanges |= LineDataTypes.BlockFlags;
        SectorMoveVersion++;
        NotifySpatialGeometryChanged(ComputeSpatialTileMask(line.Segment.Box));
        var it = Blockmap.CreateBoxIteration(line.Segment.Box);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref Blockmap.Lines[by * it.Width + bx];
                int count = block.BlockLineIndex + block.BlockLineCount;
                for (int i = count - 1; i >= block.BlockLineIndex; i--)
                {
                    ref var blockLine = ref Blockmap.BlockLines[i];
                    if (blockLine.LineId == line.Id)
                        blockLine.BlockFlags = flags;
                }
            }
        }
    }

    public void SetLineSpecial(Line line, ZDoomLineSpecialType type, in SpecialArgs args)
    {
        line.DataChanges |= LineDataTypes.Special;
        line.DataChanges |= LineDataTypes.Args;
        line.Args = args;
        line.UpdateSpecial(type);

        var it = Blockmap.CreateBoxIteration(line.Segment.Box);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref Blockmap.Lines[by * it.Width + bx];
                int count = block.BlockLineIndex + block.BlockLineCount;
                for (int i = count - 1; i >= block.BlockLineIndex; i--)
                {
                    ref var blockLine = ref Blockmap.BlockLines[i];
                    if (blockLine.LineId == line.Id)
                        blockLine.HasSpecial = line.HasSpecial;
                }
            }
        }
    }

    private static void SetLineBlockFlags(Line line, ZDoomLineBlockFlags flags, bool set, ref bool updated)
    {
        if (UpdateLineBlockRef(ref line.Flags.Blocking.LegacyImpassible, flags, ZDoomLineBlockFlags.Creatures, set, ref updated))
        {
            line.Flags.Blocking.Players = line.Flags.Blocking.LegacyImpassible;
            line.Flags.Blocking.Monsters = line.Flags.Blocking.LegacyImpassible;
        }

        UpdateLineBlockRef(ref line.Flags.Blocking.Monsters, flags, ZDoomLineBlockFlags.Monsters, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.Players, flags, ZDoomLineBlockFlags.Players, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.FloatMonsters, flags, ZDoomLineBlockFlags.Floaters, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.Projectiles, flags, ZDoomLineBlockFlags.Projectiles, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.Everything, flags, ZDoomLineBlockFlags.Everything, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.Use, flags, ZDoomLineBlockFlags.Use, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.Sight, flags, ZDoomLineBlockFlags.Sight, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.Hitscan, flags, ZDoomLineBlockFlags.HitScan, set, ref updated);
        UpdateLineBlockRef(ref line.Flags.Blocking.LandMonsters, flags, ZDoomLineBlockFlags.LandMonsters, set, ref updated);

        if ((flags & ZDoomLineBlockFlags.Sound) != 0)
        {
            line.Flags.BlockSound = set;
            line.DataChanges |= LineDataTypes.BlockSound;
        }
    }

    private static bool UpdateLineBlockRef(ref bool lineBlockProperty, ZDoomLineBlockFlags flags, ZDoomLineBlockFlags value, bool set, ref bool updated)
    {
        var flag = flags & value;
        if (flag == value)
        {
            updated = true;
            lineBlockProperty = set;
            return true;
        }

        return false;
    }
    private void GiveCheatArmor(Player player, CheatType cheatType)
    {
        bool autoGive = true;
        int? setAmount = null;
        if (ArchiveCollection.Dehacked != null && ArchiveCollection.Dehacked.Misc != null)
        {
            var misc = ArchiveCollection.Dehacked.Misc;
            if ((cheatType == CheatType.GiveAll && misc.IdkfaArmorClass == DehackedDefinition.GreenArmorClassNum) ||
                (cheatType == CheatType.GiveAllNoKeys && misc.IdfaArmorClass == DehackedDefinition.GreenArmorClassNum))
            {
                var armorDef = EntityManager.DefinitionComposer.GetByName(DehackedDefinition.GreenArmorClassName);
                if (armorDef != null)
                    player.GiveItem(armorDef, null, false);
                autoGive = false;
            }

            if (cheatType == CheatType.GiveAll)
                setAmount = misc.IdkfaArmor;
            else if (cheatType == CheatType.GiveAllNoKeys)
                setAmount = misc.IdfaArmor;
        }

        if (autoGive)
        {
            var armor = EntityManager.DefinitionComposer.GetEntityDefinitions().Where(x => x.IsType(Inventory.ArmorClassName) && x.EditorId.HasValue)
                .OrderByDescending(x => x.Properties.Armor.SaveAmount).ToList();

            if (armor.Count != 0)
                player.GiveItem(armor.First(), null, pickupFlash: false);
        }

        if (setAmount.HasValue)
            player.Armor = setAmount.Value;
    }

    private void TogglePowerup(Player player, string powerupDefinition, PowerupType powerupType)
    {
        if (string.IsNullOrEmpty(powerupDefinition) || powerupType == PowerupType.None)
            return;

        var def = EntityManager.DefinitionComposer.GetByName(powerupDefinition);
        if (def == null)
            return;

        if (powerupType == PowerupType.ComputerAreaMap)
        {
            // Not really a powerup, part of inventory
            if (player.Inventory.HasItem(def.Name))
                player.Inventory.Remove(def.Name, 1);
            else
                player.Inventory.Add(def, 1);
        }
        else if (powerupType == PowerupType.Strength)
        {
            // Triggered from item pickup state
            var berserk = EntityManager.Create("Berserk", Vec3D.Zero);
            if (berserk != null)
                PerformItemPickup(player, berserk);
        }
        else
        {
            var existingPowerup = player.Inventory.Powerups.FirstOrDefault(x => x.PowerupType == powerupType);
            if (existingPowerup != null)
                player.Inventory.RemovePowerup(existingPowerup);
            else
                player.Inventory.Add(def, 1);
        }
    }

    private static string PowerupNameFromCheatType(CheatType cheatType)
    {
        switch (cheatType)
        {
            case CheatType.Automap:
                return "Allmap";
            case CheatType.BeholdRadSuit:
                return "RadSuit";
            case CheatType.BeholdPartialInvisibility:
                return "BlurSphere";
            case CheatType.BeholdInvulnerability:
                return "InvulnerabilitySphere";
            case CheatType.BeholdComputerAreaMap:
                return "Allmap";
            case CheatType.BeholdLightAmp:
                return "Infrared";
            case CheatType.BeholdBerserk:
                return "Berserk";
        }

        return string.Empty;
    }

    private static PowerupType PowerupTypeFromCheatType(CheatType cheatType)
    {
        switch (cheatType)
        {
            case CheatType.BeholdRadSuit:
                return PowerupType.IronFeet;
            case CheatType.BeholdPartialInvisibility:
                return PowerupType.Invisibility;
            case CheatType.BeholdInvulnerability:
                return PowerupType.Invulnerable;
            case CheatType.BeholdComputerAreaMap:
                return PowerupType.ComputerAreaMap;
            case CheatType.BeholdLightAmp:
                return PowerupType.LightAmp;
            case CheatType.BeholdBerserk:
                return PowerupType.Strength;
            case CheatType.Automap:
                return PowerupType.ComputerAreaMap;
        }

        return PowerupType.None;
    }

    private void GiveChainsaw(Player player)
    {
        var chainsaw = EntityManager.DefinitionComposer.GetByName("chainsaw");
        if (chainsaw != null)
            player.GiveWeapon(chainsaw);
    }

    private void ApplyVooDooDamage(Player player, int damage, bool setPainState)
    {
        if (!player.IsVooDooDoll || EntityManager.VoodooDolls.Count == 0 || player.IsSyncVooDoo)
            return;

        SyncVooDooDollWithPlayer(player);
        Player? updatePlayer = EntityManager.GetRealPlayer(player.PlayerNumber);
        if (updatePlayer == null)
            return;

        updatePlayer.Damage(null, damage, setPainState, DamageType.AlwaysApply);
        CompleteVooDooDollSync();
    }

    private void ApplyVooDooKill(Player player, Entity? source, bool forceGib)
    {
        if (EntityManager.VoodooDolls.Count == 0 || player.IsSyncVooDoo)
            return;

        SyncVooDooDollWithPlayer(player);
        Player? updatePlayer = EntityManager.GetRealPlayer(player.PlayerNumber);
        if (updatePlayer == null)
            return;

        if (forceGib)
        {
            updatePlayer.ForceGib();
            player.ForceGib();
        }
        else
        {
            updatePlayer.Kill(source);
            player.Kill(source);
        }

        CompleteVooDooDollSync();
    }

    private bool GiveVooDooItem(Player player, EntityDefinition pickupDef, EntityFlags? flags, bool pickupFlash)
    {
        Player? updatePlayer = EntityManager.GetRealPlayer(player.PlayerNumber);
        if (updatePlayer == null || updatePlayer.IsVooDooDoll)
            return false;

        return GiveItemInternal(updatePlayer, pickupDef, flags, pickupFlash);
    }

    private void SyncVooDooDollWithPlayer(Player voodooDoll)
    {
        Player? realPlayer = EntityManager.GetRealPlayer(voodooDoll.PlayerNumber);
        if (realPlayer == null)
            return;

        for (int i = 0; i < EntityManager.Players.Count; i++)
            EntityManager.Players[i].IsSyncVooDoo = true;

        voodooDoll.IsSyncVooDoo = true;
        voodooDoll.VoodooSync(realPlayer);
    }

    private void CompleteVooDooDollSync()
    {
        for (int i = 0; i < EntityManager.Players.Count; i++)
            EntityManager.Players[i].IsSyncVooDoo = false;

        for (int i = 0; i < EntityManager.VoodooDolls.Count; i++)
            EntityManager.VoodooDolls[i].IsSyncVooDoo = false;
    }

    public void SetSideTexture(Side side, WallLocation location, int textureHandle)
    {
        int previousTextureHandle;
        Wall wall;
        switch (location)
        {
            case WallLocation.Upper:
                previousTextureHandle = side.Upper.TextureHandle;
                wall = side.Upper;
                break;
            case WallLocation.Lower:
                previousTextureHandle = side.Lower.TextureHandle;
                wall = side.Lower;
                break;
            case WallLocation.Middle:
            default:
                previousTextureHandle = side.Middle.TextureHandle;
                wall = side.Middle;
                break;
        }

        side.SetWallTexture(textureHandle, location);
        SideTextureChanged?.Invoke(this, new SideTextureEvent(side, wall, textureHandle, previousTextureHandle));
    }

    public void SetPlaneTexture(SectorPlane plane, int textureHandle)
    {
        int previousTextureHandle = plane.TextureHandle;
        if (textureHandle == previousTextureHandle)
            return;

        plane.SetTexture(textureHandle, Gametick);
        PlaneTextureChanged?.Invoke(this, new PlaneTextureEvent(plane, textureHandle, previousTextureHandle));
    }

    public void SetSectorLightLevel(Sector sector, short lightLevel)
    {
        sector.SetLightLevel(lightLevel, Gametick);
        SectorLightChanged?.Invoke(this, sector);
    }

    public void SetSectorFloorLightLevel(Sector sector, short lightLevel)
    {
        sector.SetFloorLightLevel(lightLevel, Gametick);
        SectorLightChanged?.Invoke(this, sector);
    }

    public void SetSectorCeilingLightLevel(Sector sector, short lightLevel)
    {
        sector.SetCeilingLightLevel(lightLevel, Gametick);
        SectorLightChanged?.Invoke(this, sector);
    }

    public void SetSectorEffect(Sector sector, SectorEffect effect)
    {
        sector.SetSectorEffect(effect);
    }

    public void SetSectorKillEffect(Sector sector, InstantKillEffect effect)
    {
        sector.SetKillEffect(effect);
    }

    public void SetSectorDamageSpecial(Sector sector, SectorDamageSpecial? special)
    {
        m_sectorDamageSpecials[sector.Id] = special;
        sector.SetDamageSpecial(special);
        if (special != null && (special.InstantKillEffect & InstantKillEffect.KillMonsters) != 0)
        {
            for (var node = sector.Entities.Head; node != null; node = node.Next)
                node.Value.WakeForTick();
        }
    }

    public void SetSectorColorMap(Sector sector, Colormap? colormap)
    {
        if (sector.Colormap == colormap)
            return;
        sector.SetColorMap(colormap);
        SectorColorMapChanged?.Invoke(this, sector);
    }

    public void SetSectorFogColor(Sector sector, Color color, float density)
    {
        if (sector.FogColor == color && sector.FogDensity == density)
            return;
        var previousColor = sector.FogColor;
        sector.SetFog(color, density);
        SectorFogColorChanged?.Invoke(this, new(sector, previousColor));
    }

    public void SetSectorPlaneAngle(SectorPlane plane, double angleRadians)
    {
        if (plane.RenderOffsets.Rotate == angleRadians)
            return;
        plane.Sector.DataChanges |= SectorDataTypes.Rotate;
        plane.RenderOffsets.Rotate = angleRadians;
        SectorPlaneTransformed?.Invoke(this, plane);
    }

    public void SetSectorPlaneOffset(SectorPlane plane, Vec2D offset)
    {
        if (plane.RenderOffsets.Offset.X == offset.X && plane.RenderOffsets.Offset.Y == offset.Y)
            return;
        plane.Sector.DataChanges |= SectorDataTypes.Offset;
        plane.RenderOffsets.Offset = offset;
        plane.RenderOffsets.LastOffset = offset;
        SectorPlaneTransformed?.Invoke(this, plane);
    }

    public void SetSectorPlaneScale(SectorPlane plane, Vec2D scale)
    {
        if (plane.RenderOffsets.Scale.X == scale.X && plane.RenderOffsets.Scale.Y == scale.Y)
            return;
        plane.Sector.DataChanges |= SectorDataTypes.Scale;
        plane.RenderOffsets.Scale = scale;
        SectorPlaneTransformed?.Invoke(this, plane);
    }

    public void SetSectorGravity(Sector sector, double gravity)
    {
        if (sector.Gravity == gravity)
            return;
        sector.DataChanges |= SectorDataTypes.Gravity;
        sector.Gravity = gravity;
    }

    public void SetSectorSound(Sector sector, ReadOnlySpan<char> sound, float volume)
    {
        SoundManager.CreateSoundOn(sector, sound, new SoundParams(sector, volume: volume));
    }

    private bool EntityActivatedSpecial(in EntityActivateSpecial args) =>
        SpecialManager.TryAddActivatedLineSpecial(args);

    public virtual void ToggleFreeCamMode()
    {
    }

    public virtual Player GetCameraPlayer() => Player;

    public bool HasActivePickupPlayers => m_itemPickupIndexToPlayers.Count > 0;

    public bool GetPickupPlayer(Entity entity, [NotNullWhen(true)] out Player? player)
    {
        if (m_itemPickupIndexToPlayers.Count == 0)
        {
            player = null;
            return false;
        }
        return m_itemPickupIndexToPlayers.TryGetValue(entity.Index, out player);
    }

    public bool ShouldSpawn(IThing mapThing)
    {
        var flags = mapThing.Flags;
        if (WorldType == WorldType.SinglePlayer)
        {
            return m_spawnMulti switch
            {
                SpawnMulti.SinglePlayerAndCoop => ShouldSpawn(flags, MapType, SpawnFilter.SinglePlayer) || ShouldSpawn(flags, MapType, SpawnFilter.Cooperative),
                SpawnMulti.CoopOnly => ShouldSpawn(flags, MapType, SpawnFilter.Cooperative),
                _ => ShouldSpawn(flags, MapType, SpawnFilter.SinglePlayer),
            };
        }

        var filter = SpawnFilter.None;
        if (WorldType == WorldType.Deathmatch)
            filter = SpawnFilter.Deathmatch;
        else if (WorldType == WorldType.Cooperative)
            filter = SpawnFilter.Cooperative;

        return ShouldSpawn(flags, MapType, filter);
    }

    private static bool ShouldSpawn(ThingFlags flags, MapType mapType, SpawnFilter filter)
    {
        if (filter == SpawnFilter.SinglePlayer)
        {
            if (mapType != MapType.Doom)
                return flags.SinglePlayer;

            return !flags.MultiPlayer;
        }

        if (mapType == MapType.Doom)
        {
            if (filter == SpawnFilter.Cooperative)
                return !flags.NotCooperative;
            if (filter == SpawnFilter.Deathmatch)
                return !flags.NotDeathmatch;
        }

        if (filter == SpawnFilter.Cooperative)
            return flags.Cooperative;
        if (filter == SpawnFilter.Deathmatch)
            return flags.Deathmatch;

        return true;
    }

    public virtual Player? RespawnPlayer(Player player)
    {
        var spawn = EntityManager.SpawnLocations.GetPlayerSpawn(player.PlayerNumber);
        if (spawn == null)
            return null;

        var oldPlayer = player;
        int oldId = oldPlayer.Id;
        int oldTid = oldPlayer.ThingId;
        int playerNumber = oldPlayer.PlayerNumber;
        var stats = oldPlayer.PlayerStats;

        oldPlayer.PlayerState = PlayerState.Ignore;
        EntityManager.ClearThingId(oldPlayer);
        var newPlayer = EntityManager.RespawnPlayer(playerNumber, spawn);
        newPlayer.PlayerStats = stats;
        if (oldTid != EntityManager.NoTid)
            EntityManager.SetThingId(newPlayer, oldTid);

        newPlayer.SetDefaultInventory();
        bool preserveWeaponsAndAmmo = ArchiveCollection.Definitions.LoadAcs.Modules.Count > 0 ||
                                      ZScriptRuntime != null ||
                                      !newPlayer.Definition.Name.EqualsIgnoreCase(Constants.PlayerClass);
        var transientLockTokens = GetTransientRespawnLockTokens(newPlayer);
        newPlayer.CopyRespawnState(oldPlayer, preserveWeaponsAndAmmo, transientLockTokens);

        if (ReferenceEquals(oldPlayer, Player))
        {
            SoundManager.MakeSoundsNotRelativeTo(oldPlayer);
            Player = newPlayer;
        }

        AcsExecutor.NotifyPlayerRespawned(oldId, newPlayer.PlayerNumber);
        ZScriptRuntime?.NotifyPlayerRespawned(oldPlayer, newPlayer, transientLockTokens);

        // Detach weapon PSprites/overlays from the replaced corpse after state transfer so it never
        // retains dangling references to destroyed weapon ScriptInstances.
        oldPlayer.Weapon?.ClearOverlays();
        oldPlayer.AnimationWeapon?.ClearOverlays();
        oldPlayer.Weapon = null;
        oldPlayer.AnimationWeapon = null;
        oldPlayer.PendingWeapon = null;

        CreateTeleportFog(newPlayer);
        AcsExecutor.Hud.CancelFade();
        SetMusicVolume(1.0f);
        StartScript(HelionACS.ScriptType.Respawn, [], newPlayer, null, false);
        ZScriptRuntime?.Events.OnPlayerRespawned(newPlayer.PlayerNumber);
        return newPlayer;
    }

    public Entity? Summon(Entity source, EntityDefinition definition, SummonOptions options)
    {
        if (definition.Flags.Missile() && options != SummonOptions.Static)
        {
            var pitch = 0.0;
            if (source.PlayerObj != null)
                pitch = source.PlayerObj.PitchRadians;

            return FireProjectile(Player, source.AngleRadians, pitch, Constants.EntityShootDistance,
                Config.Game.AutoAim, definition, out _);
        }

        var unit = Vec2D.UnitCircle(source.AngleRadians);
        var pos2D = source.Position.XY + unit * (source.Radius + definition.Properties.Radius + 40);
        var pos = pos2D.To3D(ToSubsector(pos2D.X, pos2D.Y).Sector.Floor.Z);

        if (definition.Flags.Solid() && !BlockmapTraverser.SolidBlockTraverse(definition, pos, !WorldStatic.InfinitelyTallThings))
            return null;

        var entity = EntityManager.Create(definition.Name, pos);
        if (entity != null)
        {
            entity.AngleRadians = source.AngleRadians;
            switch (options)
            {
                case SummonOptions.Friend:
                    entity.SetFriendlyFlag(true);
                    break;
                case SummonOptions.Foe:
                    entity.SetFriendlyFlag(false);
                    break;
                case SummonOptions.Static:
                    entity.Position.Z = source.ProjectileAttackPos.Z;
                    entity.PrevPosition.Z = source.ProjectileAttackPos.Z;
                    break;
            }
        }

        return entity;
    }

    public void AddEntityScrollAccumulator(Entity entity, double x, double y)
    {
        if (x == 0 && y == 0)
            return;

        ref var accumulator = ref CollectionsMarshal.GetValueRefOrAddDefault(m_entityScrollAccumulators, entity.Index, out var exists);
        if (!exists)
        {
            m_scrollAccumulatorEntities.Add(entity);
            accumulator = ScrollAccumulator.Zero;
        }

        accumulator.Speed.X += x;
        accumulator.Speed.Y += y;

        if (x != 0)
            accumulator.Count.X++;
        if (y != 0)
            accumulator.Count.Y++;

        m_entityScrollAccumulators[entity.Index] = accumulator;
    }

    public bool UseAverageScrollCarry() => m_averageScrollCarry;
    public bool SectorReturnStop() => m_sectorReturnStop;
    public bool CrusherCompat() => m_crusherCompat;
    public virtual IBspHeuristics? GetBspHeuristics() => null;

    public IEnumerable<string> GetPreCacheTextureNames() =>
        MapInfo.PrecacheTextures.Union(GetFilteredAcsStrings(), StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> GetPreCacheSoundNames() =>
        MapInfo.PrecacheSounds.Union(GetFilteredAcsStrings(), StringComparer.OrdinalIgnoreCase);

    // Add ACS strings without spaces and less than 20 characters.
    // This lets the functions check if they are valid data to cache for ACS functions since it's difficult to get the context they may be used in.
    private IEnumerable<string> GetFilteredAcsStrings() =>
        AcsExecutor.GetStringTable().Where(x => x.Length < 20 && !x.Contains(' '));

}
